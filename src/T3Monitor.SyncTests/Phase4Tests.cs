using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Microsoft.Data.Sqlite;
using T3Monitor.Models;
using T3Monitor.Services;
using T3Monitor.Sync;
using T3Monitor.Hub;
using T3Monitor.Views;

internal static class Phase4Tests
{
    private static void Sql(string dir,string sql,string text="")
    {
        using var db = new SqliteConnection($"Data Source={Path.Combine(dir,"statev2.sqlite")};Pooling=false");
        db.Open();
        using var cmd = db.CreateCommand();
        cmd.CommandText = sql;
        cmd.Parameters.AddWithValue("$text",text);
        cmd.ExecuteNonQuery();
    }

    internal static void SetText(string dir,string text) =>
        Sql(dir,"UPDATE orchestration_v2_projection_messages SET payload_json=json_object('text',$text)",text);

    internal static readonly (string Text, AttentionKind? Expected)[] TagCases =
    [
        ("[待选方案]", AttentionKind.PendingChoice),
        ("【待选方案】", AttentionKind.PendingChoice),
        ("**[待选方案]**", AttentionKind.PendingChoice),
        ("**【待选方案】**", AttentionKind.PendingChoice),
        ("[待确认]", AttentionKind.PendingConfirm),
        ("【待确认】", AttentionKind.PendingConfirm),
        ("**[待确认]**", AttentionKind.PendingConfirm),
        ("**【待确认】**", AttentionKind.PendingConfirm),
        ("[待你处理]", AttentionKind.PendingAction),
        ("【待你处理】", AttentionKind.PendingAction),
        ("**[待你处理]**", AttentionKind.PendingAction),
        ("**【待你处理】**", AttentionKind.PendingAction),
        ("规则已约定 [待确认]。", null),
        ("[待确认]。", null),
        ("[待确认] 其他文字", null),
        ("[待确认]\n如有问题随时说。", null),
        ("[待选方案][待确认]", null),
        ("[待选方案] [待确认]", null),
        ("[待确认]\u200B[待你处理]", null),
        ("> [待确认]", null),
        ("- [待确认]", null),
        ("1. [待确认]", null),
        ("# [待确认]", null),
        ("`[待确认]`", null),
        ("**[待确认]", null),
        ("[待确认]**", null),
        ("*[待确认]*", null),
        ("~~[待确认]~~", null),
        ("**[待确认]。**", null),
        ("** [待确认] **", null),
        ("****[待确认]****", null),
        ("[待确认】", null),
        ("【待确认]", null),
        ("[待\u200B确认]", null),
        ("[待处理]", null),
        ("是否批准上线？", null),
        ("选 A 还是 B？", null),
        ("请确认是否采用。", null),
        ("选 A 还是 B？是否同意装包？", null),
        ("改完跟我说一声。", null),
        ("请从以下两项中选择：\n1. 本机\n2. 远端", null),
        ("```\n[待确认]\n```", null),
        ("```\n[待确认]", null),
        ("````\r\n[待确认]", null),
        ("~~~\r[待确认]", null),
        ("   ```csharp\n[待确认]\n  ", null),
        ("````\n```\n[待确认]", null),
        ("```\n~~~\n[待确认]", null),
        ("~~~\n~~~ extra\n[待确认]", null),
        ("```\n    ```\n[待确认]", null),
        ("```\n" + new string('x', 4096) + "\n[待确认]", null),
        (new string('x', 4096) + "\n~~~\n[待确认]", null),
        ("```csharp\nvar x=1;\n```\n\n请审阅。\n\n[待确认]", AttentionKind.PendingConfirm),
        ("> ```\n> 引用\n\n[待确认]", AttentionKind.PendingConfirm),
        ("   ```\r\nx\r\n   ````  \t\r\n[待你处理]", AttentionKind.PendingAction),
        ("~~~`info\rx\r~~~~\r【待选方案】", AttentionKind.PendingChoice),
        ("    ```\n[待确认]", AttentionKind.PendingConfirm),
        ("```bad`info\n[待确认]", AttentionKind.PendingConfirm),
        ("``\n[待确认]", AttentionKind.PendingConfirm),
        ("[待确认]\n**【待你处理】**", AttentionKind.PendingAction),
        ("前文\r\n  [待选方案]　 \r\n\n\t", AttentionKind.PendingChoice),
        ("正文\r\u3000\u200B\u200C**【待确认】**\u200D\uFEFF\r\u200B\t\r", AttentionKind.PendingConfirm),
        ("前文\n[\uFEFF待确认]", null),
        ("PRIVATE-TAG-BODY\n[待你处理]", AttentionKind.PendingAction),
        (new string('进',160) + "\n请批准继续。", null)
    ];

