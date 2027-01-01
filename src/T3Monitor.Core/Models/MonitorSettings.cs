using System.Text.Json.Serialization;

namespace T3Monitor.Models;

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum DockEdge
{
    Top,
    Left,
    Right
}

public sealed class ManualPinEntry
{
    public string? MessageId { get; set; }
    public DateTimeOffset PinnedAt { get; set; } = DateTimeOffset.UtcNow;
}

public sealed class MonitorSettings
{
    /// <summary>配置架构版本（v2 默认宽 900×900 DIP，v3 字号以旧 140% 为基准）</summary>
    public int ConfigVersion { get; set; } = 4;
    public bool WorkCharterModeEnabled { get; set; }
    public bool AllowInsecureHttp { get; set; }
    public string UiLanguage { get; set; } = "auto";
    public Dictionary<string,string[]> IntentTags { get; set; } = new() { ["PendingChoice"] = [], ["PendingConfirm"] = [], ["PendingAction"] = [] };
    public Dictionary<string,string> ModelAliases { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public bool SyncEnabled { get; set; } = false;
    public bool LocalReadEnabled { get; set; } = true;
    public bool PublishLocalSnapshot { get; set; } = false;
    public bool ShowOfflineEnvironments { get; set; } = true;
    public string HubUrl { get; set; } = "";
    public string EnvironmentDisplayName { get; set; } = "";

    /// <summary>0 = Primary (DISPLAY1, 左主屏), 1 = Secondary (DISPLAY2, 右副屏)</summary>
    public int ScreenIndex { get; set; } = 0;

    /// <summary>默认吸附左主屏上边缘</summary>
    public DockEdge DockEdge { get; set; } = DockEdge.Top;

    /// <summary>沿吸附边缘的偏移（DIP）。DockEdge=Top 时表示距离屏幕左缘的距离，-1 表示自动居中。</summary>
    public double EdgeOffset { get; set; } = 180;

    /// <summary>收起态窗口宽度（DIP）</summary>
    public double CollapsedWidth { get; set; } = 900;

    /// <summary>展开态窗口宽度（DIP）</summary>
    public double ExpandedWidth { get; set; } = 900;

    /// <summary>字号缩放倍率（默认 1.0，范围 0.50–1.80，步长 0.01，1.0 对应旧版 1.40 倍）</summary>
    public double FontScale { get; set; } = 1.0;

    /// <summary>收起态最多显示几个最高优先级活跃项目（0 表示仅显示顶部汇总栏）</summary>
    public int CollapsedMaxProjects { get; set; } = 3;

    /// <summary>展开态最大高度（DIP）</summary>
    public double ExpandedMaxHeight { get; set; } = 740;

    /// <summary>窗口始终置顶</summary>
    public bool Topmost { get; set; } = true;

    /// <summary>鼠标移入自动展开，移出自动收回</summary>
    public bool HoverAutoExpand { get; set; } = true;

    /// <summary>是否显示 Snoozed 暂缓线程</summary>
    public bool ShowSnoozed { get; set; } = false;

    /// <summary>是否显示当前无活跃未结项线程的项目</summary>
    public bool ShowEmptyProjects { get; set; } = false;

    /// <summary>默认 false：所有明确需处理事项（阻塞/未读/手动待办）按最新发生时间统一排最上；true 时红色阻塞固定置顶于黄色未读之上。</summary>
    public bool BlockedAlwaysAboveNeedsAction { get; set; } = false;

    /// <summary>T3 数据目录，默认 %USERPROFILE%\.t3\userdata</summary>
    public string? CustomT3UserDataDir { get; set; }

    /// <summary>用户明确确认的线程角色映射（按稳定 thread_id 保存，不靠标题正则猜隐藏）</summary>
    public Dictionary<string, ThreadRole> ThreadRoles { get; set; } = new(StringComparer.Ordinal);

    /// <summary>用户明确确认的项目 Work Charter 模式（"Team+A" | "Team" | "Direct"）</summary>
    public Dictionary<string, string> ProjectModes { get; set; } = new(StringComparer.Ordinal);

    /// <summary>用户手动“暂忽略”的线程 -> 当时的 lastMessageId（有新消息自动失效恢复提醒）</summary>
    public Dictionary<string, string> IgnoredByMessageId { get; set; } = new(StringComparer.Ordinal);

    /// <summary>用户手动“标为待我处理”的线程 -> 绑定当时的 messageId 与标记时间（新消息到来自动重评估）</summary>
    public Dictionary<string, ManualPinEntry> ManualActionPins { get; set; } = new(StringComparer.Ordinal);

    public Dictionary<string, Sync.Disposition> LocalDispositions { get; set; } = new(StringComparer.Ordinal);

    public MonitorSettings Clone() => new()
    {
        ConfigVersion = ConfigVersion,
        WorkCharterModeEnabled = WorkCharterModeEnabled,
        AllowInsecureHttp = AllowInsecureHttp,
        UiLanguage = UiLanguage,
        IntentTags = IntentTags.ToDictionary(k => k.Key, k => k.Value.ToArray()),
        ModelAliases = new(ModelAliases, StringComparer.OrdinalIgnoreCase),
        LocalDispositions = new(LocalDispositions, StringComparer.Ordinal),
        SyncEnabled = SyncEnabled,
        LocalReadEnabled = LocalReadEnabled,
        PublishLocalSnapshot = PublishLocalSnapshot,
        ShowOfflineEnvironments = ShowOfflineEnvironments,
        HubUrl = HubUrl,
        EnvironmentDisplayName = EnvironmentDisplayName,
        ScreenIndex = ScreenIndex,
        DockEdge = DockEdge,
        EdgeOffset = EdgeOffset,
        CollapsedWidth = CollapsedWidth,
        ExpandedWidth = ExpandedWidth,
        FontScale = FontScale,
        CollapsedMaxProjects = CollapsedMaxProjects,
        ExpandedMaxHeight = ExpandedMaxHeight,
        Topmost = Topmost,
        HoverAutoExpand = HoverAutoExpand,
        ShowSnoozed = ShowSnoozed,
        ShowEmptyProjects = ShowEmptyProjects,
        BlockedAlwaysAboveNeedsAction = BlockedAlwaysAboveNeedsAction,
        CustomT3UserDataDir = CustomT3UserDataDir,
        ThreadRoles = new Dictionary<string, ThreadRole>(ThreadRoles, StringComparer.Ordinal),
        ProjectModes = new Dictionary<string, string>(ProjectModes, StringComparer.Ordinal),
        IgnoredByMessageId = new Dictionary<string, string>(IgnoredByMessageId, StringComparer.Ordinal),
        ManualActionPins = ManualActionPins
            .Where(kv => kv.Value is not null)
            .ToDictionary(
                kv => kv.Key,
                kv => new ManualPinEntry { MessageId = kv.Value.MessageId, PinnedAt = kv.Value.PinnedAt },
                StringComparer.Ordinal)
    };
}
