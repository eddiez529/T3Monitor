using System.IO;
using System.Reflection;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using T3Monitor.Models;
using T3Monitor.Services;
using T3Monitor.Sync;
using T3Monitor.Views;
using static T3Monitor.Services.T3StateReader;

internal static partial class AdaptiveLayoutTests
{
    private const string LongAlias = "GPT-6.3 Astra (Development Team)";
    private const string MediumAlias = "GPT-6.3 Astra High";
    private const string ProjectTitle = "Sample workspace with a long project name and multiple active tasks";

    internal static void Run(Action<bool,string> check, string root)
    {
        try
        {
            Exercise(check, root, "R2-1", "en-US", 900, 1.0, LongAlias);
            Exercise(check, root, "R2-2", "en-US", 660, 0.8, MediumAlias);
            foreach (var language in new[] { "en-US", "zh-CN" })
            {
                Exercise(check, root, "Narrow", language, 380, 1.4, LongAlias);
                Exercise(check, root, "Compact", language, 900, 1.0, "Astra");
            }
        }
        finally { UiText.Apply("zh-CN"); }
    }

    private static RawDbSnapshot Sample(DateTimeOffset now)
    {
        var start = now.AddMinutes(-25);
        var parent = new RawThreadRow("parent", "p",
            "Review a long task title with several active operations and outstanding requests",
            "codex", "gpt-6.3-astra", "high", null, "feature/long-branch-name-for-checking-the-action-buttons",
            null, null, null, null, null, null, null, false, start, now);
        var child = parent with { ThreadId = "child", ParentThreadId = "parent",
            RelationshipToParent = "subagent", Title = "Validate the pending changes in a separate task" };
        return new RawDbSnapshot(new() { ["p"] = new("p", ProjectTitle, "", null, now) }, [], [parent, child],
            new()
            {
                ["parent"] = new("parent", "r", 1, "running", start, start, start, null),
                ["child"] = new("child", "rc", 1, "running", start, start, start, null)
            }, new(), new(),
            new() { ["child"] = [new("req", "child", "command", "pending", now.AddMinutes(-18), "")] },
            new(), new() { ["parent"] = [new("link_request", "pending", "", now.AddMinutes(-10))] },
            new() { ["parent"] = new("msg", "assistant", now, "", "r") });
    }

