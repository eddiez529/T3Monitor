using static T3Monitor.Services.LocalText;
using T3Monitor.Models;
using T3Monitor.Services;

namespace T3Monitor.Sync;

// TimeProvider timestamps are monotonic. Only server timestamps participate in freshness.
public sealed record RemoteView(HubPage Page, long Arrived)
{
    public TimeSpan Age(ReceivedSnapshot item, TimeProvider clock) =>
        Page.ServerNow - item.ServerReceivedAt + clock.GetElapsedTime(Arrived);
    public bool Stale(ReceivedSnapshot item, TimeProvider clock) =>
        Age(item, clock) > TimeSpan.FromSeconds(Page.StaleAfterSeconds);
}

public static class SnapshotAggregator
{
    public static MonitorSnapshot Merge(MonitorSnapshot? local, RemoteView? remote, MonitorSettings settings,
        TimeProvider clock)
    {
        var now = clock.GetUtcNow();
        var sources = new List<EnvironmentSource>();
        var projects = new List<ProjectItem>();
        if (local is not null)
        {
            var label = string.IsNullOrWhiteSpace(settings.EnvironmentDisplayName) ? L("Local") : settings.EnvironmentDisplayName;
            var own = new EnvironmentSource(local.EnvironmentId, label, false, false, null);
            sources.Add(own);
            var localStates = remote?.Page.Environments.FirstOrDefault(e =>
                e.Snapshot.EnvironmentId == local.EnvironmentId)?.Dispositions?.ToDictionary(d=>d.ThreadId,
                    d=>d with {UpdatedAt=now-clock.GetElapsedTime(remote.Arrived)-(remote.Page.ServerNow-d.UpdatedAt)});
            foreach (var p in local.Projects)
            {
                if (localStates is not {Count: >0}) { projects.Add(p with { Source = own }); continue; }
                var rows = p.VisibleThreads.Concat(p.HiddenReviewerThreads).Select(t => DispositionPolicy.Apply(t,
                    localStates.GetValueOrDefault(SnapshotProjection.WireId(t.ThreadId)),
                    settings.BlockedAlwaysAboveNeedsAction)).ToArray();
                projects.Add(T3StateReader.BuildProjectItem(new(p.ProjectId,p.Title,p.WorkspaceRoot,null,p.PriorityTimestamp),
                    rows,settings) with {Source=own});
            }
        }
        if (remote is not null)
        {
            foreach (var item in remote.Page.Environments)
            {
                var data = item.Snapshot;
                if (local?.EnvironmentId == data.EnvironmentId) continue;
                var age = remote.Age(item, clock);
                var offline = age > TimeSpan.FromSeconds(remote.Page.StaleAfterSeconds);
                if (offline && !settings.ShowOfflineEnvironments) continue;
                var source = new EnvironmentSource(data.EnvironmentId, data.DisplayName, true, offline, item.ServerReceivedAt);
                sources.Add(source);
                foreach (var p in data.Projects)
                {
                    if (p.Threads.Length == 0 && !settings.ShowEmptyProjects) continue;
                    projects.Add(Restore(p, source, now - age, settings.BlockedAlwaysAboveNeedsAction, item.Dispositions, item.ServerReceivedAt));
                }
            }
        }

        var live = projects.Where(p => p.Source?.Offline != true && p.VisibleThreads.Count > 0).ToList();
        var visible = live.SelectMany(p => p.VisibleThreads).ToArray();
        return new MonitorSnapshot
        {
            CapturedAt = now, T3Origin = local?.T3Origin ?? "", EnvironmentId = local?.EnvironmentId ?? "",
            Sources = sources,
            // Settings may edit only the original local data, including locally hidden reviewers.
            AllActiveTopLevelThreads = local?.AllActiveTopLevelThreads ?? [],
            Projects = projects.OrderBy(p => p.Source?.Offline == true).ThenBy(p => p.Bucket)
                .ThenByDescending(p => p.PriorityTimestamp).ToArray(),
            Summary = new SummaryCounts
            {
                BlockedCount = visible.Count(t => t.HasBlockedAttention),
                NeedsActionCount = visible.Count(t => t.HasAttention && !t.HasBlockedAttention),
                WorkingCount = visible.Count(t => t.IsActivelyExecuting),
                StandbyCount = visible.Count(t => !t.HasAttention && !t.IsActivelyExecuting),
                ActiveProjectCount = live.Count, ActiveThreadCount = visible.Length,
                ActiveSubagentCount = visible.Sum(t => t.ActiveSubagents.Count)
            }
        };
    }

