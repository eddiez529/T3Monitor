using System.IO;
using System.Reflection;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using T3Monitor.Models;
using T3Monitor.Services;
using T3Monitor.Sync;
using T3Monitor.Views;

internal static partial class AdaptiveLayoutTests
{
    internal static void FontScales(Action<bool,string> check, string root)
    {
        try
        {
            foreach (var language in new[] { "en-US", "zh-CN" })
            {
                var cfg = new MonitorSettings
                {
                    UiLanguage = language, CustomT3UserDataDir = root, EdgeOffset = 780,
                    CollapsedMaxProjects = 3, ModelAliases = new() { ["gpt-6.3-astra"] = LongAlias }
                };
                SliderRoundTrip(check,root,cfg);
                var win = new MainWindow(new SettingsStore(Path.Combine(root,"edge.json")),cfg);
                win.ConfigureOffscreenEnvironmentForTest(0,0,1920,1032);
                try
                {
                    foreach (var scale in new[] { 0.50, 1.80 })
                    foreach (var width in new[] { 340, 380, 900 })
                    foreach (var remote in new[] { false, true })
                    {
                        cfg.FontScale = scale;
                        cfg.CollapsedWidth = width;
                        cfg.ExpandedWidth = Math.Max(380,width);
                        SettingsStore.Normalize(cfg);
                        var snap = EdgeSnapshot(cfg,remote,allAlerts:false);
                        foreach (var edge in new[] { DockEdge.Top, DockEdge.Left, DockEdge.Right })
                        {
                            cfg.DockEdge = edge;
                            CheckViewport(check,win,cfg,snap,remote,scale,width,false);
                            if (scale == 1.80 && width == 380)
                                CheckViewport(check,win,cfg,EdgeSnapshot(cfg,remote,allAlerts:true),remote,scale,width,true);
                        }
                    }
                }
                finally { win.PrepareForExit(); }
            }
        }
        finally { UiText.Apply("zh-CN"); }
    }

    private static void SliderRoundTrip(Action<bool,string> check,string root,MonitorSettings cfg)
    {
        var store = new SettingsStore(Path.Combine(root,"slider.json"));
        MonitorSettings? preview = null;
        var dialog = new SettingsWindow(cfg,[],value => preview = value,(_,_) => false);
        try
        {
            var slider = (Slider)dialog.FindName("SldFontScale");
            var label = (TextBlock)dialog.FindName("LblFontScale");
            check(slider.Minimum == 0.50 && slider.Maximum == 1.80 && slider.TickFrequency == 0.01 &&
                slider.SmallChange == 0.01 && slider.IsSnapToTickEnabled, $"Scale slider bounds {cfg.UiLanguage}");
            foreach (var (value,text) in new[] { (0.50,"50%"), (0.51,"51%"), (1.00,"100%"), (1.79,"179%"), (1.80,"180%") })
            {
                slider.Value = value;
                preview = null;
                typeof(SettingsWindow).GetMethod("BtnApply_Click",BindingFlags.Instance | BindingFlags.NonPublic)!
                    .Invoke(dialog,[dialog,new RoutedEventArgs()]);
                if (preview != null) store.Save(preview);
                check(label.Text == text && preview?.FontScale == value && store.TryLoad()?.FontScale == value,
                    $"Scale slider {cfg.UiLanguage} {text} preview and reload");
            }
        }
        finally { dialog.Close(); }
    }

