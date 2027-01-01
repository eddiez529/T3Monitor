using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Threading;
using T3Monitor.Models;
using T3Monitor.Services;
using T3Monitor.Views;
using T3Monitor.Sync;

internal static class HudTests
{
    private static IEnumerable<T> Find<T>(DependencyObject parent) where T : DependencyObject
    {
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            var child = VisualTreeHelper.GetChild(parent,i);
            if (child is T target) yield return target;
            foreach (var item in Find<T>(child)) yield return item;
        }
    }

    internal static void Run(Action<bool,string> check, string root, MonitorSettings settings,
        MonitorSnapshot live, MonitorSnapshot expired, MonitorSnapshot local,
        HubPage noSamples, HubPage knownZero, HubPage onlinePage, HubPage offlinePage)
    {
        Exception? failure = null;
        // The viewport matrix shares the one WPF Application but has its own
        // deadline. Allow headroom for slower CI runners (software WPF rendering
        // plus the 10 s heartbeat check) while still failing promptly on hangs.
        var originalBudget = TimeSpan.FromSeconds(90);
        var shortAreaAndShutdownBudget = TimeSpan.FromSeconds(90);
        var original = new System.Diagnostics.Stopwatch();
        var originalComplete = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sta = new Thread(() =>
        {
            try
            {
                IsolatedHudHost.Start(check);
                AdaptiveLayoutTests.Run(check,root);
                AdaptiveLayoutTests.FontScales(check,root);
                BilingualHudTests.Run(check,root,onlinePage,offlinePage);
                var store = new SettingsStore(Path.Combine(root,"test-ui.json"));
                var win = new MainWindow(store,new MonitorSettings { CustomT3UserDataDir=root, WorkCharterModeEnabled = true, UiLanguage = "zh-CN" });
                win.ConfigureOffscreenEnvironmentForTest(0,0,1920,1032);
                T Get<T>(string name) => (T)win.FindName(name);
                var cards = Get<UniformGrid>("CollapsedProjectsList");
                var list = Get<StackPanel>("ExpandedProjectsList");
                var banner = Get<Border>("ErrorBanner");
                var blocked = Get<TextBlock>("TxtBlockedCount");
                var projects = Get<TextBlock>("TxtProjectCount");
                bool Unknown() => blocked.Text == "?" && projects.Text == "— 项目" && cards.Children.Count == 0
                    && banner.Visibility == Visibility.Visible && Get<TextBlock>("TxtErrorBanner").Text.Contains("首读失败");
                win.EnterPeekForTest();
                win.DeliverRefreshResultForTest(local with { ReadError = "首读失败" });
                var rollback = win.BeginSettingsPreviewSessionForTest();
                win.PreviewSettingsForTest(new MonitorSettings { WorkCharterModeEnabled = true, UiLanguage = "zh-CN",ShowSnoozed=true});
                win.DeliverRefreshResultForTest(live);
                check(!Unknown() && cards.Children.Count == 2 && blocked.Text == "1" && banner.Visibility == Visibility.Collapsed,
                    "EG-04 negative control: populated preview rejected by unknown-state predicate");
                win.CancelSettingsPreviewSessionForTest(rollback);
                check(Unknown() && !win.IsVisible && !File.Exists(store.ConfigPath),
                    $"EG-02/08 P2 cancel: blocked={blocked.Text} projects={projects.Text} cards={cards.Children.Count} banner={banner.Visibility} Show=false");
                win.DeliverRefreshResultForTest(local);
                check(banner.Visibility == Visibility.Collapsed && cards.Children.Count == 1, "EG-08 recovered local read clears error");
                var cfg = settings.Clone();
                cfg.FontScale = 1.4;
                cfg.CollapsedWidth = 340;
                cfg.ExpandedWidth = 380;
                cfg.ExpandedMaxHeight = 1000;
                cfg.EdgeOffset = 780;
                cfg.CollapsedMaxProjects = 3;
                foreach (var side in new[]{DockEdge.Left,DockEdge.Right,DockEdge.Top})
                {
                    cfg.DockEdge = side;
                    var peek = win.SimulateOffscreenLayoutForTest(live,cfg,HudViewMode.Peek,0,0,1920,1032);
                    var labels = Find<TextBlock>(cards).Where(t => t.ActualWidth > 0 && t.ActualHeight > 0)
                        .SelectMany(t => t.Inlines.OfType<System.Windows.Documents.Run>())
                        .Select(r => r.Text.Trim()).Where(t => t.StartsWith('[')).ToArray();
                    var badge = labels.Order().SequenceEqual(new[] { "[Node B]", "[Node A]" }.Order());
                    check(peek.WindowBottomDip <= 1032.5 && peek.OpenDetailButtonBottomDip <= 1032.5 &&
                        peek.OpenDetailButtonHeightDip >= 38 && badge && cards.Columns == 1,
                        $"EG-08 {side} 340 DIP 140% Peek badge={badge} labels={string.Join("/",labels)} bottom={peek.WindowBottomDip:F1} button={peek.OpenDetailButtonBottomDip:F1} h={peek.OpenDetailButtonHeightDip:F1} DIP");
                    var detail = win.SimulateOffscreenLayoutForTest(live,cfg,HudViewMode.Detail,0,0,1920,1032);
                    var env = Get<ComboBox>("EnvironmentFilter");
                    check(detail.WindowBottomDip <= 1032.5 && detail.ExpandedScrollBottomDip <= 1032.5 &&
                        detail.MinTitleActualWidthDip > 100 && !detail.AnyThreadTimerClipped && env.Visibility == Visibility.Visible &&
                        env.Items.Count == 3 && env.ActualWidth is > 0 and <= 190,
                        $"EG-08 {side} 380 DIP 140% Detail bottom={detail.WindowBottomDip:F1} scroll={detail.ExpandedScrollBottomDip:F1} title={detail.MinTitleActualWidthDip:F1} clipped={detail.AnyThreadTimerClipped} picker={env.ActualWidth:F1} DIP");
                }
                var actions = Find<Button>(list).Select(b => b.Content?.ToString()).ToArray();
                var menus = Find<FrameworkElement>(list).Select(x=>x.ContextMenu).OfType<ContextMenu>().ToArray();
                check(actions.Count(x=>x=="复制标题")==2 && actions.Count(x=>x=="📌 待处理")==1 && actions.Length==3
                    && menus.Length==4 && menus.All(m=>m.Items.OfType<MenuItem>().All(x=>x.Header.ToString() is "复制标题" or "📌 待处理")),
                    $"EG-08 remote copy-title and fingerprint-bound actions only, buttons={actions.Length}, menus={menus.Length}");
                var filter = Get<ComboBox>("EnvironmentFilter");
                filter.SelectedIndex = 1;
                check(list.Children.Count == 1 && projects.Text == "2 项目", "EG-08 environment filter shows 1, global summary remains 2");
                filter.SelectedIndex = 0;
                win.SimulateOffscreenLayoutForTest(expired,cfg,HudViewMode.Detail,0,0,1920,1032);
                check(Find<TextBlock>(list).Any(x=>x.Text.Contains("离线 · 最后同步")) &&
                    Find<TextBlock>(list).Any(x=>x.Text.Contains("上次运行 02m 00s")) &&
                    Get<TextBlock>("TxtWorkingCount").Text=="1", "EG-06/08 offline last-sync label and frozen 02m 00s, live=1");
                win.SimulateOffscreenLayoutForTest(local,new MonitorSettings { WorkCharterModeEnabled = true, UiLanguage = "zh-CN" },HudViewMode.Detail,0,0,1920,1032);
                check(filter.Visibility == Visibility.Collapsed && Find<Button>(list).Any(x=>x.Content?.ToString()=="Web打开"),
                    "EG-08 single local source retains Web, no picker");
                Phase4Tests.Layout(check,win,cfg,live,local);

                // UX fix regressions: (1) Slim and Peek widths/left match identically across edges/scales/widths;
                // (2) Single project with multiple attention threads renders every attention badge in Peek matching header count.
                bool slimPeekAligned = true;
                foreach (var edge in new[] { DockEdge.Top, DockEdge.Left, DockEdge.Right })
                foreach (var fs in new[] { 0.8, 1.0, 1.4 })
                foreach (var w in new double[] { 340, 900 })
                {
                    var sCfg = new MonitorSettings { WorkCharterModeEnabled = true, UiLanguage = "zh-CN", DockEdge = edge, EdgeOffset = edge == DockEdge.Top ? -1 : 180, CollapsedWidth = w, ExpandedWidth = w, FontScale = fs };
                    var mSlim = win.SimulateOffscreenLayoutForTest(live, sCfg, HudViewMode.Slim, 0, 0, 1920, 1032);
                    var mPeek = win.SimulateOffscreenLayoutForTest(live, sCfg, HudViewMode.Peek, 0, 0, 1920, 1032);
                    if (Math.Abs(mSlim.WindowWidthDip - mPeek.WindowWidthDip) > 0.5 || Math.Abs(mSlim.WindowLeftDip - mPeek.WindowLeftDip) > 0.5)
                        slimPeekAligned = false;
                }
                check(slimPeekAligned, "EG-08 UX fix: Slim and Peek widths/positions match identically across Top/Left/Right, 80/100/140%, 340/900 DIP");

                var tNow = DateTimeOffset.UtcNow;
                var att1 = new AttentionItem { Kind = AttentionKind.PendingConfirm, Severity = AttentionSeverity.NeedsAction, Label = "待确认", OccurredAt = tNow.AddMinutes(-2), SourceThreadId = "t_o" };
                var att2 = new AttentionItem { Kind = AttentionKind.PendingConfirm, Severity = AttentionSeverity.NeedsAction, Label = "待确认", OccurredAt = tNow.AddMinutes(-10), SourceThreadId = "t_sched" };
                var attSub = new AttentionItem { Kind = AttentionKind.Approval, Severity = AttentionSeverity.Blocked, Label = "卡在审批", OccurredAt = tNow.AddMinutes(-1), SourceThreadId = "t_sub" };
                var rowO = new ThreadItem { ThreadId = "t_o", ProjectId = "p_fm", ProjectTitle = "演示项目", Title = "演示项目 O 1226", Role = ThreadRole.Orchestrator, IsRoleConfirmed = true, Provider = "codex", ModelRaw = "gpt-6.3-astra", ModelShort = "Astra H", ExecutionState = ExecutionState.Stopped, Bucket = ProjectBucket.Attention, PriorityTimestamp = att1.OccurredAt, AttentionItems = [att1] };
                var rowS = new ThreadItem { ThreadId = "t_sched", ProjectId = "p_fm", ProjectTitle = "演示项目", Title = "演示项目｜晨检 1226", Role = ThreadRole.Scheduled, IsRoleConfirmed = true, Provider = "antigravity", ModelRaw = "gemini-4-neon", ModelShort = "Neon", ExecutionState = ExecutionState.Stopped, Bucket = ProjectBucket.Attention, PriorityTimestamp = att2.OccurredAt, AttentionItems = [att2] };
                var rowSub = new ThreadItem { ThreadId = "t_sub", ProjectId = "p_fm", ProjectTitle = "演示项目", Title = "不应显示的委派子代理", Role = ThreadRole.Subagent, IsRoleConfirmed = true, ParentThreadId = "t_o", Provider = "codex", ModelRaw = "gpt-6.3-astra", ModelShort = "Astra H", ExecutionState = ExecutionState.Working, Bucket = ProjectBucket.Attention, PriorityTimestamp = attSub.OccurredAt, AttentionItems = [attSub] };
                var projMulti = new ProjectItem { ProjectId = "p_fm", Title = "演示项目", WorkspaceRoot = "", CharterMode = "Team", Bucket = ProjectBucket.Attention, HasBlockedAttention = false, HeadlineLabel = "待确认", PriorityTimestamp = att1.OccurredAt, PrimaryThread = rowO, VisibleThreads = [rowO, rowS, rowSub], ActiveWorkingThreads = [rowSub] };
                var snapMulti = new MonitorSnapshot { CapturedAt = tNow, EnvironmentId = "office", T3Origin = "", Projects = [projMulti], AllActiveTopLevelThreads = [rowO, rowS], Summary = new SummaryCounts { NeedsActionCount = 2, ActiveProjectCount = 1, ActiveThreadCount = 2 } };
                var mMultiWide = win.SimulateOffscreenLayoutForTest(snapMulti, new MonitorSettings { WorkCharterModeEnabled = true, UiLanguage = "zh-CN", DockEdge = DockEdge.Top, CollapsedWidth = 900, FontScale = 1.0 }, HudViewMode.Peek, 0, 0, 1920, 1032);
                var badgeTextsWide = Find<TextBlock>(cards).Select(tb => tb.Text).ToArray();
                var mMultiNarrow = win.SimulateOffscreenLayoutForTest(snapMulti, new MonitorSettings { WorkCharterModeEnabled = true, UiLanguage = "zh-CN", DockEdge = DockEdge.Left, EdgeOffset = 780, CollapsedWidth = 340, FontScale = 1.4 }, HudViewMode.Peek, 0, 0, 1920, 1032);
                var badgeTextsNarrow = Find<TextBlock>(cards).Select(tb => tb.Text).ToArray();
                check(Get<TextBlock>("TxtActionCount").Text == "2"
                    && badgeTextsWide.Any(x => x.StartsWith("O 1226 待确认")) && badgeTextsWide.Any(x => x.StartsWith("定时·晨检 1226 待确认"))
                    && !badgeTextsWide.Any(x => x.Contains("不应显示的委派子代理"))
                    && badgeTextsNarrow.Any(x => x.StartsWith("O 1226 待确认")) && badgeTextsNarrow.Any(x => x.StartsWith("定时·晨检 1226 待确认"))
                    && !badgeTextsNarrow.Any(x => x.Contains("不应显示的委派子代理"))
                    && mMultiWide.WindowBottomDip <= 1032.5 && mMultiNarrow.WindowBottomDip <= 1032.5 && mMultiNarrow.OpenDetailButtonHeightDip >= 38,
                    "EG-08 UX fix: Peek card renders short titles for top-level threads only (O 1226 + 定时·晨检 1226, excludes subagents) at 900 @ 100% and 340 @ 140%");

                win.PrepareForExit();

                var viewerSettings = cfg.Clone();
                viewerSettings.LocalReadEnabled = false;
                var viewer = new MainWindow(store,viewerSettings);
                viewer.ConfigureOffscreenEnvironmentForTest(0,0,1920,1032);
                viewer.OpenDetailDirectlyWithoutClickForTest();
                var details = (StackPanel)viewer.FindName("ExpandedProjectsList");
                var error = (Border)viewer.FindName("ErrorBanner");
                string Text(string name) => ((TextBlock)viewer.FindName(name)).Text;
                string Counts() => string.Join("/",Text("TxtBlockedCount"),Text("TxtActionCount"),Text("TxtWorkingCount"),
                    Text("TxtProjectCount"),Text("TxtLastSync"));
                MonitorSnapshot? delivered = null;
                viewer.SnapshotUpdated += s => delivered = s;
                void Receive(HubPage page)
                {
                    delivered = null;
                    viewer.DeliverRemoteResultForTest(new RemoteView(page, TimeProvider.System.GetTimestamp()));
                }
                bool Pending() => !viewer.IsVisible && delivered == null && !viewer.HasLatestRawSnapshotForTest
                    && Counts()=="?/?/?/— 项目/等待同步" && error.Visibility==Visibility.Collapsed
                    && details.Children.Count==1 && details.Children[0] is TextBlock { Text:"等待数据…" };
                Receive(noSamples);
                check(Pending(), $"EG-06/08 cold unknown {Counts()}");
                Receive(knownZero);
                check(Counts().StartsWith("0/0/0/0 项目/同步 ") && delivered is {Sources.Count:1,Projects.Count:0}
                    && error.Visibility==Visibility.Collapsed, $"EG-06/08 valid empty {Counts()}");
                Receive(onlinePage);
                check(Counts().StartsWith("1/1/1/1 项目/同步 ") && error.Visibility==Visibility.Collapsed
                    && details.Children.Count==1 && details.Children[0] is Border,
                    $"EG-06/08 real Detail at 29 s {Counts()}");
                Receive(noSamples);
                check(Pending(), $"EG-06/08 prior data cleared {Counts()}");
                Receive(offlinePage);
                var historical = delivered ?? throw new InvalidDataException("Missing historical snapshot");
                check(Counts().StartsWith("0/0/0/0 项目/同步 ") && historical.Summary == new SummaryCounts(),
                    $"EG-06/08 31 s HUD and tray input {Counts()}");
                foreach (var side in new[] {DockEdge.Left,DockEdge.Right,DockEdge.Top})
                {
                    viewerSettings.DockEdge = side;
                    var peek = viewer.SimulateOffscreenLayoutForTest(historical,viewerSettings,HudViewMode.Peek,0,0,1920,1032);
                    var detail = viewer.SimulateOffscreenLayoutForTest(historical,viewerSettings,HudViewMode.Detail,0,0,1920,1032);
                    var labels = Find<TextBlock>(details).Where(t=>t.Text.StartsWith("上次：")).ToArray();
                    var layoutRoot = (Border)viewer.FindName("RootBorder");
                    bool Fits(TextBlock text)
                    {
                        var pos = text.TransformToAncestor(layoutRoot).Transform(new Point(0,0));
                        return text.Visibility==Visibility.Visible && text.ActualWidth > 0 && text.ActualHeight > 0
                            && pos.X >= -0.5 && pos.X + text.ActualWidth <= detail.WindowWidthDip + 0.5
                            && text.ActualHeight + 1 >= text.DesiredSize.Height - text.Margin.Top - text.Margin.Bottom
                            && text.TextWrapping == TextWrapping.Wrap && text.Foreground is SolidColorBrush brush
                            && brush.Color == Color.FromRgb(0xA6,0xB4,0xC8);
                    }
                    check(labels.Length == 2 && labels.Any(x=>x.Text=="上次：卡在审批") && labels.Any(x=>x.Text=="上次：待我处理")
                        && labels.All(Fits) && Find<TextBlock>(details).Any(t=>t.Text=="上次运行 02m 00s")
                        && !Find<TextBlock>(details).Any(t=>t.Tag as string=="ThreadTimerText")
                        && peek.WindowBottomDip <= 1032.5 && peek.OpenDetailButtonBottomDip <= 1032.5
                        && peek.OpenDetailButtonHeightDip >= 38 && detail.WindowBottomDip <= 1032.5
                        && detail.ExpandedScrollBottomDip <= 1032.5 && detail.MinTitleActualWidthDip>100 && !detail.AnyThreadTimerClipped,
                        $"EG-06/08 {side} 340/380 DIP 140% history={labels.Length}, fits={labels.All(Fits)}, frozen=02m 00s, peek={peek.WindowBottomDip:F1}, button={peek.OpenDetailButtonBottomDip:F1}, detail={detail.WindowBottomDip:F1}, scroll={detail.ExpandedScrollBottomDip:F1}, title={detail.MinTitleActualWidthDip:F1}");
                }
                foreach (var filterName in new[] {"BtnFilterAttention","BtnFilterWorking"})
                {
                    ((Button)viewer.FindName(filterName)).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    check(details.Children.Count==1 && details.Children[0] is TextBlock {Text:"当前筛选条件下没有匹配项目"},
                        $"EG-06/08 {filterName} excludes historical rows");
                }
                viewer.PrepareForExit();
                Phase4Tests.CrossDevice(check,root,settings);
                R9Tests.Preview(check,root,settings);
                foreach (bool enabled in new[]{true,false})
                {
                    settings.LocalReadEnabled = enabled;
                    var remote = new MainWindow(store,settings);
                    remote.ConfigureOffscreenEnvironmentForTest(0,0,1920,1032);
                    var frame = new DispatcherFrame();
                    var timer = new DispatcherTimer {Interval = TimeSpan.FromSeconds(5)};
                    timer.Tick += (_,_)=>frame.Continue=false;
                    timer.Start();
                    remote.SnapshotUpdated += s => { if (s.Summary.ActiveProjectCount==2) frame.Continue=false; };
                    remote.RaiseEvent(new RoutedEventArgs(FrameworkElement.LoadedEvent));
                    check(((TextBlock)remote.FindName("TxtBlockedCount")).Text == "?"
                        && ((TextBlock)remote.FindName("TxtProjectCount")).Text == "— 项目"
                        && ((TextBlock)remote.FindName("TxtLastSync")).Text == "等待同步",
                        $"EG-06/08 waiting before first HTTP callback, localEnabled={enabled}");
                    Dispatcher.PushFrame(frame);
                    timer.Stop();
                    check(!remote.IsVisible && ((TextBlock)remote.FindName("TxtProjectCount")).Text=="2 项目" &&
                        ((Border)remote.FindName("ErrorBanner")).Visibility==Visibility.Collapsed,
                        $"EG-08 Loaded -> HTTP -> HUD, missing DB localEnabled={enabled}, 2 projects, no banner");
                    remote.PrepareForExit();
                }
                check(Application.Current.GetType()==typeof(Application) &&
                    Application.Current.Windows.Cast<Window>().All(window => !window.IsVisible),
                    "R1-1 after HTTP dispatcher frames: blank host, no visible windows");

                original.Stop();
                originalComplete.SetResult();
                try { AdaptiveLayoutTests.ShortWorkAreas(check,root); }
                finally { original.Start(); }
            }
            catch (Exception ex) { failure = ex; }
            finally
            {
                originalComplete.TrySetResult();
                Dispatcher.CurrentDispatcher.InvokeShutdown();
                original.Stop();
            }
        });
        sta.IsBackground = true;
        sta.SetApartmentState(ApartmentState.STA);
        original.Start();
        sta.Start();
        if (!originalComplete.Task.Wait(originalBudget)) throw new TimeoutException("Original HUD suite");
        if (!sta.Join(shortAreaAndShutdownBudget)) throw new TimeoutException("Short work-area HUD suite or STA shutdown");
        Console.WriteLine($"Original HUD suite including shutdown: {original.Elapsed.TotalSeconds:F2}s");
        if (original.Elapsed > originalBudget) throw new TimeoutException("Original HUD suite with shutdown");
        if (failure != null) throw new Exception("WPF failed",failure);
    }
}
