using static T3Monitor.Services.LocalText;
using System.Text.Json.Serialization;

namespace T3Monitor.Models;

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum ThreadRole
{
    Normal,        // 普通 / 未指定（默认永远可见，绝不误隐藏）
    Architect,     // A（架构师）
    Orchestrator,  // O（交付统筹）
    Direct,        // D（Direct 交付负责人 · 永远可见，不参与 R 隐藏）
    Reviewer,      // R（独立审查 · 遵守严格显隐规则）
    Scheduled,     // 定时任务（来自 scheduled_tasks 结构化表）
    Subagent       // 子代理（来自 lineage 结构化字段）
}

public enum ExecutionState
{
    Stopped,   // 已停止（未运行且无运行中子任务）
    Working,   // 本线程正在运行（preparing/queued/starting/running/waiting）
    Waiting    // 本线程回合已结束，正在等待运行中的子代理或后台命令
}

public enum AttentionKind
{
    Approval,      // 待审批（command / file-change / file-read / mcp-elicitation）
    UserInput,     // 等回答（user_input 提问卡）
    NeedsYou,      // 需外部操作（link_request）
    Limited,       // 额度受限（limitRecovery / usage_limit）
    Failed,        // 本线程执行报错或中断
    ChildFailed,   // 运行中父线程名下有子代理报错/受限
    PendingChoice, PendingConfirm, PendingAction,
    UnreadDone,    // 刚完成未读（仅供 v1 缓存导入时清理）
    Woke,          // 暂缓唤醒未看
    ManualPinned   // 用户手动标为待我处理（绑定 message_id）
}

public enum AttentionSeverity
{
    Blocked = 1,     // 🔴 阻塞/报错
    NeedsAction = 2  // 🟡🟠 待查看/待处理
}

public enum ProjectBucket
{
    Attention = 1, // 有任意待处理提醒（🔴 / 🟡 / 🟠）
    Working = 2,   // 无提醒，正在自动推进（🔵）
    Standby = 3    // 无提醒且已停止（⚪）
}

public enum HudViewMode
{
    Slim,   // 常态极简单行汇总条（默认启动态）
    Peek,   // 鼠标悬停轻展开（横向 Top-N 卡片 + 大号「查看详细」按钮）
    Detail  // 点击「查看详细」进入完整竖排详情
}

public sealed record AttentionItem
{
    public required AttentionKind Kind { get; init; }
    public required AttentionSeverity Severity { get; init; }
    public string? LabelKey { get; init; }
    public string Label
    {
        get => field ?? (LabelKey != null ? L(LabelKey) : Sync.SnapshotAggregator.Label(Kind));
        init;
    }
    public string? Detail { get; init; }
    public required DateTimeOffset OccurredAt { get; init; }
    public required string SourceThreadId { get; init; }
}

public sealed record SubagentItem
{
    public required string SubagentId { get; init; }
    public required string ParentThreadId { get; init; }
    public string? ChildThreadId { get; init; }
    public required string Origin { get; init; } // "app_owned" | "provider_native"
    public required string Provider { get; init; }
    public required string Status { get; init; }
    public string? CompletionDeliveryState { get; init; }
    public required string Title { get; init; }
    public required string ModelLabel { get; init; }
    public DateTimeOffset? StartedAt { get; init; }
    public DateTimeOffset? CompletedAt { get; init; }
    public DateTimeOffset? UpdatedAt { get; init; }
    public bool IsRunning { get; init; }

    public string OriginBadge
    {
        get
        {
            if (Origin != "provider_native") return L("Delegated");
            // Sync v2 has no provider field. Never infer it from a model alias or title.
            return Provider?.Trim().ToLowerInvariant() switch
            {
                "antigravity" => L("Agy"),
                "codex" => L("Codex"),
                "claude" or "claude-code" => L("Claude"),
                _ => L("UnknownNative")
            };
        }
    }
}

public sealed record BackgroundTaskInfo
{
    public required string Kind { get; init; }
    public required string Description { get; init; }
    public string? ChildThreadId { get; init; }
}

public sealed record ThreadItem
{
    public EnvironmentSource? Source { get; init; }
    public string? MessageFingerprint { get; init; }
    public bool IsUnread { get; init; }
    public long DispositionRevision { get; init; }
    public TimeSpan? FrozenElapsed { get; init; }
    public IReadOnlyList<AttentionKind> OfflineAttentionKinds { get; init; } = [];
    public IReadOnlyList<string> OfflineAttentionLabels => OfflineAttentionKinds.Select(Sync.SnapshotAggregator.Label).ToArray();
    public int RemoteBackgroundCount { get; init; }
    public required string ThreadId { get; init; }
    public required string ProjectId { get; init; }
    public required string ProjectTitle { get; init; }
    public required string Title { get; init; }
    public required ThreadRole Role { get; init; }
    public bool IsRoleConfirmed { get; init; }
    public required string Provider { get; init; }
    public required string ModelRaw { get; init; }
    public required string ModelShort { get; init; }
    public bool IsAgyOrchestratorModel { get; init; }
    public bool IsPinned { get; init; }
    public bool IsSnoozed { get; init; }
    public DateTimeOffset? SnoozedUntil { get; init; }
    public string? Branch { get; init; }
    public string? WorktreePath { get; init; }
    public string? ParentThreadId { get; init; }
    public string? RelationshipToParent { get; init; }