    // The second, empty source keeps the real environment picker in the layout.
    private static MonitorSnapshot EdgeSnapshot(MonitorSettings cfg,bool remote,bool allAlerts)
    {
        var now = DateTimeOffset.UtcNow;
        var local = T3StateReader.BuildMonitorSnapshot(Sample(now),cfg,"layout","",now);
        var original = local.Projects.Single();
        var parent = original.VisibleThreads.Single();
        var kinds = allAlerts ? Enum.GetValues<AttentionKind>().Where(k => k != AttentionKind.UnreadDone).ToArray()
            : new[] { AttentionKind.NeedsYou, AttentionKind.Approval, AttentionKind.UserInput };
        var projects = kinds.Select((kind,i) =>
        {
            var smart = DispositionPolicy.Smart(kind);
            bool blocked = !smart && kind is not (AttentionKind.Woke or AttentionKind.ManualPinned);
            string id = $"p{i}";
            var first = new AttentionItem { Kind = kind, SourceThreadId = id, OccurredAt = now.AddMinutes(-10),
                Severity = blocked ? AttentionSeverity.Blocked : AttentionSeverity.NeedsAction };
            var second = first with { Kind = kind == AttentionKind.Woke ? AttentionKind.ManualPinned : AttentionKind.Woke,
                Severity = AttentionSeverity.NeedsAction, OccurredAt = now.AddMinutes(-18) };
            // Sync v2 permits smart trailing tags only on stopped threads.
            var thread = parent with { ThreadId = id, ProjectId = id, AttentionItems = [first,second],
                ExecutionState = smart ? ExecutionState.Stopped : ExecutionState.Working,
                ExecutionStartedAt = smart ? null : parent.ExecutionStartedAt,
                ActiveSubagents = smart ? [] : parent.ActiveSubagents, IsUnread = smart };
            return original with { ProjectId = id, PrimaryThread = thread, VisibleThreads = [thread],
                ActiveWorkingThreads = smart ? [] : [thread], HasBlockedAttention = blocked };
        }).ToArray();
        local = local with { Projects = projects, AllActiveTopLevelThreads = projects.Select(p => p.PrimaryThread!).ToArray() };
        var empty = local with { EnvironmentId = "other", Projects = [], AllActiveTopLevelThreads = [], Summary = new() };
        var bytes = JsonSerializer.SerializeToUtf8Bytes(SnapshotProjection.Project(remote ? local : empty,"Sample"),Protocol.Json);
        var wire = Protocol.Validate(Protocol.Decode<WireSnapshot>(bytes));
        var page = new HubPage(2,now,30,[new(now,1,wire)]);
        return SnapshotAggregator.Merge(remote ? empty : local,new(page,TimeProvider.System.GetTimestamp()),cfg,TimeProvider.System);
    }

