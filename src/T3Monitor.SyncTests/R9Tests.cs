using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using T3Monitor.Hub;
using T3Monitor.Models;
using T3Monitor.Services;
using T3Monitor.Sync;
using static T3Monitor.Services.T3StateReader;
using T3Monitor.Views;

internal static class R9Tests
{
    private const string Id = "retained-thread";
    private const string Env = "lab";
    private static readonly DateTimeOffset Now = DateTimeOffset.UtcNow;

    private static MonitorSnapshot Source(string text, string message = "m1",
        bool snooze = false, bool reviewer = false, bool woke = false)
    {
        var settings = new MonitorSettings { WorkCharterModeEnabled = true, UiLanguage = "zh-CN", SyncEnabled = true };
        if (reviewer) settings.ThreadRoles[Id] = ThreadRole.Reviewer;
        var row = new RawThreadRow(Id,"p","测试","codex","Astra",null,null,null,null,null,null,null,
            snooze ? Now.AddMinutes(2) : null,Now.AddMinutes(-1),woke ? Now : null,false,Now.AddMinutes(-3),Now);
        var db = new RawDbSnapshot(new() { ["p"] = new("p","测试项目","",null,Now) }, [], [row],
            new() { [Id] = new(Id,"r",1,"completed",Now.AddMinutes(-3),null,null,Now.AddMinutes(-2)) },
            new(),new(),new(),new(),new(),
            new() { [Id] = new(message,"assistant",Now.AddMinutes(-2),text,"r") });
        return BuildMonitorSnapshot(db,settings,Env,"",Now);
    }

    private static MonitorSnapshot Merge(HubPage page, MonitorSnapshot? local = null) =>
        SnapshotAggregator.Merge(local,new RemoteView(page,TimeProvider.System.GetTimestamp()),new(),TimeProvider.System);

    internal static async Task Run(Action<bool,string> check,string root,string token)
    {
        Capacity(check,root);
        foreach (bool snooze in new[]{true,false})
            await Visibility(check,root,token,snooze);

        var dir = Path.Combine(root,"grammar");
        Directory.CreateDirectory(dir);
        var key = Path.Combine(dir,"sync.token");
        SyncTokenStore.Save(key,token);
        await using var app = HubEndpoints.Create(new HubOptions {Listen=["127.0.0.1:0"]},dir,TimeProvider.System,true);
        await app.StartAsync();
        using var api = new SyncClient(app.Urls.Single(),key);
        long revision = 0;
        const string messageId = "private-tag-message-id";
        foreach (var (text,expected) in Phase4Tests.TagCases)
        {
            var source = Source(text,messageId);
            var local = source.Projects.Single().VisibleThreads.Single();
            var wire = SnapshotProjection.Project(source,"测试");
            var receipt = await api.PutAsync(wire,revision,default);
            var page = await api.GetAsync(default);
            var remote = Merge(page).Projects.Single().VisibleThreads.Single();
            revision++;
            check(receipt?.Revision==revision && local.PrimaryAttention?.Kind==expected &&
                remote.PrimaryAttention?.Kind==expected && local.AttentionItems.Count==(expected==null?0:1)
                && remote.AttentionItems.Count==local.AttentionItems.Count && !local.IsUnread
                && remote.LastMessageId==null && remote.LastMessageExcerpt==null && remote.LastMessageTailTooltip==null,
                $"R11 EG-01/08 pair {revision} expected={expected} source={local.PrimaryAttention?.Kind} remote={remote.PrimaryAttention?.Kind}");
            if (text.StartsWith("PRIVATE-TAG-BODY",StringComparison.Ordinal))
            {
                var cache = File.ReadAllText(Path.Combine(dir,"hub-cache.json"));
                var json = JsonSerializer.Serialize(page,Protocol.Json);
                check(!json.Contains(messageId) && !cache.Contains(messageId)
                    && !json.Contains("PRIVATE-TAG-BODY") && !cache.Contains("PRIVATE-TAG-BODY"),
                    "R11 EG-07 tag body and raw message ID absent from Hub and cache");
            }
            if (text.EndsWith("请批准继续。",StringComparison.Ordinal))
                check(local.Bucket==ProjectBucket.Standby && remote.Bucket==ProjectBucket.Standby,
                    "R11 EG-01 untagged Alpha text remains Standby locally and remotely");
        }
        var reviewer = SnapshotProjection.Project(Source("[待确认]",reviewer:true),"测试");
        var result = await api.PutAsync(reviewer,revision,default);
        var hidden = await api.GetAsync(default);
        check(result?.Revision==revision+1 && reviewer.Projects.Length==0
            && hidden.Environments.Single().Snapshot.Projects.Length==0
            && Merge(hidden).Summary.NeedsActionCount==0,"R11 EG-01/08 reviewer tag stays hidden through Hub");
        await app.StopAsync();
    }

