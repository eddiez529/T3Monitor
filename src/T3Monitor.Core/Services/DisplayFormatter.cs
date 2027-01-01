using static T3Monitor.Services.LocalText;
using System.Globalization;
using System.Text.RegularExpressions;
using T3Monitor.Models;

namespace T3Monitor.Services;

/// <summary>
/// Pure display formatting & deterministic closed role resolution.
/// ZERO free-text natural-language intent classification!
/// </summary>
public static partial class DisplayFormatter
{
    public const double MinFontScale = 0.50;
    public const double MaxFontScale = 1.80;

    public static double EffectiveScale(double scale) =>
        1.40 * (double.IsFinite(scale) && scale > 0 ? Math.Clamp(scale, MinFontScale, MaxFontScale) : 1.0);

    public sealed record RoleOptionDescriptor(
        ThreadRole Role,
        string Badge,
        string ContextMenuLabel,
        string DropdownLabel);

    /// <summary>
    /// Single source of truth for manually selectable thread roles across badges, context menus,
    /// settings dropdowns, and toast messages.
    /// </summary>
    public static IReadOnlyList<RoleOptionDescriptor> ManualRoleOptions =>
    [
        new(ThreadRole.Architect, "A", L("Architect"), L("Architect")),
        new(ThreadRole.Orchestrator, "O", L("Coordinator"), L("Coordinator")),
        new(ThreadRole.Direct, "D", L("Direct"), L("Direct")),
        new(ThreadRole.Reviewer, "R", L("ReviewMenu"), L("ReviewOption")),
        new(ThreadRole.Normal, L("Normal"), L("NormalMenu"), L("NormalOption"))
    ];

    public static string DefaultRoleRestoredToastPrefix => L("Restore");

    public static (ThreadRole Role, bool IsConfirmed) ResolveRole(string threadId, string title,
        string? relationshipToParent, bool isScheduledTask, IReadOnlyDictionary<string,ThreadRole> roles) =>
        RolePolicy.ResolveRole(threadId,title,relationshipToParent,isScheduledTask,roles,true);

    public static string RoleBadgeText(ThreadRole role)
    {
        foreach (var opt in ManualRoleOptions)
        {
            if (opt.Role == role) return opt.Badge;
        }

        return role switch
        {
            ThreadRole.Scheduled => L("Scheduled"),
            ThreadRole.Subagent => L("Agent"),
            _ => L("Normal")
        };
    }

    /// <summary>
    /// Formats a compact Peek badge label for a top-level independent thread, stripping redundant project-name
    /// prefixes and avoiding role-prefix duplication (e.g. "演示项目｜晨检 1226" -> "定时·晨检 1226",
    /// "演示项目 O 1226" -> "O 1226"). Never exposes subagent titles.
    /// </summary>
    public static string FormatPeekThreadLabel(ThreadItem thread, string? projectTitle, int maxTitleChars = 12)
    {
        var roleTag = RoleBadgeText(thread.Role);
        if (thread.Role == ThreadRole.Subagent || !string.IsNullOrEmpty(thread.ParentThreadId))
            return roleTag;

        var shortTitle = (thread.Title ?? "").Trim();
        if (shortTitle.Length == 0)
            return roleTag;

        var proj = (projectTitle ?? "").Trim();
        if (proj.Length > 0
            && shortTitle.Length > proj.Length
            && shortTitle.StartsWith(proj, StringComparison.OrdinalIgnoreCase))
        {
            var rest = shortTitle[proj.Length..];
            if (rest.Length > 0 && (char.IsWhiteSpace(rest[0]) || rest[0] is '｜' or '|' or '·' or '-' or '—' or ':' or '：' or '/'))
            {
                var trimmedRest = rest.TrimStart(' ', '\t', '\u3000', '｜', '|', '·', '-', '—', ':', '：', '/');
                if (trimmedRest.Length > 0)
                    shortTitle = trimmedRest;
            }
        }

        shortTitle = TruncateFromStartGraphemeSafe(shortTitle, Math.Max(4, maxTitleChars), "…");

        // Avoid duplicating confirmed Charter role prefix like "O·O 1226" or "A·A 1226"
        if (thread.Role is ThreadRole.Architect or ThreadRole.Orchestrator or ThreadRole.Direct or ThreadRole.Reviewer
            && (shortTitle.Equals(roleTag, StringComparison.Ordinal)
                || (shortTitle.StartsWith(roleTag, StringComparison.Ordinal)
                    && shortTitle.Length > roleTag.Length
                    && (char.IsWhiteSpace(shortTitle[roleTag.Length]) || shortTitle[roleTag.Length] is '-' or '·' or '｜' or '|'))))
        {
            return shortTitle;
        }

        return $"{roleTag}·{shortTitle}";
    }

