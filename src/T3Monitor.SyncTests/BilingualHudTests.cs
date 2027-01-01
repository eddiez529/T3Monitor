using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using T3Monitor.Models;
using T3Monitor.Services;
using T3Monitor.Sync;
using T3Monitor.Views;

internal static class BilingualHudTests
{
    internal static void Run(Action<bool,string> check,string root,HubPage live,HubPage stale)
    {
        SourceTransitions(check,root);
        NativeTimers(check,root);
        var cfg=new MonitorSettings { UiLanguage="zh-CN",CustomT3UserDataDir=root };
        var win=new MainWindow(new SettingsStore(Path.Combine(root,"bilingual.json")),cfg);
        win.ConfigureOffscreenEnvironmentForTest(0,0,1920,1032);
        var list=(StackPanel)win.FindName("ExpandedProjectsList");
        var dlg=new SettingsWindow(cfg,[],x=>win.PreviewSettingsForTest(x),(_,_)=>false);
        var picker=(ComboBox)dlg.FindName("LanguagePicker");
        var tabs=(TabControl)dlg.FindName("MainTabs");
        foreach (var language in new[]{"en-US","zh-CN"})
        {
            bool en=language=="en-US";
            picker.SelectedIndex=en?2:1;
            cfg.UiLanguage=language;
            check(tabs.Items.Count==3 && ((TabItem)tabs.Items[0]).Header.ToString()==(en?"Display":"停靠与显示")
                && dlg.Title==(en?"T3 Monitor settings":"T3 Monitor 设置") &&
                ((TextBlock)win.FindName("TxtBlockedLabel")).Text.Trim()==(en?"Blocked":"阻塞"),
                "EG-08 language picker updates open windows "+language);
            check(UiText.DisplayMetadata("已隐藏")==UiText.DisplayMetadata("[redacted]") &&
                UiText.DisplayMetadata("[redacted]")==(en?"[redacted]":"已隐藏"),
                "legacy and current redaction markers use local language");
            foreach(var tab in new[]{0,1,2})
            {
                tabs.SelectedIndex=tab;
                var panel=(Grid)dlg.Content;
                panel.Measure(new Size(530,680));
                panel.Arrange(new Rect(0,0,530,680));
                panel.UpdateLayout();
                check(((TabItem)tabs.Items[tab]).ActualWidth>0 && panel.ActualHeight<=680.5,
                    $"EG-08 {language} settings tab {tab}");
            }
            foreach (var page in new[]{live,stale})
            {
                var snapshot=SnapshotAggregator.Merge(null,new(page,TimeProvider.System.GetTimestamp()),cfg,TimeProvider.System);
                foreach(var edge in new[]{DockEdge.Top,DockEdge.Left,DockEdge.Right})
                foreach(var scale in new[]{0.8,1.0,1.4})
                foreach(var width in new[]{340,380,900})
                {
                    cfg.DockEdge=edge;
                    cfg.FontScale=scale;
                    cfg.CollapsedWidth=width;
                    cfg.ExpandedWidth=Math.Max(380,width);
                    var slim=win.SimulateOffscreenLayoutForTest(snapshot,cfg,HudViewMode.Slim,0,0,1920,1032);
                    var peek=win.SimulateOffscreenLayoutForTest(snapshot,cfg,HudViewMode.Peek,0,0,1920,1032);
                    var detail=win.SimulateOffscreenLayoutForTest(snapshot,cfg,HudViewMode.Detail,0,0,1920,1032);
                    var texts=Phase4Tests.Walk<TextBlock>(list).Select(x=>x.Text).ToArray();
                    var offline=page==stale;
                    check(slim.WindowWidthDip==peek.WindowWidthDip && peek.OpenDetailButtonHeightDip>=38 &&
                        peek.OpenDetailButtonBottomDip<=1032.5 && detail.WindowBottomDip<=1032.5 &&
                        detail.MinTitleActualWidthDip>100 && !detail.AnyThreadTimerClipped &&
                        !texts.Any(x=>x is "Direct" or "Team" or "Team+A") &&
                        (!offline || texts.Contains(en?"Last: Approval":"上次：卡在审批")),
                        $"EG-08 {language} {edge} {scale:P0} {width} DIP offline={offline} minTitle={detail.MinTitleActualWidthDip:F1} clipped={detail.AnyThreadTimerClipped}");
                }
            }
        }
        var blockedPath=Path.Combine(root,"unwritable");
        Directory.CreateDirectory(blockedPath);
        var blockedStore=new SettingsStore(blockedPath);
        var other=new MainWindow(blockedStore,cfg);
        var save=typeof(MainWindow).GetMethod("SaveDialog", System.Reflection.BindingFlags.NonPublic |
            System.Reflection.BindingFlags.Instance)!;
        var tokenFile=Path.Combine(root,"sync.token");
        var before=File.ReadAllBytes(tokenFile);
        var replacement=Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32));
        var result=(bool)save.Invoke(other,[cfg,replacement,null])!;
        check(!result && Directory.Exists(blockedPath) && File.ReadAllBytes(tokenFile).SequenceEqual(before),
            "EG-07 failed settings replacement rolls back token bytes");
        other.PrepareForExit();
        win.PrepareForExit();
        dlg.Close();
    }

    private static void SourceTransitions(Action<bool,string> check, string root)
    {
        var original = Path.Combine(root,"original");
        var preview = Path.Combine(root,"preview-a");
        var missing = Path.Combine(root,"missing-b");
        Fixture.Create(original,"initial");
        Fixture.Create(preview,"preview");
        Fixture.Complete(preview);
        Phase4Tests.SetText(preview,"Ready\n[NEEDS-ACTION]");
        var cfg = new MonitorSettings { CustomT3UserDataDir=original, UiLanguage="zh-CN" };
        var store = new SettingsStore(Path.Combine(root,"source.json"));
        store.Save(cfg);
        var win = new MainWindow(store,cfg);
        win.ConfigureOffscreenEnvironmentForTest(0,0,1920,1032);
        win.OpenDetailDirectlyWithoutClickForTest();
        var list = (StackPanel)win.FindName("ExpandedProjectsList");
        var banner = (TextBlock)win.FindName("TxtErrorBanner");
        var draft = cfg.Clone();
        draft.CustomT3UserDataDir = preview;
        draft.UiLanguage = "en-US";
        var source = new T3StateReader(original).ReadSnapshot(cfg);
        var sample = new T3StateReader(preview).ReadSnapshot(draft);
        var save = typeof(MainWindow).GetMethod("SaveDialog",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
        var open = typeof(MainWindow).GetField("_isSettingsOpen",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;

        Button Preview()
        {
            win.PreviewSettingsForTest(draft);
            win.DeliverRefreshResultForTest(sample);
            return Phase4Tests.Walk<Button>(list).Single(b => (string)b.Content=="✓ Done");
        }

        void Save(MonitorSettings value)
        {
            if (!(bool)save.Invoke(win,[value,"",null])!) throw new InvalidDataException("Settings save failed");
            open.SetValue(win,false);
        }

        try
        {
            win.DeliverRefreshResultForTest(source);
            var initialOrder = win.CurrentRenderedProjectIdsForTest.ToArray();
            win.DeliverRefreshResultForTest(source with { ReadError="Transient failure" });
            check(win.HasLatestRawSnapshotForTest && banner.Text.Contains("Transient failure") &&
                banner.Text.Contains("旧快照") && list.Children.OfType<Border>().Count()==1,
                "R1-2 transient same-source failure retains last committed frame with stale warning");
            win.DeliverRefreshResultForTest(source);

            var rollback = win.BeginSettingsPreviewSessionForTest();
            var oldButton = Preview();
            win.CancelSettingsPreviewSessionForTest(rollback);
            oldButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            check(win.CurrentRenderedProjectIdsForTest.SequenceEqual(initialOrder) && LocalText.Chinese &&
                store.Load().CustomT3UserDataDir==original && store.Load().LocalDispositions.Count==0 &&
                Phase4Tests.Walk<Button>(list).Any(b=>b.Content?.ToString()=="📌 待处理"),
                "R1-2 cancel restores committed language, order and original source");

            win.BeginSettingsPreviewSessionForTest();
            Preview();
            var same = cfg.Clone();
            same.CustomT3UserDataDir = Path.Combine(original,".");
            Save(same);
            win.DeliverRefreshResultForTest(source with { ReadError="Transient failure" });
            check(win.HasLatestRawSnapshotForTest && banner.Text.Contains("旧快照") &&
                Phase4Tests.Walk<Button>(list).Any(b=>b.Content?.ToString()=="📌 待处理"),
                "R1-2 normalized equivalent source restores pre-preview snapshot on save");

            win.BeginSettingsPreviewSessionForTest();
            var done = Preview();
            var target = draft.Clone();
            target.CustomT3UserDataDir = missing;
            string? actualFailure = null;
            var frame = new DispatcherFrame();
            win.ReadErrorOccurred += (message,_) =>
            {
                if (message == "T3 database not found")
                {
                    actualFailure = message;
                    frame.Continue = false;
                }
            };
            Save(target);
            var immediatelyCleared = !win.HasLatestRawSnapshotForTest &&
                !Phase4Tests.Walk<Button>(list).Any();
            var deadline = new DispatcherTimer { Interval = TimeSpan.FromSeconds(3) };
            deadline.Tick += (_,_) => frame.Continue=false;
            deadline.Start();
            Dispatcher.PushFrame(frame);
            deadline.Stop();
            done.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            var saved = store.Load();
            check(immediatelyCleared && actualFailure=="T3 database not found" &&
                !win.HasLatestRawSnapshotForTest && !win.CurrentRenderedProjectIdsForTest.Any() &&
                !Phase4Tests.Walk<Button>(list).Any() && banner.Text.Contains("T3 database not found") &&
                saved.CustomT3UserDataDir==missing && saved.LocalDispositions.Count==0,
                $"R1-2 preview A -> missing B, cleared={immediatelyCleared}, callback={actualFailure}, rows={win.CurrentRenderedProjectIdsForTest.Count}, dispositions={saved.LocalDispositions.Count}");
        }
        finally { win.PrepareForExit(); }
    }

    private static void NativeTimers(Action<bool,string> check, string root)
    {
        var dir = Path.Combine(root,"native");
        Fixture.Create(dir,"native");
        var now = DateTimeOffset.UtcNow;
        using (var db = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={Path.Combine(dir,"statev2.sqlite")};Pooling=false"))
        {
            db.Open();
            using var cmd = db.CreateCommand();
            cmd.CommandText = """
                UPDATE orchestration_v2_projection_runs SET requested_at=$start;
                INSERT INTO orchestration_v2_projection_threads VALUES ('child','p1','Child','antigravity','instance',NULL,$start,$start,NULL,NULL,
                  '{"lineage":{"parentThreadId":"t1","relationshipToParent":"subagent"}}');
                INSERT INTO orchestration_v2_projection_runs VALUES ('rc','child',1,'running',$start,NULL,'{}');
                INSERT INTO orchestration_v2_projection_subagents VALUES ('one','t1','provider_native','antigravity','instance','child','running',NULL,$start,NULL,$start,'{"title":"Alpha","model":"demo"}');
                INSERT INTO orchestration_v2_projection_subagents VALUES ('two','t1','provider_native','codex','instance',NULL,'running',NULL,$start,NULL,$start,'{"title":"Beta","model":"demo"}');
                INSERT INTO orchestration_v2_projection_runtime_requests VALUES ('req','child','command','pending',$approval,'{}');
                INSERT INTO orchestration_v2_projection_turn_items VALUES ('item','t1','r1',1,'link_request','pending',$link,'{}');
                """;
            cmd.Parameters.AddWithValue("$start",now.AddMinutes(-25).ToString("O"));
            cmd.Parameters.AddWithValue("$approval",now.AddMinutes(-18).ToString("O"));
            cmd.Parameters.AddWithValue("$link",now.AddMinutes(-10).ToString("O"));
            cmd.ExecuteNonQuery();
        }
        var cfg = new MonitorSettings { CustomT3UserDataDir=dir, ExpandedWidth=380, FontScale=1.4, UiLanguage="zh-CN" };
        var local = new T3StateReader(dir).ReadSnapshot(cfg);
        var row = local.Projects.Single().VisibleThreads.Single();
        check(row.AttentionItems is [{Kind:AttentionKind.NeedsYou},{Kind:AttentionKind.Approval}] &&
            row.ActiveSubagents.Count==2 && row.IsActivelyExecuting &&
            row.AttentionItems[0].OccurredAt==now.AddMinutes(-10) && row.AttentionItems[1].OccurredAt==now.AddMinutes(-18),
            "R1-4 running parent link_request 10m + running child command 18m");
        var wire = SnapshotProjection.Project(local,"Source");
        var bytes = System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(wire,Protocol.Json);
        var restored = Protocol.Validate(Protocol.Decode<WireSnapshot>(bytes));
        using var doc = System.Text.Json.JsonDocument.Parse(bytes);
        var agents = doc.RootElement.GetProperty("projects")[0].GetProperty("threads")[0].GetProperty("subagents");
        check(agents.GetArrayLength()==2 && agents.EnumerateArray().All(sub =>
            sub.EnumerateObject().Select(pair=>pair.Name).ToHashSet().SetEquals(["origin","modelShort","elapsedMs"])),
            "R1-3 v2 subagent exact fields, no provider");
        var page = new HubPage(2,now,30,[new(now,1,restored)]);
        var remote = SnapshotAggregator.Merge(null,new(page,TimeProvider.System.GetTimestamp()),cfg,TimeProvider.System);
        var win = new MainWindow(new SettingsStore(Path.Combine(dir,"layout.json")),cfg);
        win.ConfigureOffscreenEnvironmentForTest(0,0,1920,1032);
        var list = (StackPanel)win.FindName("ExpandedProjectsList");
        var cards = (System.Windows.Controls.Primitives.UniformGrid)win.FindName("CollapsedProjectsList");
        try
        {
            foreach (var lang in new[]{"zh-CN","en-US"})
            {
                cfg.UiLanguage=lang;
                UiText.Apply(lang);
                var native=lang=="en-US"?"Native":"原生";
                var agy=lang=="en-US"?"Agy native":"Agy原生";
                var codex=lang=="en-US"?"Codex native":"Codex原生";
                check((row.ActiveSubagents[0] with { Provider="claude" }).OriginBadge==(lang=="en-US"?"Claude native":"Claude原生"),
                    "R1-3 known Claude provider "+lang);
                check((row.ActiveSubagents[0] with { Provider="unknown",ModelLabel="Codex" }).OriginBadge==native,
                    "R1-3 unknown provider ignores model alias "+lang);
                foreach (var snapshot in new[]{local,remote})
                foreach (var edge in new[]{DockEdge.Top,DockEdge.Left,DockEdge.Right})
                {
                    cfg.DockEdge=edge;
                    var side=ReferenceEquals(snapshot,remote)?"remote":"local";
                    win.SimulateOffscreenLayoutForTest(snapshot,cfg,HudViewMode.Peek,0,0,1920,1032);
                    string tips=string.Join("\n",Phase4Tests.Walk<Border>(cards).Select(b=>b.ToolTip as string));
                    var layout=win.SimulateOffscreenLayoutForTest(snapshot,cfg,HudViewMode.Detail,0,0,1920,1032);
                    var labels=Phase4Tests.Walk<TextBlock>(list).Select(b=>b.Text).ToList();
                    bool Both(string badge) => labels.Contains(badge) && tips.Contains("["+badge+"]");
                    check(side=="local" ? Both(agy) && Both(codex) :
                        Both(native) && labels.Count(text=>text==native)==2 &&
                        !labels.Contains(codex) && !tips.Contains(codex) && !tips.Contains(agy),
                        $"R1-3 {lang} {side} {edge} detail and peek tooltip");
                    var timers=Phase4Tests.Walk<TextBlock>(list).Where(b=>b.Tag as string=="ThreadTimerText").ToArray();
                    check(timers.Length==2 && timers.Any(b=>b.Text.Contains((lang=="en-US"?"Action needed":"需你操作")+" (+1)") &&
                        b.Text.Contains("10m ")) && timers.All(b=>b.ActualHeight>0 && b.ActualWidth>0) &&
                        layout.MinTitleActualWidthDip>100 && !layout.AnyThreadTimerClipped &&
                        layout.WindowBottomDip<=1032.5 && layout.ExpandedScrollBottomDip<=1032.5,
                        $"R1-4 {lang} {side} {edge} 380 DIP 140% timers={timers.Length} minTitle={layout.MinTitleActualWidthDip:F1} clipped={layout.AnyThreadTimerClipped}");
                }
            }
        }
        finally { win.PrepareForExit(); UiText.Apply("zh-CN"); }
    }
}