    private static void Capacity(Action<bool,string> check,string root)
    {
        var file = Path.Combine(root,"capacity.json");
        var source = SnapshotProjection.Project(Source("请确认。\n[待确认]"),"测试");
        var fp = source.Projects[0].Threads[0].MessageFingerprint!;
        var page = new HubPage(2,Now,30,[new(Now,1,source)]);
        var retained = Enumerable.Range(0,4096).Select(i=>new {EnvironmentId=Env,
            State=new Disposition("other-"+i,fp,true,false,3,Now)}).ToArray();
        var bytes = JsonSerializer.SerializeToUtf8Bytes(new {CacheVersion=1,Page=page,Hidden=retained},Protocol.Json);
        File.WriteAllBytes(file,bytes);
        var opts = new HubOptions {Listen=["127.0.0.1:0"]};
        var store = new SnapshotStore(file,opts,new TestClock(Now));
        check(!store.CacheRecovered && store.Change(Env,new(2,Id,fp,"pin"),0).Status==503
            && File.ReadAllBytes(file).SequenceEqual(bytes) && store.Read().Environments.Single().Dispositions==null,
            "R9 EG-07 4096 retained states reject new key 503, disk unchanged");
        File.Move(file,file+".bak");
        using (var oversized=File.Create(file)) oversized.SetLength(Protocol.MaxPageBytes+1L);
        var recovered = new SnapshotStore(file,opts,new TestClock(Now));
        check(recovered.CacheRecovered && recovered.Change(Env,new(2,Id,fp,"pin"),0).Status==503,
            "R9 EG-05 oversized primary rejected, bounded private backup recovered");
    }