    private static string TruncateFromStartGraphemeSafe(string text, int maxChars, string ellipsis = "…")
    {
        if (maxChars <= 0 || string.IsNullOrEmpty(text)) return "";
        if (text.Length <= maxChars) return text;

        var budget = Math.Max(1, maxChars - ellipsis.Length);
        var enumerator = StringInfo.GetTextElementEnumerator(text);
        var sb = new System.Text.StringBuilder(maxChars);
        while (enumerator.MoveNext())
        {
            var el = enumerator.GetTextElement();
            if (sb.Length + el.Length > budget) break;
            sb.Append(el);
        }
        return sb.Length == 0 ? ellipsis : sb + ellipsis;
    }

    public static string FormatRoleChangeToast(string threadTitle, ThreadRole? role) =>
        role is null
            ? $"{DefaultRoleRestoredToastPrefix}{threadTitle}"
            : L("RoleChanged", threadTitle, RoleBadgeText(role.Value));

    public static bool IsAgyOrchestratorModel(string? modelRaw) =>
        !string.IsNullOrWhiteSpace(modelRaw) && modelRaw.Contains("orchestrator", StringComparison.OrdinalIgnoreCase);

    public static string FormatRequestKindLabel(string kind) => kind.ToLowerInvariant() switch
    {
        "user_input" => L("Input"),
        "command" => L("Command"),
        "file-change" => L("FileChange"),
        "file-read" => L("FileRead"),
        "mcp-elicitation" => L("Mcp"),
        _ => L("Approval")
    };

    /// <summary>
    /// Display-only single-line tail excerpt (never drives state or sorting).
    /// Joins all cleaned non-empty lines with a single space and truncates from the END backwards
    /// using grapheme-cluster boundaries so trailing requests/conclusions &amp; emojis are never corrupted.
    /// </summary>
    public static string ExtractTailExcerpt(string? rawText, int maxChars = 130)
    {
        if (maxChars <= 0) return "";
        var lines = CleanMarkdownLines(rawText);
        if (lines.Count == 0) return "";

        var full = string.Join(" ", lines);
        return TruncateFromEndGraphemeSafe(full, maxChars, "…");
    }

    /// <summary>
    /// Longer multi-line tail excerpt for hover Tooltip (strictly from the END backwards, up to maxChars).
    /// Joins all cleaned non-empty lines with '\n' and shares the exact same grapheme-safe tail truncation.
    /// </summary>
    public static string ExtractTailTooltip(string? rawText, int maxChars = 600)
    {
        if (maxChars <= 0) return "";
        var lines = CleanMarkdownLines(rawText);
        if (lines.Count == 0) return "";

        var full = string.Join("\n", lines);
        return TruncateFromEndGraphemeSafe(full, maxChars, "…");
    }

    /// <summary>
    /// Grapheme-cluster-safe tail truncation from the end backwards.
    /// Strictly guarantees result.Length &lt;= maxChars (for maxChars &gt; 0), empty string for maxChars &lt;= 0,
    /// and zero orphan UTF-16 surrogates.
    /// </summary>
    public static string TruncateFromEndGraphemeSafe(string text, int maxChars, string ellipsis = "…")
    {
        if (maxChars <= 0 || string.IsNullOrEmpty(text)) return "";
        if (text.Length <= maxChars) return text;

        var elements = new List<string>();
        var enumerator = StringInfo.GetTextElementEnumerator(text);
        while (enumerator.MoveNext())
        {
            elements.Add(enumerator.GetTextElement());
        }

        if (maxChars <= ellipsis.Length)
        {
            int len = 0;
            int startIdx = elements.Count;
            for (int i = elements.Count - 1; i >= 0; i--)
            {
                if (len + elements[i].Length > maxChars) break;
                len += elements[i].Length;
                startIdx = i;
            }
            return startIdx == elements.Count
                ? ""
                : string.Concat(elements.GetRange(startIdx, elements.Count - startIdx));
        }

        int budget = maxChars - ellipsis.Length;
        int tailLen = 0;
        int tailStart = elements.Count;
        for (int i = elements.Count - 1; i >= 0; i--)
        {
            if (tailLen + elements[i].Length > budget) break;
            tailLen += elements[i].Length;
            tailStart = i;
        }

        if (tailStart == elements.Count)
        {
            return ellipsis.Length <= maxChars ? ellipsis : "";
        }

        return ellipsis + string.Concat(elements.GetRange(tailStart, elements.Count - tailStart));
    }