    private static ProjectItem Restore(WireProject p, EnvironmentSource source, DateTimeOffset sample, bool blockedFirst, Disposition[]? dispositions, DateTimeOffset serverReceivedAt)
    {
        var rows = p.Threads.Select(t =>
        {
            var action = dispositions?.FirstOrDefault(d=>d.ThreadId==t.ThreadId && d.MessageFingerprint==t.MessageFingerprint);
            if (action != null)
            {
                var items = t.Attention.Where(a=>a.Kind != AttentionKind.ManualPinned &&
                    !(DispositionPolicy.Smart(a.Kind) && (action.Done || action.Pinned))).ToList();
                if (action.Pinned)
                    items.Add(new WireAttention(AttentionKind.ManualPinned,AttentionSeverity.NeedsAction,
                        (long)(serverReceivedAt-action.UpdatedAt).TotalMilliseconds));
                t = t with {Attention=items.ToArray()};
            }
            var state = source.Offline ? ExecutionState.Stopped : t.ExecutionState;
            AttentionItem[] alerts = source.Offline ? [] : t.Attention.Select(a => new AttentionItem
            {
                Kind = a.Kind, Severity = a.Severity, SourceThreadId = t.ThreadId,
                OccurredAt = sample.AddMilliseconds(-a.AgeMs)
            }).OrderBy(a => blockedFirst ? (int)a.Severity : 0).ThenByDescending(a => a.OccurredAt).ToArray();
            return new ThreadItem
            {
                MessageFingerprint = t.MessageFingerprint, IsUnread = t.IsUnread, DispositionRevision = action?.Revision ?? 0,
                IsManualActionPinned = !source.Offline && alerts.Any(a=>a.Kind==AttentionKind.ManualPinned),
                IsSuppressedByUser = action is { Done:true, Pinned:false },
                Source = source, ThreadId = t.ThreadId, ProjectId = p.ProjectId, ProjectTitle = p.Title,
                Title = t.Title, Role = t.Role, IsRoleConfirmed = t.IsRoleConfirmed,
                Provider = "", ModelRaw = "", ModelShort = t.ModelShort,
                ExecutionState = state,
                ExecutionStartedAt = !source.Offline && t.ElapsedMs is long ms ? sample.AddMilliseconds(-ms) : null,
                FrozenElapsed = source.Offline && t.ElapsedMs is long frozen ? TimeSpan.FromMilliseconds(frozen) : null,
                PriorityTimestamp = alerts.FirstOrDefault()?.OccurredAt ?? sample.AddMilliseconds(-t.PriorityAgeMs),
                Bucket = alerts.Length > 0 ? ProjectBucket.Attention :
                    state == ExecutionState.Stopped ? ProjectBucket.Standby : ProjectBucket.Working,
                OfflineAttentionKinds = source.Offline
                    ? t.Attention.Select(a => a.Kind).Distinct().ToArray()
                    : [],
                AttentionItems = alerts, RemoteBackgroundCount = source.Offline ? 0 : t.BackgroundTaskCount,
                ActiveSubagents = source.Offline ? [] : t.Subagents.Select((sub,i) => new SubagentItem
                {
                    SubagentId = i.ToString(), ParentThreadId = t.ThreadId, Origin = sub.Origin,
                    Provider = "", Status = "running", IsRunning = true, ModelLabel = sub.ModelShort,
                    Title = L("Agent"), StartedAt = sub.ElapsedMs is long duration ? sample.AddMilliseconds(-duration) : null
                }).ToArray()
            };
        }).OrderByDescending(t => t.HasAttention).ThenByDescending(t => blockedFirst && t.HasBlockedAttention)
            .ThenByDescending(t => t.HasAttention ? t.PriorityTimestamp : DateTimeOffset.MinValue).ToArray();

        // Preserve source visibility even when a running reviewer is frozen.
        var active = rows.Where(t => t.IsActivelyExecuting).ToArray();
        var primary = rows.FirstOrDefault(t => t.HasAttention) ?? active.FirstOrDefault() ?? rows.FirstOrDefault();
        return new ProjectItem
        {
            Source = source, ProjectId = p.ProjectId, Title = p.Title, WorkspaceRoot = "", CharterMode = p.CharterMode,
            RemoteHiddenCount = p.HiddenReviewerCount, IsReviewOnlyProgress = !source.Offline && p.IsReviewOnlyProgress,
            Bucket = primary?.Bucket ?? ProjectBucket.Standby, HasBlockedAttention = rows.Any(t => t.HasBlockedAttention),
            PriorityTimestamp = primary?.PriorityTimestamp ?? sample,
            VisibleThreads = rows, PrimaryThread = primary, ActiveWorkingThreads = active
        };
    }

    public static string Label(AttentionKind kind) => kind switch
    {
        AttentionKind.PendingChoice => L("Choice"), AttentionKind.PendingConfirm => L("Confirm"),
        AttentionKind.PendingAction => L("Action"),
        AttentionKind.Approval => L("Approval"), AttentionKind.UserInput => L("Input"),
        AttentionKind.NeedsYou => L("NeedsYou"), AttentionKind.Limited => L("Limit"),
        AttentionKind.Failed => L("Failed"), AttentionKind.ChildFailed => L("ChildFailed"),
        AttentionKind.UnreadDone => L("Unread"), AttentionKind.Woke => L("Woke"),
        AttentionKind.ManualPinned => L("Pinned"), _ => throw new InvalidDataException()
    };
}