    internal static void Classification(Action<bool,string> check,string root)
    {
        const AttentionKind confirm=AttentionKind.PendingConfirm;
        for (int i=0; i<TagCases.Length; i++)
        {
            var (text,expected) = TagCases[i];
            var value=IntentClassifier.Evaluate(text,ThreadRole.Normal);
            check(value.Kind==expected,$"R11 EG-01 tag {i+1} expected={expected} actual={value.Reason}");
        }
        check(IntentClassifier.Evaluate("[待确认]",ThreadRole.Reviewer)==new IntentResult(null,"reviewer"),
            "R11 EG-01 reviewer excluded even with standalone tag");
        check(IntentClassifier.Evaluate(null,ThreadRole.Normal).Kind==null &&
            IntentClassifier.Evaluate(" \r\n\t\uFEFF\u200C",ThreadRole.Normal).Kind==null,"R11 EG-01 empty");
        check(IntentClassifier.Evaluate("```\n"+new string('x',4096)+"\n[待确认]",ThreadRole.Normal)
            ==new IntentResult(null,"code_fence"),"R11 EG-01 full message fence state");
        var dir=Path.Combine(root,"classification");
        Fixture.Create(dir,"work");
        Fixture.Complete(dir);
        SetText(dir,"请批准继续。\n[待确认]");
        Sql(dir,"ALTER TABLE orchestration_v2_projection_messages ADD COLUMN run_id TEXT; ALTER TABLE orchestration_v2_projection_messages ADD COLUMN streaming INTEGER DEFAULT 0; UPDATE orchestration_v2_projection_messages SET run_id='r1'");
        var reader=new T3StateReader(dir);
        var cfg=new MonitorSettings { WorkCharterModeEnabled = true, UiLanguage = "zh-CN",ShowSnoozed=true};
        ThreadItem Read() => reader.ReadSnapshot(cfg).Projects.Single().VisibleThreads.Single();
        var first=Read();
        check(first.PrimaryAttention?.Kind==confirm && first.IsUnread,"P4 EG-06 unread assistant before completion");
        Sql(dir,"UPDATE orchestration_v2_projection_threads SET payload_json=json_object('lastVisitedAt','2099-01-01T00:00:00Z'); UPDATE orchestration_v2_projection_messages SET created_at='2098-01-01T00:00:00Z'");
        check(Read() is { IsUnread:false, PrimaryAttention.Kind:confirm },"P4 EG-06 read sticky, matching run even after completion");
        Sql(dir,"UPDATE orchestration_v2_projection_messages SET run_id='r0'");
        check(!Read().HasAttention,"EG-06 prior run rejected");
        Sql(dir,"UPDATE orchestration_v2_projection_messages SET run_id='r1',streaming=1");
        check(!Read().HasAttention,"EG-06 streaming rejected");
        Sql(dir,"UPDATE orchestration_v2_projection_messages SET role='user',streaming=0");
        check(!Read().HasAttention,"EG-06 new user reply clears");
        Sql(dir,"UPDATE orchestration_v2_projection_messages SET role='assistant';UPDATE orchestration_v2_projection_runs SET status='running'");
        check(!Read().HasAttention && Read().IsActivelyExecuting,"EG-06 new running clears");
        Fixture.Complete(dir);
        Sql(dir,"UPDATE orchestration_v2_projection_threads SET payload_json=json_object('snoozedUntil','2099-01-01T00:00:00Z')");
        check(!Read().HasAttention,"EG-06 visible snooze clears");
        Sql(dir,"UPDATE orchestration_v2_projection_threads SET payload_json='{}'");
        var key=DispositionPolicy.LocalKey("work","t1");
        cfg.LocalDispositions[key]=DispositionPolicy.Change(null,new(2,"t1",first.MessageFingerprint!,"done"),DateTimeOffset.UtcNow);
        var store=new SettingsStore(Path.Combine(dir,"settings.json"));
        store.Save(cfg);
        cfg=store.Load();
        check(!Read().HasAttention && Read().IsSuppressedByUser,"EG-02 offline local done survives reload");
        Sql(dir,"UPDATE orchestration_v2_projection_messages SET message_id='m2'");
        check(Read().PrimaryAttention?.Kind==confirm,"EG-03 new message expires disposition");
        Sql(dir,"UPDATE orchestration_v2_projection_threads SET payload_json=json_object('settledOverride','settled')");
        check(reader.ReadSnapshot(cfg) is { ReadError:null, Projects.Count:0 },"EG-06 settled excluded");
        foreach (var (old,expected) in new[]{(1.40,1.00),(1.15,0.82),(1.00,0.71)})
        {
            var previous=new MonitorSettings { WorkCharterModeEnabled = true, UiLanguage = "zh-CN",ConfigVersion=2,FontScale=old};
            File.WriteAllText(store.ConfigPath,JsonSerializer.Serialize(previous));
            var next=store.Load();
            store.Save(next);
            check(next.ConfigVersion==4 && next.FontScale==expected && store.Load().FontScale==expected,
                $"EG-05 scale {old} -> {expected}, idempotent");
        }
        foreach (int version in new[] { 1, 2, 3 })
        foreach (var (raw,expected) in version == 3
            ? new[] { (1.00,1.00), (0.82,0.82), (1.40,1.40), (0.30,0.50), (2.50,1.80) }
            : new[] { (1.40,1.00), (1.15,0.82), (1.00,0.71), (0.30,0.50), (2.50,1.79), (2.60,1.80) })
        {
            var original = JsonSerializer.Serialize(new { ConfigVersion = version, FontScale = raw });
            File.WriteAllText(store.ConfigPath,original);
            var migrated = store.Load();
            store.Save(migrated);
            var backup = new SettingsStore(store.ConfigPath + ".pre-v4.bak");
            check(migrated.ConfigVersion == 4 && migrated.FontScale == expected && store.Load().FontScale == expected &&
                File.ReadAllText(backup.ConfigPath) == original && backup.Load().FontScale == expected,
                $"EG-05 scale v{version} {raw} -> {expected}, reload and backup");
        }
    }