    private static List<string> CleanMarkdownLines(string? rawText)
    {
        if (string.IsNullOrWhiteSpace(rawText)) return new List<string>();

        var result = new List<string>();
        foreach (var rawLine in rawText.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            var trimmedRaw = rawLine.Trim();
            if (trimmedRaw.Length == 0 || IsSeparatorLine(trimmedRaw))
                continue;

            var cleaned = MarkdownLinkRegex().Replace(trimmedRaw, "$1")
                .Replace("**", "", StringComparison.Ordinal)
                .Replace("__", "", StringComparison.Ordinal)
                .Replace("`", "", StringComparison.Ordinal);
            cleaned = HeadingPrefixRegex().Replace(cleaned, "");
            cleaned = HorizontalSpaceRegex().Replace(cleaned, " ").Trim();

            if (cleaned.Length > 0 && !IsSeparatorLine(cleaned))
                result.Add(cleaned);
        }

        return result;
    }

    private static bool IsSeparatorLine(string line) =>
        line.Length >= 3
        && (line[0] is '-' or '*' or '=')
        && line.All(c => c == line[0]);

    public readonly record struct HudHorizontalGeometry(
        double WidthDip,
        double LeftDip,
        double PeekEffectiveWidthDip,
        double DetailBaseWidthDip);

    public readonly record struct HudVerticalGeometry(
        double TopOffsetDip,
        double WindowMaxHeightDip,
        double WindowMinHeightDip,
        double PeekScrollMaxHeightDip,
        double DetailScrollMaxHeightDip);

    /// <summary>
    /// Computes the horizontal column count for the collapsed top-docked project grid.
    /// Side docks (Left/Right), narrow widths (&lt;560 DIP), or &lt;=1 project always stay single-column.
    /// </summary>
    public static int ComputeCollapsedColumns(
        DockEdge edge,
        double effectiveWidthDip,
        double fontScale,
        int projectCount)
    {
        if (edge != DockEdge.Top || projectCount <= 1 || !double.IsFinite(effectiveWidthDip) || effectiveWidthDip < 560.0)
            return 1;

        var safeScale = EffectiveScale(fontScale);

        var minCardDip = 250.0 * safeScale;
        var maxCols = Math.Max(1, (int)Math.Floor((effectiveWidthDip - 16.0 + 6.0) / minCardDip));
        return Math.Min(projectCount, maxCols);
    }

    /// <summary>
    /// Decides whether Detail thread rows should use a 2-row stacked header (Row 1: Role + wrapping Title;
    /// Row 2: WrapPanel of Model + Execution Timer + Attention Badge) so narrow Detail widths never squeeze
    /// titles to 0 DIP or clip dual timers.
    /// </summary>
    public static bool ShouldUseStackedThreadHeader(double detailWidthDip, double fontScale)
    {
        var safeScale = EffectiveScale(fontScale);
        if (!double.IsFinite(detailWidthDip)) return true;
        return detailWidthDip < 580.0 * safeScale;
    }