    private static async Task Visibility(Action<bool,string> check,string root,string token,bool snooze)
    {
        var mode = snooze ? "snooze" : "reviewer";
        var dir = Path.Combine(root,mode);
        Directory.CreateDirectory(dir);
        var key = Path.Combine(dir,"sync.token");
        SyncTokenStore.Save(key,token);
        var cache = Path.Combine(dir,"hub-cache.json");
        var options = new HubOptions {Listen=["127.0.0.1:0"]};
        const string ask = "请确认是否推送。\n[待确认]";
        var original = Source(ask);
        var snapshot = SnapshotProjection.Project(original,"测试");
        var fp = snapshot.Projects.Single().Threads.Single().MessageFingerprint!;
        var pin = new DispositionRequest(2,Id,fp,"pin");
        var hidden = SnapshotProjection.Project(Source(ask,snooze:snooze,reviewer:!snooze),"测试");
        await using (var app = HubEndpoints.Create(options,dir,TimeProvider.System,true))
        {
            await app.StartAsync();
            using var api = new SyncClient(app.Urls.Single(),key);
            await api.PutAsync(snapshot,0,default);
            var done = await api.ChangeAsync(Env,pin with { Action="done" },0,default);
            var pinned = await api.ChangeAsync(Env,pin,1,default);
            var unpinned = await api.ChangeAsync(Env,pin with { Action="unpin" },2,default);
            check(done?.Revision==1 && pinned is {Pinned:true,Revision:2} &&
                unpinned is {Done:true,Pinned:false,Revision:3},$"R9 EG-02 {mode} done/pin/unpin 1/2/3");
            await api.PutAsync(hidden,1,default);
            var page = await api.GetAsync(default);
            var json = JsonSerializer.Serialize(page,Protocol.Json);
            check(page.Environments.Single().Snapshot.Projects.Length==0 &&
                (page.Environments.Single().Dispositions?.Length ?? 0)==0 && !json.Contains(fp) && !json.Contains(Id)
                && await api.ChangeAsync(Env,pin,3,default)==null,$"R9 EG-07 {mode} hidden, public no ID/fingerprint, PUT 409");
            await api.PutAsync(hidden,2,default);
            await app.StopAsync();
        }
        check(new FileInfo(cache).Length<=Protocol.MaxPageBytes && File.ReadAllText(cache).Contains(fp)
            && !File.ReadAllText(cache).Contains(token),$"R9 EG-03 {mode} retained privately");
        if (!snooze) File.WriteAllText(cache,"{"); // exercise backup with a retained state
        await using (var restarted = HubEndpoints.Create(options,dir,TimeProvider.System,true))
        {
            await restarted.StartAsync();
            using var api = new SyncClient(restarted.Urls.Single(),key);
            var empty = (await api.GetAsync(default)).Environments.Single();
            check(empty.Snapshot.Projects.Length==0 && (empty.Dispositions?.Length??0)==0 &&
                await api.ChangeAsync(Env,pin,0,default)==null, $"R9 EG-05 {mode} restart hidden, stale pin 409");
            var revived = await api.PutAsync(snapshot,empty.Revision,default);
            var page = await api.GetAsync(default);
            bool Done(MonitorSnapshot s) => s.Summary.NeedsActionCount==0 &&
                s.Projects.Single().VisibleThreads.Single() is
                    {DispositionRevision:3,IsSuppressedByUser:true,HasAttention:false,IsManualActionPinned:false};
            check(Done(Merge(page)) && Done(Merge(page,original)) && await api.ChangeAsync(Env,pin,0,default)==null,
                $"R9 EG-03/07 {mode} restored local/remote done v3, pending=0, stale v0 409");
            var woke = Source(ask,woke:true);
            var wakeReceipt = await api.PutAsync(SnapshotProjection.Project(woke,"测试"),revived!.Revision,default);
            page = await api.GetAsync(default);
            bool OnlyWake(MonitorSnapshot s) => s.Summary.NeedsActionCount==1 &&
                s.Projects.Single().VisibleThreads.Single().AttentionItems.Single().Kind==AttentionKind.Woke;
            check(OnlyWake(Merge(page)) && OnlyWake(Merge(page,woke)),$"R9 EG-06 {mode} Woke alone on same fingerprint");
            await api.PutAsync(hidden,wakeReceipt!.Revision,default);
            var replacement = Source(ask,"m2");
            await api.PutAsync(SnapshotProjection.Project(replacement,"测试"),wakeReceipt.Revision+1,default);
            page = await api.GetAsync(default);
            bool Fresh(MonitorSnapshot s) => s.Projects.Single().VisibleThreads.Single() is
                { DispositionRevision:0, PrimaryAttention.Kind:AttentionKind.PendingConfirm };
            check(Fresh(Merge(page)) && Fresh(Merge(page,replacement)) && await api.ChangeAsync(Env,pin,0,default)==null
                && !File.ReadAllText(cache).Contains(fp),$"R9 EG-03 {mode} replacement reclassified, old fingerprint 409");
            var current = page.Environments.Single();
            var newPin = pin with { MessageFingerprint=current.Snapshot.Projects[0].Threads[0].MessageFingerprint! };
            await api.ChangeAsync(Env,newPin,0,default);
            await api.PutAsync(hidden,current.Revision,default);
            await api.PutAsync(current.Snapshot,current.Revision+1,default);
            var after = await api.GetAsync(default);
            check(after.Environments.Single().Dispositions?.Single() is {Pinned:true,Done:false,Revision:1}
                && Merge(after).Projects.Single().PrimaryThread?.IsManualActionPinned==true
                && Merge(after,replacement).Projects.Single().PrimaryThread?.IsManualActionPinned==true,
                $"R9 EG-03 {mode} active pin also survives hiding");
            await restarted.StopAsync();
        }
    }