    internal static async Task Actions(Action<bool,string> check,string url,string tokenFile,string dir,MonitorSnapshot source,string token)
    {
        using var a=new SyncClient(url,tokenFile);
        using var b=new SyncClient(url,tokenFile);
        using var http=new HttpClient(new HttpClientHandler{UseProxy=false}){ BaseAddress=new Uri(url) };
        const string legacy="/api/v1/health";
        check((await http.GetAsync(legacy)).StatusCode==HttpStatusCode.Unauthorized,"EG-07 v1 unauthenticated 401");
        http.DefaultRequestHeaders.Authorization=new("Bearer",new string('0',64));
        using var wrong = await http.GetAsync(legacy);
        using var wrongAction = await http.PutAsync("/api/v2/environments/peer/dispositions",new StringContent("{}"));
        check(wrong.StatusCode==HttpStatusCode.Unauthorized && (await wrong.Content.ReadAsByteArrayAsync()).Length==0 &&
            wrongAction.StatusCode==HttpStatusCode.Unauthorized, "P4 EG-07 wrong token v1 and v2 disposition 401");
        http.DefaultRequestHeaders.Authorization=new("Bearer",token);
        check((int)(await http.GetAsync(legacy)).StatusCode==426,"P4 EG-05 v1 authenticated 426");
        var raw=SnapshotProjection.Project(source with {EnvironmentId="peer"},"Node B");
        var oldPath=Path.Combine(dir,"prior.json");
        var v1=new HubPage(1,DateTimeOffset.UtcNow,30,[new ReceivedSnapshot(DateTimeOffset.UtcNow.AddSeconds(-5),1,
            raw with {ProtocolVersion=1})]);
        File.WriteAllBytes(oldPath,JsonSerializer.SerializeToUtf8Bytes(v1,Protocol.Json));
        var converted = new SnapshotStore(oldPath,new HubOptions{Listen=["127.0.0.1:0"]},TimeProvider.System).Read();
        check(converted.ProtocolVersion==2 && converted.Environments.Single().Snapshot.Projects[0].Threads[0].MessageFingerprint==null,
            "EG-05 v1 cache imported read-only, no invented message");
        var p=raw.Projects[0];
        var thread=p.Threads[0] with {ExecutionState=ExecutionState.Stopped,ElapsedMs=null,
            Attention=[new(AttentionKind.PendingChoice,AttentionSeverity.NeedsAction,0)]};
        var payload=raw with {Projects=[p with {Threads=[thread]}]};
        await a.PutAsync(payload,0,default);
        var fp=thread.MessageFingerprint!;
        var pin=new DispositionRequest(2,thread.ThreadId,fp,"pin");
        var done=pin with {Action="done"};
        var unpin=pin with {Action="unpin"};
        Task<Disposition?> Change(SyncClient client,DispositionRequest op,long rev) => client.ChangeAsync("peer",op,rev,default);
        async Task<ThreadItem> Current()
        {
            var page=await b.GetAsync(default);
            return SnapshotAggregator.Merge(null,new(page,TimeProvider.System.GetTimestamp()),new(),TimeProvider.System)
                .Projects.Single(x=>x.Source!.Id=="peer").VisibleThreads.Single();
        }
        var race=await Task.WhenAll(Change(a,pin,0),Change(b,pin,0));
        check(race.Count(r=>r?.Revision==1)==1 && race.Count(r=>r==null)==1 && (await Current()).IsManualActionPinned,
            "P4 EG-07 two clients CAS 0 => one 200 one 409");
        await a.PutAsync(payload,1,default);
        check((await Current()).DispositionRevision==1 && (await Change(b,unpin,1))?.Revision==2
            && (await Current()).PrimaryAttention?.Kind==AttentionKind.PendingChoice && (await Change(a,pin,1))==null,
            "P4 EG-02 snapshot preserves pin, unpin restores smart, stale pin rejected");
        await Change(a,done,2);
        check(!(await Current()).HasAttention,"EG-02 done removes smart");
        await Change(b,pin,3);
        check((await Current()).IsManualActionPinned,"EG-02 repin after done");
        await Change(b,unpin,4);
        check(!(await Current()).HasAttention,"EG-02 unpin after done remains done");
        var alerts = thread with {Attention=[.. thread.Attention,new(AttentionKind.Approval,AttentionSeverity.Blocked,0),
            new(AttentionKind.Woke,AttentionSeverity.NeedsAction,0)]};
        await a.PutAsync(payload with {Projects=[p with {Threads=[alerts]}]},2,default);
        var kept=await Current();
        check(kept.HasBlockedAttention && kept.AttentionItems.Any(x=>x.Kind==AttentionKind.Woke) && kept.AttentionItems.Count==2,
            "EG-02 done never suppresses Blocked/Woke");
        var cache=Path.Combine(dir,"hub-cache.json");
        var restored=new SnapshotStore(cache,new HubOptions{Listen=["127.0.0.1:0"]},TimeProvider.System);
        var peer=restored.Read().Environments.Single(e=>e.Snapshot.EnvironmentId=="peer");
        check(peer.Dispositions?.Single().Revision==5 && !File.ReadAllText(cache).Contains("PRIVATE-MESSAGE"),
            "EG-03 action restored, no text");
        var next=thread with {MessageFingerprint=MessageFingerprint.Create("peer","t1","m2")};
        await a.PutAsync(payload with {Projects=[p with {Threads=[next]}]},3,default);
        check(await Change(a,done,5)==null && (await Current()).DispositionRevision==0 &&
            (await Current()).PrimaryAttention?.Kind==AttentionKind.PendingChoice,"P4 EG-03 new fingerprint expires, stale click 409");
        var offline=new SnapshotStore(cache,new HubOptions{Listen=["127.0.0.1:0"]},new TestClock(DateTimeOffset.UtcNow.AddSeconds(31)));
        check(offline.Change("peer",done with {MessageFingerprint=next.MessageFingerprint!},0).Status==409,
            "EG-06 offline action rejected");
    }