    /// <summary>
    /// Computes a temporary minimum Detail width when transitioning Peek -> Detail on Left/Right side docks
    /// with ExpandedWidth &lt; CollapsedWidth, keeping the clicked pointer inside the narrowed Detail window
    /// while remaining flush against the docked screen edge.
    /// </summary>
    public static double? ComputeSideDetailCursorWidthDip(
        DockEdge dockEdge,
        double waLeftDip,
        double waWidthDip,
        double detailBaseWidthDip,
        double peekEffectiveWidthDip,
        double? cursorXDip)
    {
        if (dockEdge is not (DockEdge.Left or DockEdge.Right)
            || detailBaseWidthDip >= peekEffectiveWidthDip
            || cursorXDip is not { } cx
            || !double.IsFinite(cx))
        {
            return null;
        }

        const double padDip = 24.0;
        var waRightDip = waLeftDip + waWidthDip;
        if (dockEdge == DockEdge.Right)
        {
            if (cx < waRightDip - detailBaseWidthDip)
            {
                return Math.Clamp((waRightDip - cx) + padDip, detailBaseWidthDip, peekEffectiveWidthDip);
            }
        }
        else if (dockEdge == DockEdge.Left)
        {
            if (cx >= waLeftDip + detailBaseWidthDip)
            {
                return Math.Clamp((cx - waLeftDip) + padDip, detailBaseWidthDip, peekEffectiveWidthDip);
            }
        }

        return null;
    }

    /// <summary>
    /// Pure horizontal geometry computation across Slim / Peek / Detail tiers.
    /// </summary>
    public static HudHorizontalGeometry ComputeHudHorizontalGeometry(
        HudViewMode mode,
        DockEdge dockEdge,
        double waLeftDip,
        double waWidthDip,
        double edgeOffsetDip,
        double collapsedWidthDip,
        double expandedWidthDip,
        double fontScale,
        double? detailTempMinWidthDip = null,
        double? cursorXDip = null,
        bool isDragging = false)
    {
        var safeScale = EffectiveScale(fontScale);
        var safeWaWidth = Math.Max(320.0, double.IsFinite(waWidthDip) ? waWidthDip : 1920.0);
        var maxScreenWidthDip = Math.Max(320.0, safeWaWidth - 16.0);
        var peekEffectiveWidthDip = Math.Min(collapsedWidthDip, maxScreenWidthDip);
        var slimWidthDip = peekEffectiveWidthDip;
        var detailBaseWidthDip = Math.Min(expandedWidthDip, maxScreenWidthDip);

        var detailWidthDip = detailBaseWidthDip;
        if (mode == HudViewMode.Detail
            && detailTempMinWidthDip is { } tempMin
            && double.IsFinite(tempMin)
            && tempMin > detailWidthDip)
        {
            detailWidthDip = Math.Min(tempMin, Math.Max(detailBaseWidthDip, peekEffectiveWidthDip));
        }

        var widthDip = mode switch
        {
            HudViewMode.Slim => slimWidthDip,
            HudViewMode.Peek => peekEffectiveWidthDip,
            HudViewMode.Detail => detailWidthDip,
            _ => slimWidthDip
        };
        widthDip = Math.Min(widthDip, maxScreenWidthDip);

        var waRightDip = waLeftDip + safeWaWidth;
        double leftDip;
        switch (dockEdge)
        {
            case DockEdge.Top:
            {
                var offsetDip = edgeOffsetDip < 0
                    ? (safeWaWidth - widthDip) / 2.0
                    : edgeOffsetDip;
                leftDip = Math.Clamp(waLeftDip + offsetDip, waLeftDip, Math.Max(waLeftDip, waRightDip - widthDip));

                if (mode == HudViewMode.Detail
                    && !isDragging
                    && expandedWidthDip < collapsedWidthDip
                    && cursorXDip is { } cx
                    && cx >= waLeftDip && cx < waRightDip)
                {
                    const double padDip = 14.0;
                    if (cx >= leftDip + widthDip)
                    {
                        leftDip = cx - widthDip + padDip;
                    }
                    else if (cx < leftDip)
                    {
                        leftDip = cx - padDip;
                    }
                    leftDip = Math.Clamp(leftDip, waLeftDip, Math.Max(waLeftDip, waRightDip - widthDip));
                }
                break;
            }
            case DockEdge.Left:
                leftDip = waLeftDip;
                break;
            case DockEdge.Right:
                leftDip = Math.Max(waLeftDip, waRightDip - widthDip);
                break;
            default:
                leftDip = waLeftDip;
                break;
        }

        return new HudHorizontalGeometry(widthDip, leftDip, peekEffectiveWidthDip, detailBaseWidthDip);
    }