    // --- Orthogonal Fact 1: True Execution State & Work Clock ---
    public required ExecutionState ExecutionState { get; init; }
    public DateTimeOffset? ExecutionStartedAt { get; init; }
    public bool IsPreparing { get; init; }
    public string ExecutionLabel
    {
        get => field ?? ExecutionState switch
        {
            ExecutionState.Working when IsPreparing => L("Preparing"),
            ExecutionState.Working => Role == ThreadRole.Reviewer ? L("Reviewing") : L("Running"),
            ExecutionState.Waiting when ActiveSubagents.Count > 0 =>
                L(Role == ThreadRole.Reviewer ? "ReviewWait" : "WaitAgents", ActiveSubagents.Count),
            ExecutionState.Waiting => L("WaitTasks"),
            _ => ""
        };
        init;
    }
    public bool IsActivelyExecuting => ExecutionState is ExecutionState.Working or ExecutionState.Waiting;

    // --- Orthogonal Fact 2: Attention / Alert Items (sorted OccurredAt DESC) ---
    public IReadOnlyList<AttentionItem> AttentionItems { get; init; } = Array.Empty<AttentionItem>();
    public AttentionItem? PrimaryAttention => AttentionItems.Count > 0 ? AttentionItems[0] : null;
    public bool HasAttention => AttentionItems.Count > 0;
    public bool HasBlockedAttention => AttentionItems.Any(a => a.Severity == AttentionSeverity.Blocked);

    // --- Derived Bucket & Sort Timestamp (consistent across project header, thread row, and collapsed Top-N) ---
    public required ProjectBucket Bucket { get; init; }
    public required DateTimeOffset PriorityTimestamp { get; init; }

    public bool IsHiddenByReviewerRule { get; init; }
    public bool IsSuppressedByUser { get; init; }
    public bool IsManualActionPinned { get; init; }

    public DateTimeOffset UpdatedAt { get; init; }
    public DateTimeOffset? LastVisitedAt { get; init; }
    public string? LastMessageId { get; init; }
    public string? LastMessageRole { get; init; }
    public string? LastMessageExcerpt { get; init; }
    public string? LastMessageTailTooltip { get; init; }

    public IReadOnlyList<SubagentItem> ActiveSubagents { get; init; } = Array.Empty<SubagentItem>();
    public IReadOnlyList<BackgroundTaskInfo> PendingBackgroundTasks { get; init; } = Array.Empty<BackgroundTaskInfo>();
}

public sealed record EnvironmentSource(string Id, string Label, bool Remote, bool Offline, DateTimeOffset? ReceivedAt);

public sealed record ProjectItem
{
    public EnvironmentSource? Source { get; init; }
    public int RemoteHiddenCount { get; init; }
    public required string ProjectId { get; init; }
    public required string Title { get; init; }
    public required string WorkspaceRoot { get; init; }
    public required string CharterMode { get; init; } // Explicit or confirmed-role derived: "Team+A" | "Team" | "Direct"
    public required ProjectBucket Bucket { get; init; }
    public required bool HasBlockedAttention { get; init; }
    public string HeadlineLabel
    {
        get => field ?? (Source?.Offline == true ? L("Offline") : PrimaryThread?.PrimaryAttention?.Label ??
            (PrimaryThread == null ? L("Empty") : IsReviewOnlyProgress ? L("Reviewing") :
             PrimaryThread.IsActivelyExecuting ? PrimaryThread.ExecutionLabel : L("Standby")));
        init;
    }
    public required DateTimeOffset PriorityTimestamp { get; init; }
    public bool IsReviewOnlyProgress { get; init; }

    public IReadOnlyList<ThreadItem> VisibleThreads { get; init; } = Array.Empty<ThreadItem>();
    public IReadOnlyList<ThreadItem> HiddenReviewerThreads { get; init; } = Array.Empty<ThreadItem>();
    public IReadOnlyList<ThreadItem> ActiveWorkingThreads { get; init; } = Array.Empty<ThreadItem>();
    public ThreadItem? PrimaryThread { get; init; }
}

public sealed record SummaryCounts
{
    public int BlockedCount { get; init; }
    public int NeedsActionCount { get; init; }
    public int WorkingCount { get; init; }
    public int StandbyCount { get; init; }
    public int ActiveProjectCount { get; init; }
    public int ActiveThreadCount { get; init; }
    public int ActiveSubagentCount { get; init; }
}

public sealed record MonitorSnapshot
{
    public IReadOnlyList<EnvironmentSource> Sources { get; init; } = [];
    public required DateTimeOffset CapturedAt { get; init; }
    public required string EnvironmentId { get; init; }
    public required string T3Origin { get; init; }
    public required SummaryCounts Summary { get; init; }
    public required IReadOnlyList<ProjectItem> Projects { get; init; }
    public required IReadOnlyList<ThreadItem> AllActiveTopLevelThreads { get; init; }
    public string? ReadErrorKey { get; init; }
    public string? ReadError { get => ReadErrorKey == null ? field : L(ReadErrorKey); init; }
}