    private static void CheckViewport(Action<bool,string> check,MainWindow win,MonitorSettings cfg,
        MonitorSnapshot snap,bool remote,double scale,int width,bool allAlerts)
    {
        var id = $"Scale {cfg.UiLanguage} {(remote ? "remote" : "local")} {cfg.DockEdge} {scale:P0} {width} alerts={allAlerts}";
        T Get<T>(string name) => (T)win.FindName(name);
        var root = Get<Border>("RootBorder");
        Rect Bounds(FrameworkElement e) => e.TransformToAncestor(root).TransformBounds(new Rect(e.RenderSize));
        bool Inside(FrameworkElement e) => e.ActualWidth > 0 && e.ActualHeight > 0 &&
            Bounds(e).Left >= -0.5 && Bounds(e).Right <= root.ActualWidth + 0.5;
        bool Header() => Walk<Button>(Get<Border>("HeaderBar")).Count(Inside) == 4 &&
            Walk<TextBlock>(Get<WrapPanel>("SummaryPanel")).All(Inside) &&
            Get<TextBlock>("TxtBrandTitle").FontSize == Math.Round(14 * 1.40 * scale,1);
        var slim = win.SimulateOffscreenLayoutForTest(snap,cfg,HudViewMode.Slim,0,0,1920,1032);
        bool slimOK = slim.WindowWidthDip == width && slim.WindowBottomDip <= 1032.5 && Header();
        var peek = win.SimulateOffscreenLayoutForTest(snap,cfg,HudViewMode.Peek,0,0,1920,1032);
        var cards = Get<UniformGrid>("CollapsedProjectsList");
        var peekText = Walk<TextBlock>(cards).ToArray();
        check(slimOK && Header() && peek.WindowWidthDip == width && cards.Children.Count == 3 &&
            (cfg.DockEdge != DockEdge.Top || scale != 0.50 || width != 900 || cards.Columns == 3) &&
            peek.WindowBottomDip <= 1032.5 && peek.OpenDetailButtonBottomDip <= 1032.5 &&
            peek.OpenDetailButtonHeightDip >= 38 && Inside(Get<Button>("BtnOpenDetail")) &&
            Inside(Get<TextBlock>("TxtOpenDetailLabel")) && peekText.Length >= 3 && peekText.All(Inside),
            $"{id} Slim={slimOK} Peek header={Header()} columns={cards.Columns} bottom={peek.WindowBottomDip:F1} " +
            $"button={peek.OpenDetailButtonHeightDip:F1} right={peekText.Max(t => Bounds(t).Right):F1}");
        var detail = win.SimulateOffscreenLayoutForTest(snap,cfg,HudViewMode.Detail,0,0,1920,1032,
            transitionFromCurrentPeek:true);
        var list = Get<StackPanel>("ExpandedProjectsList");
        var toolbar = Get<StackPanel>("ExpandedToolbar");
        var filter = Get<ComboBox>("EnvironmentFilter");
        var texts = Walk<TextBlock>(list).ToArray();
        var clocks = texts.Where(t => t.Tag as string == "ThreadTimerText").ToArray();
        var models = texts.Where(t => t.Text == LongAlias + " H").ToArray();
        int working = snap.Summary.WorkingCount;
        var subClocks = texts.Where(t => t.FontFamily.Source == "Consolas" && t.Text.StartsWith("25m ")).ToArray();
        // A clock may extend past its row while still fitting inside the outer window.
        double RowOverflow() => clocks.Max(t => Bounds(t).Right - Bounds((FrameworkElement)t.Parent).Right);
        bool Fits() => RowOverflow() <= 0.5 && clocks.All(Inside) && models.All(Inside) && subClocks.All(Inside) &&
            Walk<Button>(list).All(Inside) && Walk<Border>(list).All(Inside);
        bool filters = Inside(filter) && filter.Items.Count == 3 && Walk<Button>(toolbar).Count(Inside) >= 4 &&
            Inside(Get<TextBlock>("TxtLastSync"));
        var expected = cfg.UiLanguage == "en-US"
            ? new[] { "Action needed", "Approval", "Reply", "Choice", "Confirm", "Action", "Rate limit", "Failed", "Agent failed", "Awakened", "Pinned" }
            : new[] { "需你操作", "卡在审批", "等你回答", "待选方案", "待确认", "待你处理", "额度受限", "执行报错", "子代理报错", "提醒已唤醒", "待我处理" };
        bool labels = expected.Take(allAlerts ? expected.Length : 3).All(label =>
            clocks.Any(t => t.Text.Replace('\n',' ').Contains(label + " (+1)")));
        check(Header() && filters && detail.WindowWidthDip == Math.Max(380,width) && detail.WindowBottomDip <= 1032.5 &&
            detail.ExpandedScrollBottomDip <= 1032.5 && detail.MinTitleActualWidthDip > 100 && !detail.AnyThreadTimerClipped &&
            clocks.Length == snap.Projects.Count + working && models.Length == clocks.Length && subClocks.Length == working &&
            labels && Fits(), $"{id} Detail header={Header()} filters={filters} labels={labels} fits={Fits()} " +
            $"clocks={clocks.Length} title={detail.MinTitleActualWidthDip:F1} clipped={detail.AnyThreadTimerClipped} " +
            $"right={clocks.Max(t => Bounds(t).Right):F1} rowOverflow={RowOverflow():F1}");
        AdvanceClocks(win);
        root.Measure(new Size(detail.WindowWidthDip,1032));
        root.Arrange(new Rect(0,0,detail.WindowWidthDip,Math.Min(1032,root.DesiredSize.Height)));
        root.UpdateLayout();
        object[] args = [root,root,detail.WindowWidthDip,double.MaxValue,false];
        typeof(MainWindow).GetMethod("InspectDetailVisualTree",BindingFlags.Static | BindingFlags.NonPublic)!.Invoke(null,args);
        check(!(bool)args[4] && (double)args[3] > 100 && Fits() &&
            clocks.Count(t => t.Text.EndsWith("100h 59m")) == working + 3 && subClocks.All(t => t.Text == "100h 59m"),
            $"{id} Tick 100h 59m clipped={args[4]} right={clocks.Max(t => Bounds(t).Right):F1} rowOverflow={RowOverflow():F1}");
    }
}