    /// <summary>
    /// Pure vertical geometry computation strictly from REAL measured chrome &amp; content desired heights
    /// (zero hardcoded chrome overhead guesses!). Guarantees windowTop + windowHeight &lt;= waHeightDip
    /// and Slim interval subset of Peek interval on side docks.
    /// </summary>
    public static HudVerticalGeometry ComputeHudVerticalGeometry(
        HudViewMode mode,
        DockEdge dockEdge,
        double waHeightDip,
        double edgeOffsetDip,
        double expandedMaxHeightDip,
        double measuredDesiredHeightDip,
        double measuredChromeHeightDip,
        double detailFloorHeightDip = 0.0)
    {
        var safeWaHeight = Math.Max(80.0, double.IsFinite(waHeightDip) ? waHeightDip : 800.0);
        var safeChrome = Math.Clamp(double.IsFinite(measuredChromeHeightDip) ? measuredChromeHeightDip : 0.0, 0.0, safeWaHeight);
        var safeFloor = mode == HudViewMode.Detail && double.IsFinite(detailFloorHeightDip) && detailFloorHeightDip > 0
            ? Math.Min(detailFloorHeightDip, safeWaHeight)
            : 0.0;

        var clampedDesired = Math.Clamp(
            Math.Max(double.IsFinite(measuredDesiredHeightDip) ? measuredDesiredHeightDip : safeChrome, safeFloor),
            Math.Min(40.0, safeWaHeight),
            safeWaHeight);

        double topOffsetDip;
        if (dockEdge == DockEdge.Top)
        {
            topOffsetDip = 0.0;
        }
        else
        {
            var maxOffsetDip = Math.Max(0.0, safeWaHeight - clampedDesired);
            topOffsetDip = edgeOffsetDip < 0
                ? Math.Round(maxOffsetDip / 2.0)
                : Math.Clamp(edgeOffsetDip, 0.0, maxOffsetDip);
        }

        var availHeightDip = Math.Max(80.0, safeWaHeight - topOffsetDip);
        var effectiveMinHeight = Math.Min(safeFloor, availHeightDip);
        var scrollAvail = Math.Max(0.0, availHeightDip - safeChrome - 4.0);
        var peekScrollMax = scrollAvail;
        var detailScrollMax = Math.Min(Math.Max(0.0, expandedMaxHeightDip), scrollAvail);

        return new HudVerticalGeometry(
            topOffsetDip,
            availHeightDip,
            effectiveMinHeight,
            peekScrollMax,
            detailScrollMax);
    }

    public static string FormatElapsed(DateTimeOffset? startedAt, DateTimeOffset now)
    {
        if (startedAt is null) return "";
        var span = now - startedAt.Value;
        if (span.TotalSeconds < 0) span = TimeSpan.Zero;

        if (span.TotalHours >= 1)
            return $"{(int)span.TotalHours}h {span.Minutes:D2}m";
        if (span.TotalMinutes >= 1)
            return $"{(int)span.TotalMinutes:D2}m {span.Seconds:D2}s";
        return $"{(int)span.TotalSeconds}s";
    }

    public static string FormatRelativeAgo(DateTimeOffset? at, DateTimeOffset now)
    {
        if (at is null) return "";
        var span = now - at.Value;
        if (span.TotalSeconds < 45) return L("Now");
        if (span.TotalMinutes < 60) return L("Minutes", (int)span.TotalMinutes);
        if (span.TotalHours < 24) return L("Hours", (int)span.TotalHours);
        if (span.TotalDays < 7) return L("Days", (int)span.TotalDays);
        return at.Value.ToLocalTime().ToString("MM-dd");
    }

    [GeneratedRegex(@"\[([^\]]+)\]\([^\)]+\)")]
    private static partial Regex MarkdownLinkRegex();

    [GeneratedRegex(@"^#{1,6}\s+", RegexOptions.Multiline)]
    private static partial Regex HeadingPrefixRegex();

    [GeneratedRegex(@"[ \t\u00A0]+")]
    private static partial Regex HorizontalSpaceRegex();
}