    internal static void Preview(Action<bool,string> check,string root,MonitorSettings settings)
    {
        var committed=settings.Clone();
        committed.LocalReadEnabled=true;
        committed.PublishLocalSnapshot=true;
        // A quiet, non-WAL fixture prevents SQLite shared-memory file events from
        // standing in for the coordinator's independent ten-second timer.
        var quiet=Path.Combine(root,"preview-source");
        Fixture.Create(quiet,"home");
        Fixture.Complete(quiet);
        Phase4Tests.SetText(quiet,"请确认是否继续。\n[待确认]");
        using (var db=new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={Path.Combine(quiet,"statev2.sqlite")};Pooling=false"))
        {
            db.Open();
            using var cmd=db.CreateCommand();
            cmd.CommandText="PRAGMA journal_mode=DELETE";
            check((string?)cmd.ExecuteScalar()=="delete","R9 EG-08 isolated preview source without WAL activity");
        }
        committed.CustomT3UserDataDir=quiet;
        committed.EnvironmentDisplayName="committed";
        var file=Path.Combine(root,"preview.json");
        var store=new SettingsStore(file);
        store.Save(committed);
        var initial=File.ReadAllBytes(file);
        using var api=new SyncClient(settings.HubUrl,Path.Combine(root,"sync.token"));
        var window=new MainWindow(store,committed);
        window.ConfigureOffscreenEnvironmentForTest(0,0,1920,1032);
        window.OpenDetailDirectlyWithoutClickForTest();
        ReceivedSnapshot Home() => api.GetAsync(default).GetAwaiter().GetResult().Environments.Single(e=>e.Snapshot.EnvironmentId=="home");
        void PumpUntil(Func<bool> ready,int seconds)
        {
            var start=System.Diagnostics.Stopwatch.StartNew();
            var frame=new DispatcherFrame();
            var timer=new DispatcherTimer {Interval=TimeSpan.FromMilliseconds(150)};
            timer.Tick+=(_,_)=>{if(ready() || start.Elapsed.TotalSeconds>=seconds) frame.Continue=false;};
            timer.Start();
            Dispatcher.PushFrame(frame);
            timer.Stop();
        }
        try
        {
            window.RaiseEvent(new RoutedEventArgs(FrameworkElement.LoadedEvent));
            var list=(StackPanel)window.FindName("ExpandedProjectsList");
            Button? Pin() => Phase4Tests.Walk<Button>(list).FirstOrDefault(b=>b.Content?.ToString()=="📌 待处理");
            PumpUntil(()=>Home().Snapshot.DisplayName=="committed" && Pin()!=null,3);
            var before=Home();
            var rollback=window.BeginSettingsPreviewSessionForTest();
            var candidate=committed.Clone();
            candidate.EnvironmentDisplayName="draft";
            candidate.ThreadRoles["t1"]=ThreadRole.Reviewer;
            window.PreviewSettingsForTest(candidate);
            var button=Pin();
            button?.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            window.RequestRefreshNow(); // render the draft locally; do not drive network refresh
            PumpUntil(()=>Home().ServerReceivedAt-before.ServerReceivedAt>TimeSpan.FromSeconds(8),13);
            var after=Home();
            var elapsed=(after.ServerReceivedAt-before.ServerReceivedAt).TotalSeconds;
            check(button!=null && after.Revision>before.Revision && elapsed>8 &&
                after.Snapshot.DisplayName=="committed" && after.Snapshot.Projects.Single().Threads.Single().Role!=ThreadRole.Reviewer,
                $"R9 EG-08 committed heartbeat during preview: {elapsed:F1}s, revision {before.Revision}->{after.Revision}");
            check(after.Dispositions?.Single().Revision==before.Dispositions?.Single().Revision &&
                before.Dispositions?.Single().Revision==3 && initial.SequenceEqual(File.ReadAllBytes(file)),
                "R9 EG-02 preview click blocked, revision=3 and config unchanged");
            window.CancelSettingsPreviewSessionForTest(rollback);
        }
        finally { window.PrepareForExit(); }
    }
}