    internal static void Layout(Action<bool,string> check,MainWindow win,MonitorSettings initial,MonitorSnapshot live,MonitorSnapshot local)
    {
        var cfg=initial.Clone();
        var root=(Border)win.FindName("RootBorder");
        foreach(var scale in new[]{0.8,1.0,1.4})
        foreach(var edge in new[]{DockEdge.Left,DockEdge.Right,DockEdge.Top})
        foreach(var width in new[]{340,380,900})
        {
            cfg.DockEdge=edge;
            cfg.FontScale=scale;
            cfg.CollapsedWidth=width;
            cfg.ExpandedWidth=Math.Max(380,width);
            var peek=win.SimulateOffscreenLayoutForTest(live,cfg,HudViewMode.Peek,0,0,1920,1032);
            var d=win.SimulateOffscreenLayoutForTest(live,cfg,HudViewMode.Detail,0,0,1920,1032);
            var labels=Walk<TextBlock>(root).Where(x=>x.Text.StartsWith("上次：")).ToArray();
            var buttons=Walk<Button>((StackPanel)win.FindName("ExpandedProjectsList")).ToArray();
            bool Fits(FrameworkElement x)
            {
                var pt=x.TransformToAncestor(root).Transform(new Point(0,0));
                return x.ActualWidth>0 && x.ActualHeight>0 && pt.X>=-0.5 && pt.X+x.ActualWidth<=d.WindowWidthDip+0.5;
            }
            var actual=((TextBlock)win.FindName("TxtBrandTitle")).FontSize;
            check(peek.WindowBottomDip<=1032.5 && peek.OpenDetailButtonBottomDip<=1032.5 && peek.OpenDetailButtonHeightDip>=38
                && d.WindowBottomDip<=1032.5 && d.ExpandedScrollBottomDip<=1032.5 && d.MinTitleActualWidthDip>100
                && !d.AnyThreadTimerClipped && buttons.Length>=3 && buttons.All(Fits) && labels.All(Fits)
                && Math.Abs(actual-Math.Round(14*1.4*scale,1))<0.01,
                $"P4 EG-08 {edge} {scale:P0} {width}/{cfg.ExpandedWidth} DIP font={actual} peek={peek.WindowBottomDip} btn={peek.OpenDetailButtonBottomDip} detail={d.WindowBottomDip} title={d.MinTitleActualWidthDip} clipped={d.AnyThreadTimerClipped} fits={buttons.All(Fits)}");
        }
    }

