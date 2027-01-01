using System.IO;
using System.Reflection;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using T3Monitor.Models;
using T3Monitor.Services;
using T3Monitor.Sync;
using T3Monitor.Views;

internal static partial class AdaptiveLayoutTests
{
    internal static void ShortWorkAreas(Action<bool,string> check, string root)
    {
        try
        {
            foreach (var language in new[] { "en-US", "zh-CN" })
            foreach (var remote in new[] { false, true })
            {
                foreach (var edge in new[] { DockEdge.Top, DockEdge.Left, DockEdge.Right })
                {
                    ShortArea(check,root,language,remote,edge,492,false,false,false);
                    ShortArea(check,root,language,remote,edge,569,true,false,false);
                    ShortArea(check,root,language,remote,edge,569,true,true,false);
                }
                ShortArea(check,root,language,remote,DockEdge.Left,492,true,true,true);
            }
        }
        finally { UiText.Apply("zh-CN"); }
    }

    private static void ShortArea(Action<bool,string> check,string root,string language,bool remote,
        DockEdge edge,int height,bool child,bool dual,bool pressure)
    {
        int width = height == 492 ? 960 : 1097;
        var id = $"Short {width}x{height} {language} {(remote ? "remote" : "local")} {edge} " +
            $"child={child} dual={dual} pressure={pressure}";
        var cfg = new MonitorSettings
        {
            UiLanguage = language, CustomT3UserDataDir = root, DockEdge = edge, EdgeOffset = 780,
            CollapsedWidth = 340, ExpandedWidth = 380, FontScale = 1.80, CollapsedMaxProjects = 3,
            ModelAliases = new() { ["gpt-6.3-astra"] = child ? LongAlias : "Astra" }
        };
        SettingsContract.Validate(cfg);
        UiText.Apply(language);
        var now = DateTimeOffset.UtcNow;
        var db = Sample(now);
        db.Projects["p"] = db.Projects["p"] with { Title = "Demo" };
        db.Threads[0] = db.Threads[0] with { Title = "Build", Branch = null };
        db.Threads[1] = db.Threads[1] with { Title = "Worker" };
        if (!child)
        {
            db.Threads.RemoveAt(1);
            db.LatestRuns.Remove("child");
            db.PendingRequests.Clear();
            db.LiveItems.Clear();
        }
        var local = T3StateReader.BuildMonitorSnapshot(db,cfg,"layout","",now);
        var empty = local with { EnvironmentId = "other", Projects = [], AllActiveTopLevelThreads = [], Summary = new() };
        var bytes = JsonSerializer.SerializeToUtf8Bytes(SnapshotProjection.Project(remote ? local : empty,"Node"),Protocol.Json);
        var wire = Protocol.Validate(Protocol.Decode<WireSnapshot>(bytes));
        var page = new HubPage(2,now,30,[new(now,1,wire)]);
        var snap = SnapshotAggregator.Merge(remote ? dual ? empty : null : local,
            remote || dual ? new RemoteView(page,TimeProvider.System.GetTimestamp()) : null,cfg,TimeProvider.System);
        var row = snap.Projects.Single().VisibleThreads.Single();
        var win = new MainWindow(new SettingsStore(Path.Combine(root,"short-area.json")),cfg);
        win.ConfigureOffscreenEnvironmentForTest(0,0,width,height);
        T Get<T>(string name) => (T)win.FindName(name);
        var border = Get<Border>("RootBorder");
        var viewer = Get<ScrollViewer>("ExpandedScroll");
        var header = Get<Border>("HeaderBar");
        var summary = Get<WrapPanel>("SummaryPanel");
        var toolbar = Get<StackPanel>("ExpandedToolbar");
        var banner = Get<Border>("ErrorBanner");
        var toast = Get<Border>("ToastBar");
        var collapse = Get<Button>("BtnCollapseDetail");
        var list = Get<StackPanel>("ExpandedProjectsList");
        Rect Bounds(FrameworkElement e) => e.TransformToAncestor(border).TransformBounds(new Rect(e.RenderSize));
        bool Sticky() => header.IsAncestorOf(summary) && toolbar.Parent == Get<Grid>("RootLayoutGrid");
        try
        {
            if (pressure)
            {
                Get<TextBlock>("TxtErrorBanner").Text = "Data unavailable. Showing the previous snapshot until the connection recovers.";
                banner.Visibility = Visibility.Visible;
                Get<TextBlock>("TxtToast").Text = "Retrying";
                toast.Visibility = Visibility.Visible;
                var many = EdgeSnapshot(cfg,remote,false);
                var full = win.SimulateOffscreenLayoutForTest(many,cfg,HudViewMode.Peek,0,0,width,height);
                var scroll = Get<ScrollViewer>("CollapsedScroll");
                check(scroll.ViewportHeight >= 100 && full.OpenDetailButtonHeightDip >= 38 &&
                    full.OpenDetailButtonBottomDip <= height + 0.5 && full.WindowBottomDip <= height + 0.5 &&
                    scroll.IsAncestorOf(summary) && Walk<Button>(header).Count() == 4,
                    $"{id} three projects peek={scroll.ViewportHeight} bottom={full.OpenDetailButtonBottomDip}");
            }
            var peek = win.SimulateOffscreenLayoutForTest(snap,cfg,HudViewMode.Peek,0,0,width,height);
            var peekView = Get<ScrollViewer>("CollapsedScroll").ViewportHeight;
            check(peekView > 0 && peek.IsOpenDetailButtonVisible && peek.OpenDetailButtonTopDip >= 0 &&
                peek.OpenDetailButtonHeightDip >= 38 && peek.OpenDetailButtonBottomDip <= height + 0.5 &&
                peek.WindowBottomDip <= height + 0.5, $"{id} peek={peekView} bottom={peek.OpenDetailButtonBottomDip}");

            var detail = win.SimulateOffscreenLayoutForTest(snap,cfg,HudViewMode.Detail,0,0,width,height,
                transitionFromCurrentPeek:true);
            double minimum = pressure ? 120 : 150;
            var initialBottom = detail.WindowTopDip + Bounds(collapse).Bottom;
            bool readable = viewer.Visibility == Visibility.Visible && viewer.MaxHeight > 0 &&
                viewer.ActualHeight >= minimum && viewer.ViewportHeight >= minimum &&
                detail.WindowBottomDip <= height + 0.5 && detail.ExpandedScrollBottomDip <= height + 0.5;
            check(readable && !detail.AnyThreadTimerClipped && row.IsActivelyExecuting &&
                row.ActiveSubagents.Count == (child ? 1 : 0) && row.AttentionItems.Count == (child ? 2 : 0) &&
                row.ModelShort == (child ? LongAlias + " H" : "Astra H") &&
                (Get<ComboBox>("EnvironmentFilter").Visibility == Visibility.Visible) == dual &&
                header.ActualHeight > 0 && Walk<Button>(header).Count() == 4,
                $"{id} viewport={viewer.ViewportHeight} max={viewer.MaxHeight} actual={viewer.ActualHeight} " +
                $"extent={viewer.ExtentHeight} initialCollapseBottom={initialBottom} sticky={Sticky()}");
            if (!readable) return; // The failed geometry check above also records the old zero-height counterexample.

            var presenter = Walk<ScrollContentPresenter>(viewer).First();
            void Layout()
            {
                border.Measure(new Size(detail.WindowWidthDip,win.MaxHeight));
                border.Arrange(new Rect(0,0,detail.WindowWidthDip,detail.WindowHeightDip));
                border.UpdateLayout();
            }
            bool Reveal(FrameworkElement target)
            {
                if (viewer.IsAncestorOf(target))
                {
                    var content = (FrameworkElement)viewer.Content;
                    double y = target.TransformToAncestor(content).Transform(new Point()).Y;
                    viewer.ScrollToVerticalOffset(Math.Max(0,y - 4));
                    Layout();
                    Layout();
                }
                var rect = Bounds(target);
                var port = viewer.IsAncestorOf(target) ? Bounds(presenter) : Bounds(border);
                return rect.Height > 0 && rect.Width > 0 && rect.Top >= port.Top - 0.5 &&
                    rect.Bottom <= port.Bottom + 0.5 && rect.Left >= port.Left - 0.5 &&
                    rect.Right <= port.Right + 0.5 && detail.WindowTopDip + rect.Bottom <= height + 0.5;
            }

            var title = Walk<TextBlock>(list).Single(t => t.Tag as string == "ThreadTitleText");
            var clocks = Walk<TextBlock>(list).Where(t => t.Tag as string == "ThreadTimerText").ToArray();
            var buttons = Walk<Button>(list).ToArray();
            bool titleOK = Reveal(title);
            bool clocksOK = clocks.Length == (child ? 2 : 1) && clocks.All(Reveal);
            bool buttonsOK = buttons.Length >= (remote ? 2 : 3) && buttons.All(Reveal);
            check(titleOK && clocksOK && buttonsOK && viewer.VerticalOffset > 0,
                $"{id} title={titleOK} timers={clocksOK} buttons={buttonsOK} offset={viewer.VerticalOffset}");

            AdvanceClocks(win);
            Layout();
            object[] args = [border,border,detail.WindowWidthDip,double.MaxValue,false];
            typeof(MainWindow).GetMethod("InspectDetailVisualTree",BindingFlags.Static | BindingFlags.NonPublic)!
                .Invoke(null,args);
            check(!(bool)args[4] && (double)args[3] > 100 && clocks.All(t => t.Text.EndsWith("100h 59m") && Reveal(t)),
                $"{id} Tick 100h 59m clipped={args[4]}");
            bool canCollapse = Reveal(collapse);
            var bottom = detail.WindowTopDip + Bounds(collapse).Bottom;
            if (canCollapse) collapse.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent,collapse));
            check(canCollapse && win.CurrentViewModeForTest == HudViewMode.Peek &&
                viewer.Visibility == Visibility.Collapsed && Get<Border>("PeekFooterBar").Visibility == Visibility.Visible,
                $"{id} collapse={canCollapse} bottom={bottom} mode={win.CurrentViewModeForTest}");