    private static void Exercise(Action<bool,string> check, string root, string name, string language,
        int width, double scale, string alias)
    {
        var cfg = new MonitorSettings
        {
            CustomT3UserDataDir = root, UiLanguage = language, WorkCharterModeEnabled = false,
            CollapsedWidth = width, ExpandedWidth = width, FontScale = scale,
            ModelAliases = new() { ["gpt-6.3-astra"] = alias }
        };
        SettingsContract.Validate(cfg);
        UiText.Apply(language);
        string expected = alias == MediumAlias ? alias : alias + " H";
        var now = DateTimeOffset.UtcNow;
        var local = BuildMonitorSnapshot(Sample(now), cfg, "layout", "", now);
        var row = local.Projects.Single().VisibleThreads.Single();
        check(row.IsActivelyExecuting && row.ModelShort == expected &&
            row.ActiveSubagents is [{ ModelLabel: var label }] && label == expected &&
            row.AttentionItems is [{ Kind: AttentionKind.NeedsYou }, { Kind: AttentionKind.Approval }] &&
            row.AttentionItems[0].OccurredAt == now.AddMinutes(-10) &&
            row.AttentionItems[1].OccurredAt == now.AddMinutes(-18), $"Layout fixture {name} {language} {expected}");
        var bytes = JsonSerializer.SerializeToUtf8Bytes(SnapshotProjection.Project(local,"Sample"), Protocol.Json);
        var wire = Protocol.Validate(Protocol.Decode<WireSnapshot>(bytes));
        var page = new HubPage(2, now, 30, [new(now, 1, wire)]);
        var remote = SnapshotAggregator.Merge(null, new(page, TimeProvider.System.GetTimestamp()), cfg, TimeProvider.System);
        var win = new MainWindow(new SettingsStore(Path.Combine(root,"adaptive.json")),cfg);
        win.ConfigureOffscreenEnvironmentForTest(0,0,1920,1032);
        var border = (Border)win.FindName("RootBorder");
        var list = (StackPanel)win.FindName("ExpandedProjectsList");
        Rect Bounds(FrameworkElement item) => item.TransformToAncestor(border).TransformBounds(new Rect(item.RenderSize));
        try
        {
            foreach (var snapshot in new[] { local, remote })
            foreach (var edge in new[] { DockEdge.Top, DockEdge.Left, DockEdge.Right })
            {
                cfg.DockEdge = edge;
                var side = ReferenceEquals(snapshot, remote) ? "remote" : "local";
                var id = $"{name} {language} {width} DIP {scale:P0} {side} {edge}";
                var peek = win.SimulateOffscreenLayoutForTest(snapshot,cfg,HudViewMode.Peek,0,0,1920,1032);
                var detail = win.SimulateOffscreenLayoutForTest(snapshot,cfg,HudViewMode.Detail,0,0,1920,1032,
                    transitionFromCurrentPeek:true);
                var texts = Walk<TextBlock>(list).ToArray();
                var title = texts.Single(t => t.Tag as string == "ThreadTitleText");
                var timers = texts.Where(t => t.Tag as string == "ThreadTimerText").ToArray();
                var models = texts.Where(t => t.Text == expected).ToArray();
                var chips = models.Select(t => (Border)VisualTreeHelper.GetParent(t)).ToArray();
                var subClock = texts.Single(t => t.FontFamily.Source == "Consolas" && t.Text.StartsWith("25m "));
                var buttons = Walk<Button>(list).ToArray();
                var project = texts.Single(t => t.FontWeight == FontWeights.Bold &&
                    t.Inlines.OfType<System.Windows.Documents.Run>().Any(run => run.Text == ProjectTitle));
                var elements = new FrameworkElement[] { title, project, subClock }
                    .Concat(timers).Concat(models).Concat(chips).Concat(buttons).ToArray();
                bool Fits() => elements.All(item => item.ActualWidth > 0 && item.ActualHeight > 0 &&
                    Bounds(item).Left >= -0.5 && Bounds(item).Right <= detail.WindowWidthDip + 0.5);
                bool SameLine(FrameworkElement item) => Bounds(item).Top < Bounds(title).Bottom &&
                    Bounds(item).Bottom > Bounds(title).Top;
                var compact = chips.Length == 2 && SameLine(chips[0]) && timers.All(SameLine);
                var attention = language == "en-US" ? "Action needed (+1)" : "需你操作 (+1)";
                check(peek.Mode == HudViewMode.Peek && detail.Mode == HudViewMode.Detail &&
                    detail.WindowWidthDip == width && detail.MinTitleActualWidthDip > 100 &&
                    !detail.AnyThreadTimerClipped && timers.Length == 2 &&
                    timers.Any(t => t.Text.Contains(attention) && t.Text.Contains("10m ")) &&
                    timers.Any(t => t.Text.Contains("25m ")) && models.Length == 2 &&
                    buttons.Length >= (side == "local" ? 3 : 2) && Fits() &&
                    (name != "Compact" || compact && detail.MinTitleActualWidthDip >= 120),
                    $"{id} title={detail.MinTitleActualWidthDip:F1} clipped={detail.AnyThreadTimerClipped} " +
                    $"compact={compact} models={models.Length} buttons={buttons.Length} " +
                    $"right={elements.Max(e => Bounds(e).Right):F1} timerRight={timers.Max(t => Bounds(t).Right):F1}");

                // Keep the rendered controls alive across a real clock refresh. Only move the start times.
                AdvanceClocks(win);
                border.Measure(new Size(width,1032));
                border.Arrange(new Rect(0,0,width,Math.Min(1032,border.DesiredSize.Height)));
                border.UpdateLayout();
                object[] args = [border,border,(double)width,double.MaxValue,false];
                typeof(MainWindow).GetMethod("InspectDetailVisualTree", BindingFlags.Static | BindingFlags.NonPublic)!
                    .Invoke(null,args);
                check(!(bool)args[4] && (double)args[3] > 100 && Fits() && subClock.Text == "100h 59m" &&
                    timers.All(t => t.Text.EndsWith("100h 59m")),
                    $"Tick {id} 100h 59m clipped={args[4]} right={elements.Max(e => Bounds(e).Right):F1}");
            }
        }
        finally { win.PrepareForExit(); }
    }

    private static void AdvanceClocks(MainWindow win)
    {
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        var clocks = (List<(TextBlock Target,DateTimeOffset StartedAt,string Prefix)>)
            typeof(MainWindow).GetField("_liveTimerTargets",flags)!.GetValue(win)!;
        var start = DateTimeOffset.UtcNow.AddHours(-100).AddMinutes(-59);
        for (int i = 0; i < clocks.Count; i++) clocks[i] = (clocks[i].Target,start,clocks[i].Prefix);
        typeof(MainWindow).GetMethod("LiveClockTimer_Tick",flags)!.Invoke(win,[null,EventArgs.Empty]);
    }

    private static IEnumerable<T> Walk<T>(DependencyObject parent) where T : DependencyObject
    {
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            var child = VisualTreeHelper.GetChild(parent,i);
            if (child is T target) yield return target;
            foreach (var descendant in Walk<T>(child)) yield return descendant;
        }
    }
}