// UI-independent labels. Wire DTOs carry only the corresponding facts.
public static class LocalText
{
    public static bool Chinese { get; set; } = true;
    private static readonly Dictionary<string,(string Zh,string En)> Catalog = new()
    {
        ["MissingDb"] = ("未找到 T3 数据库", "T3 database not found"),
        ["ReadFailed"] = ("读取 T3 状态失败", "Unable to read T3 data"),
        ["Pinned"] = ("待我处理", "Pinned"),
        ["Local"] = ("本机", "Local"),
        ["Reviewing"] = ("R 复审中", "Reviewing"),
        ["Running"] = ("运行中", "Running"),
        ["WaitAgents"] = ("等子代理({0})", "Agents ({0})"),
        ["WaitTasks"] = ("等后台任务", "Background"),
        ["Agent"] = ("子代理", "Agent"),
        ["Offline"] = ("离线", "Offline"),
        ["Standby"] = ("已读待命", "Standby"),
        ["Choice"] = ("待选方案", "Choice"),
        ["Confirm"] = ("待确认", "Confirm"),
        ["Action"] = ("待你处理", "Action"),
        ["Approval"] = ("卡在审批", "Approval"),
        ["Input"] = ("等你回答", "Reply"),
        ["NeedsYou"] = ("需你操作", "Action needed"),
        ["Limit"] = ("额度受限", "Rate limit"),
        ["Failed"] = ("执行报错", "Failed"),
        ["ChildFailed"] = ("子代理报错", "Agent failed"),
        ["Unread"] = ("未读完成", "Unread"),
        ["Woke"] = ("提醒已唤醒", "Awakened"),
        ["BadToken"] = ("同步令牌必须为 64 位十六进制字符串", "Expected 64 hexadecimal digits"),
        ["Agy"] = ("Agy原生", "Agy native"),
        ["UnknownNative"] = ("原生", "Native"),
        ["Claude"] = ("Claude原生", "Claude native"),
        ["Codex"] = ("Codex原生", "Codex native"),
        ["Delegated"] = ("T3委派", "T3 delegated"),
        ["Architect"] = ("A · 架构师", "A · Architect"),
        ["Coordinator"] = ("O · 交付统筹", "O · Coordinator"),
        ["Direct"] = ("D · Direct 交付", "D · Direct"),
        ["ReviewMenu"] = ("R · 独立审查（仅独占推进时显示）", "R · Reviewer (shown only when working alone)"),
        ["ReviewOption"] = ("R · 审查(空闲隐藏)", "R · Reviewer (auto-hide)"),
        ["Normal"] = ("普通", "Normal"),
        ["NormalMenu"] = ("普通线程（强制常显）", "Normal (always visible)"),
        ["NormalOption"] = ("普通 (强制常显)", "Normal (always visible)"),
        ["Restore"] = ("已恢复按标题规范识别：", "Restored title rules for "),
        ["Scheduled"] = ("定时", "Scheduled"),
        ["RoleChanged"] = ("已将「{0}」角色设为：{1}", "Set {0} to {1}"),
        ["Command"] = ("命令审批", "Command approval"),
        ["FileChange"] = ("文件修改审批", "File change approval"),
        ["FileRead"] = ("文件读取审批", "File read approval"),
        ["Mcp"] = ("MCP 授权", "MCP permission"),
        ["Now"] = ("刚刚", "Now"),
        ["Minutes"] = ("{0}m前", "{0}m ago"),
        ["Hours"] = ("{0}h前", "{0}h ago"),
        ["Days"] = ("{0}天前", "{0}d ago"),
        ["Preparing"] = ("准备中", "Preparing"),
        ["ReviewWait"] = ("R 等子代理({0})", "R agents ({0})"),
        ["Child"] = ("子代理[{0}] {1}", "Agent [{0}] {1}"),
        ["Interrupted"] = ("已中断", "Interrupted"),
        ["ChildLimit"] = ("子代理受限", "Agent limited"),
        ["ChildQuota"] = ("子代理[{0}] 额度受限", "Agent [{0}] rate limited"),
        ["Empty"] = ("无活跃线程", "No active threads"),
        ["Native"] = ("原生子代理", "Native agent"),
        ["DelegatedAgent"] = ("委派子代理", "Delegated agent"),
    };

    public static string L(string key, params object?[] args)
    {
        var pair = Catalog[key];
        return string.Format(CultureInfo.InvariantCulture, Chinese ? pair.Zh : pair.En, args);
    }
}