            banner.Visibility = toast.Visibility = Visibility.Collapsed;
            win.SimulateOffscreenLayoutForTest(snap,cfg,HudViewMode.Detail,0,0,1920,1032);
            bool tall = Sticky();
            void CompareFresh(int workWidth, int workHeight, double scale, bool requireFixed)
            {
                // Keep the same width and force a synchronous downscale before a
                // dispatcher pass could invalidate the old intermediate measurements.
                cfg.FontScale = 1.80;
                win.SimulateOffscreenLayoutForTest(snap,cfg,HudViewMode.Detail,0,0,workWidth,workHeight);
                cfg.FontScale = scale;
                win.SimulateOffscreenLayoutForTest(snap,cfg,HudViewMode.Detail,0,0,workWidth,workHeight);
                var fresh = new MainWindow(new SettingsStore(Path.Combine(root,"fresh.json")),cfg);
                fresh.ConfigureOffscreenEnvironmentForTest(0,0,workWidth,workHeight);
                try
                {
                    fresh.SimulateOffscreenLayoutForTest(snap,cfg,HudViewMode.Detail,0,0,workWidth,workHeight);
                    var freshHeader = (Border)fresh.FindName("HeaderBar");
                    var freshToolbar = (StackPanel)fresh.FindName("ExpandedToolbar");
                    var freshViewer = (ScrollViewer)fresh.FindName("ExpandedScroll");
                    bool fixedRows = freshHeader.IsAncestorOf((WrapPanel)fresh.FindName("SummaryPanel")) &&
                        freshToolbar.Parent == fresh.FindName("RootLayoutGrid");
                    check(tall && Sticky() == fixedRows && (!requireFixed || Sticky()) &&
                        Math.Abs(header.ActualHeight - freshHeader.ActualHeight) <= 0.5 &&
                        Math.Abs(toolbar.ActualHeight - freshToolbar.ActualHeight) <= 0.5 &&
                        Math.Abs(viewer.ViewportHeight - freshViewer.ViewportHeight) <= 0.5 &&
                        viewer.ViewportHeight > 0 && !win.IsVisible && !fresh.IsVisible,
                        $"{id} restore={workWidth}x{workHeight}@{scale:P0} tall={tall} " +
                        $"sticky={Sticky()}/{fixedRows} header={header.ActualHeight}/{freshHeader.ActualHeight} " +
                        $"toolbar={toolbar.ActualHeight}/{freshToolbar.ActualHeight} " +
                        $"viewport={viewer.ViewportHeight}/{freshViewer.ViewportHeight}");
                }
                finally { fresh.PrepareForExit(); }
            }

            // On a short screen the source selector can consume another toolbar
            // line. Match the fresh window there, and require fixed rows when they fit.
            CompareFresh(960,492,1.40,requireFixed: !dual);
            if (dual)
            {
                CompareFresh(1097,569,1.40,requireFixed: true);
                CompareFresh(960,492,1.00,requireFixed: true);
            }
        }
        finally { win.PrepareForExit(); }
    }
}