    internal static void CrossDevice(Action<bool,string> check,string root,MonitorSettings settings)
    {
        string home=Path.Combine(root,"home");
        Fixture.Complete(home);
        SetText(home,"你希望采用方案 A 还是 B？\n[待选方案]");
        var sender = settings.Clone();
        sender.LocalReadEnabled=true;
        sender.CustomT3UserDataDir=home;
        sender.PublishLocalSnapshot=false;
        var receiver=sender.Clone();
        receiver.LocalReadEnabled=false;
        using var api=new SyncClient(settings.HubUrl,Path.Combine(root,"sync.token"));
        var old=api.GetAsync(default).GetAwaiter().GetResult().Environments.Single(e=>e.Snapshot.EnvironmentId=="home");
        var local=new T3StateReader(home).ReadSnapshot(sender);
        var payload=SnapshotProjection.Project(local,"Node B");
        var receipt=api.PutAsync(payload,old.Revision,default).GetAwaiter().GetResult();
        check(receipt!=null && payload.Projects[0].Threads[0].Attention.Single().Kind==AttentionKind.PendingChoice,
            "EG-08 synthetic SQLite to HTTP smart choice");
        MainWindow Create(MonitorSettings config)
        {
            var w=new MainWindow(new SettingsStore(Path.Combine(root,"cross.json")),config);
            w.ConfigureOffscreenEnvironmentForTest(0,0,1920,1032);
            w.OpenDetailDirectlyWithoutClickForTest();
            w.RaiseEvent(new RoutedEventArgs(FrameworkElement.LoadedEvent));
            return w;
        }
        var left=Create(sender);
        var right=Create(receiver);
        Button? FindAction(MainWindow window,string text)
        {
            var projects=(StackPanel)window.FindName("ExpandedProjectsList");
            var project=projects.Children.OfType<Border>().FirstOrDefault(card=>Walk<TextBlock>(card)
                .Any(x=>x.Text=="更新后的标题"));
            return project==null?null:Walk<Button>(project).FirstOrDefault(b=>b.Content?.ToString()==text);
        }
        bool WaitFor(Func<bool> done)
        {
            var start=System.Diagnostics.Stopwatch.StartNew();
            var frame=new System.Windows.Threading.DispatcherFrame();
            var timer=new System.Windows.Threading.DispatcherTimer { Interval=TimeSpan.FromMilliseconds(80) };
            timer.Tick+=(_,_)=>{
                if(done() || start.Elapsed.TotalSeconds>=3) frame.Continue=false;
                else { left.RequestRefreshNow(); right.RequestRefreshNow(); }
            };
            timer.Start();
            System.Windows.Threading.Dispatcher.PushFrame(frame);
            timer.Stop();
            return done();
        }
        try
        {
            bool Both(string label) => FindAction(left,label)!=null && FindAction(right,label)!=null;
            check(WaitFor(()=>Both("✓ 已办") && FindAction(left,"Web打开")!=null && FindAction(right,"Web打开")==null),
                "P4 EG-08 real local and remote show done, Web local only");
            FindAction(right,"✓ 已办")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            check(WaitFor(()=>Both("📌 待处理") && FindAction(left,"✓ 已办")==null),
                "P4 EG-08 remote done reaches local HUD");
            FindAction(left,"📌 待处理")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            check(WaitFor(()=>Both("取消置顶") && Both("✓ 已办")),
                "P4 EG-08 local repin reaches remote HUD");
            var preview=right.BeginSettingsPreviewSessionForTest();
            FindAction(right,"取消置顶")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            right.CancelSettingsPreviewSessionForTest(preview);
            var page=api.GetAsync(default).GetAwaiter().GetResult();
            check(page.Environments.Single(e=>e.Snapshot.EnvironmentId=="home").Dispositions?.Single() is {Revision:2,Pinned:true},
                "P4 EG-02 preview submits no action");
            FindAction(right,"取消置顶")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            check(WaitFor(()=>Both("📌 待处理")),"P4 EG-08 unpin keeps previous done");
        }
        finally {left.PrepareForExit();right.PrepareForExit();}

        foreach(var (kind,label) in new[]{(AttentionKind.PendingAction,"待你处理"),(AttentionKind.PendingConfirm,"待确认"),(AttentionKind.PendingChoice,"待选方案")})
        {
            SetText(home,$"本机离线前的消息。\n[{label}]");
            var data=SnapshotProjection.Project(new T3StateReader(home).ReadSnapshot(sender),"Node B");
            check(data.Projects[0].Threads[0].Attention.Single().Kind==kind,"R11 EG-06 SQLite history "+label);
            var now=DateTimeOffset.UtcNow;
            var view=new RemoteView(new HubPage(2,now,30,[new(now.AddSeconds(-31),1,data)]),TimeProvider.System.GetTimestamp());
            var frozen=SnapshotAggregator.Merge(null,view,receiver,TimeProvider.System);
            var w=new MainWindow(new SettingsStore(Path.Combine(root,"history.json")),receiver);
            var cfg=receiver.Clone();
            cfg.ExpandedWidth=380;
            cfg.FontScale=1.4;
            var m=w.SimulateOffscreenLayoutForTest(frozen,cfg,HudViewMode.Detail,0,0,1920,1032);
            check(frozen.Summary==new SummaryCounts() && FindAction(w,"✓ 已办")==null && FindAction(w,"📌 待处理")==null &&
                Walk<TextBlock>((StackPanel)w.FindName("ExpandedProjectsList")).Any(x=>x.Text=="上次："+label)
                && m.MinTitleActualWidthDip>100 && m.WindowBottomDip<=1032.5,"P4 EG-06 offline "+label);
            w.PrepareForExit();
        }
    }

    internal static IEnumerable<T> Walk<T>(DependencyObject node) where T:DependencyObject
    {
        for (int i=0;i<VisualTreeHelper.GetChildrenCount(node);i++)
        {
            var child=VisualTreeHelper.GetChild(node,i);
            if(child is T target) yield return target;
            foreach(var next in Walk<T>(child)) yield return next;
        }
    }
}
