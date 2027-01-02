using static T3Monitor.Services.LocalText;
using T3Monitor.Sync;
using System.Data;
using System.IO;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using T3Monitor.Models;

namespace T3Monitor.Services;

/// <summary>
/// 4-Stage Deterministic State Reader:
///   Stage 1: Single consistent short-lived read-only SQLite transaction (immediately released).
///   Stage 2: Single normalized eligibility & parent-child relationship graph (no split propagation paths).
///   Stage 3: Strictly orthogonal Execution (State + ExecutionStartedAt) vs Attention (Items + OccurredAt).
///   Stage 4: Strict R visibility (confirmed R only) + unified newest-first sorting across projects & threads.
/// </summary>
public sealed class T3StateReader
{
    private readonly string _userDataDir;
    private readonly string _dbPath;

    public string UserDataDir => _userDataDir;
    public string DbPath => _dbPath;

    public T3StateReader(string? customUserDataDir = null)
    {
        _userDataDir = !string.IsNullOrWhiteSpace(customUserDataDir)
            ? customUserDataDir
            : Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                ".t3",
                "userdata");
        _dbPath = Path.Combine(_userDataDir, "statev2.sqlite");
    }

    // Installed only by an isolated test process. Check before even reading environment metadata.
    internal static Action<string>? BeforeDataAccess { get; set; }

    public MonitorSnapshot ReadSnapshot(MonitorSettings settings)
    {
        BeforeDataAccess?.Invoke(_userDataDir);
        var now = DateTimeOffset.UtcNow;
        var envId = ReadEnvironmentId();
        var origin = ReadServerOrigin();

        if (!File.Exists(_dbPath))
        {
            return new MonitorSnapshot
            {
                CapturedAt = now,
                EnvironmentId = envId,
                T3Origin = origin,
                Summary = new SummaryCounts(),
                Projects = Array.Empty<ProjectItem>(),
                AllActiveTopLevelThreads = Array.Empty<ThreadItem>(),
                ReadErrorKey = "MissingDb"
            };
        }

        try
        {
            // =========================================================================
            // STAGE 1: Single short-lived consistent read-only SQLite snapshot
            // =========================================================================
            RawDbSnapshot db;
            var csb = new SqliteConnectionStringBuilder
            {
                DataSource = _dbPath,
                Mode = SqliteOpenMode.ReadOnly,
                DefaultTimeout = 3,
                Pooling = false
            };

            using (var con = new SqliteConnection(csb.ToString()))
            {
                con.Open();
                using (var pragma = con.CreateCommand())
                {
                    pragma.CommandText = "PRAGMA query_only = ON; PRAGMA busy_timeout = 2000;";
                    pragma.ExecuteNonQuery();
                }

                // Explicit DEFERRED read-only transaction guarantees all tables are read from ONE consistent WAL commit point
                // without acquiring any write lock (compatible with Mode=ReadOnly + PRAGMA query_only=ON)!
                using var tx = con.BeginTransaction(deferred: true);
                db = ReadConsistentDbSnapshot(con, tx, settings);
                tx.Commit();
            } // Connection & read lock closed immediately before any in-memory computation!

            return BuildMonitorSnapshot(db, settings, envId, origin, now);
        }
        catch (Exception)
        {
            return new MonitorSnapshot
            {
                CapturedAt = now,
                EnvironmentId = envId,
                T3Origin = origin,
                Summary = new SummaryCounts(),
                Projects = Array.Empty<ProjectItem>(),
                AllActiveTopLevelThreads = Array.Empty<ThreadItem>(),
                ReadErrorKey = "ReadFailed"
            };
        }
    }

    public static MonitorSnapshot BuildMonitorSnapshot(
        RawDbSnapshot db,
        MonitorSettings settings,
        string envId,
        string origin,
        DateTimeOffset now)
    {
        // =========================================================================
        // STAGE 2: Single Unified Eligibility & Parent-Child Graph
        // =========================================================================
        bool IsSnoozedExcluded(RawThreadRow t) =>
            !settings.ShowSnoozed && t.SnoozedUntil is not null && t.SnoozedUntil.Value > now;

        var excludedSnoozedIds = new HashSet<string>(
            db.Threads.Where(IsSnoozedExcluded).Select(t => t.ThreadId),
            StringComparer.Ordinal);

        var eligibleThreads = db.Threads.Where(t => !excludedSnoozedIds.Contains(t.ThreadId)).ToList();
        var eligibleById = eligibleThreads.ToDictionary(t => t.ThreadId, StringComparer.Ordinal);

        // Single Display Root Invariant:
        // Any eligible thread is a display root if it is NOT a subagent, OR its immediate ParentThreadId
        // is empty or absent from eligibleById (broken chain caused by snoozed/settled/archived ancestor).
        var displayRootIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var raw in eligibleThreads)
        {
            var isSubagent = string.Equals(raw.RelationshipToParent, "subagent", StringComparison.OrdinalIgnoreCase);
            if (!isSubagent
                || string.IsNullOrEmpty(raw.ParentThreadId)
                || !eligibleById.ContainsKey(raw.ParentThreadId))
            {
                displayRootIds.Add(raw.ThreadId);
            }
        }

        // Cycle-break pass: ensure every remaining eligible subagent can reach a finalized displayRoot
        // so cycles neither drop threads nor split them across multiple roots.
        foreach (var raw in eligibleThreads)
        {
            if (displayRootIds.Contains(raw.ThreadId)) continue;
            if (ResolveDisplayRoot(raw, eligibleById, displayRootIds) is null)
            {
                displayRootIds.Add(raw.ThreadId);
            }
        }

        // Mount every non-root eligible thread strictly under its single nearest displayRoot.
        var mountedChildrenByRoot = new Dictionary<string, List<RawThreadRow>>(StringComparer.Ordinal);
        var mountedChildIds = new HashSet<string>(StringComparer.Ordinal);

        foreach (var raw in eligibleThreads)
        {
            if (displayRootIds.Contains(raw.ThreadId))
                continue;

            var rootId = ResolveDisplayRoot(raw, eligibleById, displayRootIds);
            if (rootId is null)
                continue;

            mountedChildIds.Add(raw.ThreadId);
            if (!mountedChildrenByRoot.TryGetValue(rootId, out var list))
            {
                list = new List<RawThreadRow>();
                mountedChildrenByRoot[rootId] = list;
            }
            list.Add(raw);
        }

        // =========================================================================
        // STAGE 3: Orthogonal Execution vs Attention Computation per Root Thread
        // =========================================================================
        var threadsByProject = new Dictionary<string, List<ThreadItem>>(StringComparer.Ordinal);
        var allTopLevelThreads = new List<ThreadItem>();

        foreach (var raw in eligibleThreads)
        {
            if (!displayRootIds.Contains(raw.ThreadId))
                continue;

            var projTitle = db.Projects.TryGetValue(raw.ProjectId, out var projInfo)
                ? projInfo.Title
                : raw.ProjectId;

            var (role, isConfirmed) = RolePolicy.ResolveRole(
                raw.ThreadId,
                raw.Title,
                raw.RelationshipToParent,
                db.ScheduledThreadIds.Contains(raw.ThreadId),
                settings.ThreadRoles, settings.WorkCharterModeEnabled);

            var threadItem = ComputeRootThreadItem(
                raw,
                projTitle,
                role,
                isConfirmed,
                mountedChildrenByRoot.TryGetValue(raw.ThreadId, out var mChildren) ? mChildren : Array.Empty<RawThreadRow>(),
                excludedSnoozedIds,
                displayRootIds,
                eligibleById,
                db,
                settings,
                now);

            threadItem = threadItem with { MessageFingerprint = MessageFingerprint.Create(envId, raw.ThreadId, threadItem.LastMessageId) };
            if (!settings.SyncEnabled && settings.LocalDispositions.TryGetValue(
                DispositionPolicy.LocalKey(envId,raw.ThreadId),out var disposition))
                threadItem = DispositionPolicy.Apply(threadItem,disposition,settings.BlockedAlwaysAboveNeedsAction);
            allTopLevelThreads.Add(threadItem);
            if (!threadsByProject.TryGetValue(raw.ProjectId, out var bucket))
            {
                bucket = new List<ThreadItem>();
                threadsByProject[raw.ProjectId] = bucket;
            }
            bucket.Add(threadItem);
        }

        // =========================================================================
        // STAGE 4: Strict R Visibility & Unified Priority Sorting
        // =========================================================================
        var projectItems = new List<ProjectItem>();
        var finalTopLevelById = new Dictionary<string, ThreadItem>(StringComparer.Ordinal);
        foreach (var proj in db.Projects.Values)
        {
            if (proj.ArchivedAt is not null) continue;

            threadsByProject.TryGetValue(proj.ProjectId, out var pThreads);
            pThreads ??= new List<ThreadItem>();

            var projectItem = BuildProjectItem(proj, pThreads, settings);
            foreach (var vt in projectItem.VisibleThreads) finalTopLevelById[vt.ThreadId] = vt;
            foreach (var ht in projectItem.HiddenReviewerThreads) finalTopLevelById[ht.ThreadId] = ht;

            if (projectItem.VisibleThreads.Count == 0 && !settings.ShowEmptyProjects)
                continue;

            projectItems.Add(projectItem);
        }

        // Preserve any active top-level threads whose project record is missing/archived only if non-archived
        var resolvedAllTopLevel = allTopLevelThreads
            .Select(t => finalTopLevelById.TryGetValue(t.ThreadId, out var updated) ? updated : t)
            .OrderBy(t => t.ProjectTitle, StringComparer.OrdinalIgnoreCase)
            .ThenByDescending(t => t.UpdatedAt)
            .ToList();

        projectItems = projectItems
            .OrderBy(p => (int)p.Bucket)
            .ThenBy(p => ProjectSubBucketRank(p, settings.BlockedAlwaysAboveNeedsAction))
            .ThenByDescending(p => p.PriorityTimestamp)
            .ThenBy(p => p.Title, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var visibleThreads = projectItems.SelectMany(p => p.VisibleThreads).ToList();
        var summary = new SummaryCounts
        {
            BlockedCount = visibleThreads.Count(t => t.HasBlockedAttention),
            NeedsActionCount = visibleThreads.Count(t => t.HasAttention && !t.HasBlockedAttention),
            WorkingCount = visibleThreads.Count(t => t.IsActivelyExecuting),
            StandbyCount = visibleThreads.Count(t => !t.HasAttention && !t.IsActivelyExecuting),
            ActiveProjectCount = projectItems.Count(p => p.VisibleThreads.Count > 0),
            ActiveThreadCount = visibleThreads.Count,
            ActiveSubagentCount = visibleThreads.Sum(t => t.ActiveSubagents.Count)
        };

        return new MonitorSnapshot
        {
            CapturedAt = now,
            EnvironmentId = envId,
            T3Origin = origin,
            Summary = summary,
            Projects = projectItems,
            AllActiveTopLevelThreads = resolvedAllTopLevel
        };
    }

    private static ThreadItem ComputeRootThreadItem(
        RawThreadRow root,
        string projectTitle,
        ThreadRole role,
        bool isRoleConfirmed,
        IReadOnlyList<RawThreadRow> mountedChildren,
        HashSet<string> excludedSnoozedIds,
        HashSet<string> displayRootIds,
        Dictionary<string, RawThreadRow> eligibleById,
        RawDbSnapshot db,
        MonitorSettings settings,
        DateTimeOffset now)
    {
        db.LatestRuns.TryGetValue(root.ThreadId, out var rootRun);
        db.LatestMessages.TryGetValue(root.ThreadId, out var rootMsg);
        db.PendingBgTasks.TryGetValue(root.ThreadId, out var rootBg);
        db.LiveItems.TryGetValue(root.ThreadId, out var rootLive);
        rootBg ??= new List<BackgroundTaskInfo>();
        rootLive ??= new List<LiveTurnItemInfo>();

        // --- Single Unified Subagent & Descendant Set (ZERO split paths!) ---
        var mountedChildById = mountedChildren.ToDictionary(c => c.ThreadId, StringComparer.Ordinal);
        var activeSubByKey = new Dictionary<string, SubagentItem>(StringComparer.Ordinal);

        void CollectTableSubagents(string ownerTid)
        {
            if (!db.SubagentsByParent.TryGetValue(ownerTid, out var list)) return;
            foreach (var s in list)
            {
                // UNIFIED EXCLUSION INVARIANT: never mount or propagate a subagent whose child thread
                // is snoozed-excluded OR already promoted to an independent displayRoot!
                if (!string.IsNullOrEmpty(s.ChildThreadId)
                    && (excludedSnoozedIds.Contains(s.ChildThreadId) || displayRootIds.Contains(s.ChildThreadId)))
                    continue;

                if (!s.IsRunning) continue;

                var key = !string.IsNullOrEmpty(s.ChildThreadId) ? "child:" + s.ChildThreadId : "sub:" + s.SubagentId;
                var enriched = s;
                // Always prefer active child run's workStartedAt ?? startedAt ?? requestedAt
                // so mounted subagents share the exact same execution clock basis as parent/standalone threads.
                if (!string.IsNullOrEmpty(s.ChildThreadId)
                    && db.LatestRuns.TryGetValue(s.ChildThreadId, out var cRun) && IsActiveRunStatus(cRun.Status))
                {
                    enriched = enriched with { StartedAt = cRun.WorkStartedAt ?? cRun.StartedAt ?? cRun.RequestedAt };
                }

                // Keep freshest running record if duplicate subagent rows point to same child_thread_id
                if (!activeSubByKey.TryGetValue(key, out var existing)
                    || (enriched.UpdatedAt ?? DateTimeOffset.MinValue) >= (existing.UpdatedAt ?? DateTimeOffset.MinValue))
                {
                    activeSubByKey[key] = enriched;
                }
            }
        }

        // Collect from root and ONLY from eligible mounted descendants
        CollectTableSubagents(root.ThreadId);
        foreach (var child in mountedChildren)
        {
            CollectTableSubagents(child.ThreadId);

            // Synthesize SubagentItem if an eligible mounted child thread is actively executing
            // even when its subagents table row is missing/completed.
            // IsRunning is strictly derived from actual live execution (childRunActive || childHasBg),
            // NEVER from an orphaned pending request on a completed child!
            db.LatestRuns.TryGetValue(child.ThreadId, out var childRun);
            var childRunActive = IsActiveRunStatus(childRun?.Status);
            var childHasBg = db.PendingBgTasks.TryGetValue(child.ThreadId, out var cBg) && cBg.Count > 0;
            var childIsActuallyRunning = childRunActive || childHasBg;

            var key = "child:" + child.ThreadId;
            if (childIsActuallyRunning && !activeSubByKey.ContainsKey(key))
            {
                var synthOrigin = child.ThreadId.StartsWith("thread:subagent:", StringComparison.OrdinalIgnoreCase)
                    ? "provider_native"
                    : "app_owned";
                activeSubByKey[key] = new SubagentItem
                {
                    SubagentId = "synth:" + child.ThreadId,
                    ParentThreadId = root.ThreadId,
                    ChildThreadId = child.ThreadId,
                    Origin = synthOrigin,
                    Provider = child.ProviderKind ?? child.Provider,
                    Status = childRun?.Status ?? "running",
                    Title = child.Title.Length > 42 ? child.Title[..41] + "…" : child.Title,
                    ModelLabel = ModelAliases.FormatModelShort(child.ModelRaw, child.Provider, child.ModelEffort, settings.ModelAliases),
                    StartedAt = childRun?.WorkStartedAt ?? childRun?.StartedAt ?? childRun?.RequestedAt ?? child.CreatedAt,
                    UpdatedAt = child.UpdatedAt,
                    IsRunning = true
                };
            }
        }

        var activeSubs = activeSubByKey.Values
            .Where(s => s.IsRunning)
            .OrderBy(s => s.StartedAt ?? DateTimeOffset.MaxValue)
            .ToList();

        // Single canonical set of eligible child IDs allowed to propagate alerts & bg tasks to root!
        var propagationChildIds = new HashSet<string>(mountedChildById.Keys, StringComparer.Ordinal);
        foreach (var s in activeSubs)
        {
            if (!string.IsNullOrEmpty(s.ChildThreadId)
                && !excludedSnoozedIds.Contains(s.ChildThreadId)
                && !displayRootIds.Contains(s.ChildThreadId))
                propagationChildIds.Add(s.ChildThreadId);
        }

        // Collect active background tasks (root + eligible mounted children)
        var effectiveBgTasks = new List<BackgroundTaskInfo>(rootBg);
        foreach (var cid in propagationChildIds)
        {
            if (db.PendingBgTasks.TryGetValue(cid, out var cBg))
            {
                var label = ResolveChildDisplayTitle(cid, activeSubByKey, eligibleById);
                foreach (var bg in cBg)
                    effectiveBgTasks.Add(bg with { Description = $"[{label}] {bg.Description}" });
            }
        }

        // --- ORTHOGONAL FACT 1: True Execution State & Work Start Clock (NEVER overwritten by request time!) ---
        var rootRunStatus = rootRun?.Status ?? "idle";
        var rootRunActive = IsActiveRunStatus(rootRunStatus);
        var hasLiveChildOrBg = activeSubs.Count > 0 || effectiveBgTasks.Count > 0;

        ExecutionState execState;
        DateTimeOffset? execStartedAt;

        if (rootRunActive)
        {
            execState = ExecutionState.Working;
            execStartedAt = rootRun!.WorkStartedAt ?? rootRun.StartedAt ?? rootRun.RequestedAt;
        }
        else if (hasLiveChildOrBg)
        {
            execState = ExecutionState.Waiting;
            if (activeSubs.Count > 0)
            {
                execStartedAt = activeSubs
                    .Where(s => s.StartedAt is not null)
                    .Select(s => s.StartedAt!.Value)
                    .DefaultIfEmpty(rootRun?.StartedAt ?? rootRun?.RequestedAt ?? root.UpdatedAt)
                    .Min();
            }
            else
            {
                execStartedAt = rootRun?.StartedAt ?? rootRun?.RequestedAt ?? root.UpdatedAt;
            }
        }
        else
        {
            execState = ExecutionState.Stopped;
            execStartedAt = null;
        }

        // --- ORTHOGONAL FACT 2: Attention Items (all independent, sorted OccurredAt DESC!) ---
        var attentionItems = new List<AttentionItem>();

        void AddPendingRequestsFor(string tid, string? childPrefix)
        {
            if (!db.PendingRequests.TryGetValue(tid, out var reqs)) return;
            foreach (var req in reqs)
            {
                var isInput = string.Equals(req.Kind, "user_input", StringComparison.OrdinalIgnoreCase);
                var kindLabel = DisplayFormatter.FormatRequestKindLabel(req.Kind);
                var detail = childPrefix is not null
                    ? (string.IsNullOrWhiteSpace(req.Summary) ? L("Child", childPrefix, kindLabel) : L("Child", childPrefix, req.Summary))
                    : (string.IsNullOrWhiteSpace(req.Summary) ? kindLabel : req.Summary);

                attentionItems.Add(new AttentionItem
                {
                    Kind = isInput ? AttentionKind.UserInput : AttentionKind.Approval,
                    Severity = AttentionSeverity.Blocked,
                    Detail = detail,
                    OccurredAt = req.CreatedAt ?? root.UpdatedAt,
                    SourceThreadId = tid
                });
            }
        }

        AddPendingRequestsFor(root.ThreadId, null);
        foreach (var cid in propagationChildIds)
        {
            AddPendingRequestsFor(cid, ResolveChildDisplayTitle(cid, activeSubByKey, eligibleById));
        }

        // Link requests (NeedsYou) on root + eligible mounted children
        void AddLinkRequestsFor(string tid, string? childPrefix)
        {
            if (!db.LiveItems.TryGetValue(tid, out var items)) return;
            foreach (var li in items)
            {
                if (!string.Equals(li.Type, "link_request", StringComparison.OrdinalIgnoreCase)) continue;
                attentionItems.Add(new AttentionItem
                {
                    Kind = AttentionKind.NeedsYou,
                    Severity = AttentionSeverity.Blocked,
                    Detail = childPrefix is not null ? L("Child", childPrefix, li.Summary) : li.Summary,
                    OccurredAt = li.UpdatedAt ?? root.UpdatedAt,
                    SourceThreadId = tid
                });
            }
        }
        AddLinkRequestsFor(root.ThreadId, null);
        foreach (var cid in propagationChildIds)
            AddLinkRequestsFor(cid, ResolveChildDisplayTitle(cid, activeSubByKey, eligibleById));

        // Root failure / usage limit
        db.FailedRunErrors.TryGetValue(root.ThreadId, out var rootErr);
        var rootLimited = IsActiveUsageLimit(root, rootRun, rootErr);
        var rootFailed = rootRunStatus is "failed" or "interrupted";

        if (rootLimited)
        {
            attentionItems.Add(new AttentionItem
            {
                Kind = AttentionKind.Limited,
                Severity = AttentionSeverity.Blocked,
                Detail = rootErr?.Message,
                OccurredAt = rootRun?.CompletedAt ?? root.UpdatedAt,
                SourceThreadId = root.ThreadId
            });
        }
        else if (rootFailed)
        {
            attentionItems.Add(new AttentionItem
            {
                Kind = AttentionKind.Failed,
                Severity = AttentionSeverity.Blocked,
                LabelKey = rootRunStatus == "interrupted" ? "Interrupted" : null,
                Detail = rootErr?.Message,
                OccurredAt = rootRun?.CompletedAt ?? root.UpdatedAt,
                SourceThreadId = root.ThreadId
            });
        }

        // Propagated child failure / limit (does NOT erase root's ExecutionState!)
        foreach (var cid in propagationChildIds)
        {
            if (!eligibleById.TryGetValue(cid, out var childRaw)) continue;
            db.LatestRuns.TryGetValue(cid, out var cRun);
            db.FailedRunErrors.TryGetValue(cid, out var cErr);
            var childLabel = ResolveChildDisplayTitle(cid, activeSubByKey, eligibleById);

            var cLimited = IsActiveUsageLimit(childRaw, cRun, cErr);
            var cFailed = cRun?.Status is "failed" or "interrupted";

            if (cLimited)
            {
                attentionItems.Add(new AttentionItem
                {
                    Kind = AttentionKind.Limited,
                    Severity = AttentionSeverity.Blocked,
                    LabelKey = "ChildLimit",
                    Detail = string.IsNullOrWhiteSpace(cErr?.Message) ? L("ChildQuota", childLabel) : L("Child", childLabel, cErr.Message),
                    OccurredAt = cRun?.CompletedAt ?? childRaw.UpdatedAt,
                    SourceThreadId = cid
                });
            }
            else if (cFailed)
            {
                attentionItems.Add(new AttentionItem
                {
                    Kind = AttentionKind.ChildFailed,
                    Severity = AttentionSeverity.Blocked,
                    Detail = string.IsNullOrWhiteSpace(cErr?.Message)
                        ? L("Child", childLabel, (cRun!.Status == "interrupted" ? L("Interrupted") : L("Failed")))
                        : L("Child", childLabel, cErr.Message),
                    OccurredAt = cRun?.CompletedAt ?? childRaw.UpdatedAt,
                    SourceThreadId = cid
                });
            }
        }

        // User suppression / manual pin (strictly bound to current message_id — auto-clears on any new message!)
        var isSuppressed = rootMsg is not null
            && settings.IgnoredByMessageId.TryGetValue(root.ThreadId, out var ignoredMsgId)
            && string.Equals(ignoredMsgId, rootMsg.MessageId, StringComparison.Ordinal);

        var hasActiveManualPin = settings.ManualActionPins.TryGetValue(root.ThreadId, out var pinEntry)
            && string.Equals(pinEntry.MessageId ?? "", rootMsg?.MessageId ?? "", StringComparison.Ordinal);

        if (hasActiveManualPin && pinEntry is not null)
        {
            attentionItems.Add(new AttentionItem
            {
                Kind = AttentionKind.ManualPinned,
                Severity = AttentionSeverity.NeedsAction,
                Detail = null,
                OccurredAt = pinEntry.PinnedAt,
                SourceThreadId = root.ThreadId
            });
        }

        bool unread = false;
        if (execState == ExecutionState.Stopped)
        {
            unread = string.Equals(rootRun?.Status, "completed", StringComparison.OrdinalIgnoreCase)
                && rootRun?.CompletedAt is not null
                && (root.LastVisitedAt is null || rootRun.CompletedAt.Value > root.LastVisitedAt.Value);
            var isWoke = root.LastSnoozeWakeAt is not null
                && (root.LastVisitedAt is null || root.LastSnoozeWakeAt.Value > root.LastVisitedAt.Value);

            // Woke is an independent snooze-wake event and is NEVER suppressed by an older message's IgnoredByMessageId
            if (isWoke)
            {
                attentionItems.Add(new AttentionItem
                {
                    Kind = AttentionKind.Woke,
                    Severity = AttentionSeverity.NeedsAction,
                    Detail = null,
                    OccurredAt = root.LastSnoozeWakeAt!.Value,
                    SourceThreadId = root.ThreadId
                });
            }

            // run_id is authoritative. Older schemas have only the request boundary.
            if (!isSuppressed && rootRun?.Status == "completed" && rootMsg?.Role == "assistant"
                && !rootMsg.Streaming && !(root.SnoozedUntil > now)
                && (rootMsg.RunId != null ? rootMsg.RunId == rootRun.RunId : rootMsg.CreatedAt >= rootRun.RequestedAt)
                && IntentClassifier.Evaluate(rootMsg.Text,role,settings.IntentTags).Kind is { } kind)
            {
                attentionItems.Add(new AttentionItem
                {
                    Kind = kind, Severity = AttentionSeverity.NeedsAction,
                    OccurredAt = rootRun.CompletedAt ?? rootMsg.CreatedAt, SourceThreadId = root.ThreadId
                });
            }
        }

        // Sort AttentionItems: newest first (optionally red Blocked before yellow NeedsAction)
        attentionItems = attentionItems
            .OrderBy(a => settings.BlockedAlwaysAboveNeedsAction ? (int)a.Severity : 0)
            .ThenByDescending(a => a.OccurredAt)
            .ToList();

        // Derive Bucket & PriorityTimestamp cleanly
        ProjectBucket bucket;
        DateTimeOffset priorityTs;
        if (attentionItems.Count > 0)
        {
            bucket = ProjectBucket.Attention;
            priorityTs = attentionItems[0].OccurredAt;
        }
        else if (execState != ExecutionState.Stopped)
        {
            bucket = ProjectBucket.Working;
            priorityTs = root.UpdatedAt;
        }
        else
        {
            bucket = ProjectBucket.Standby;
            priorityTs = rootRun?.CompletedAt ?? rootMsg?.CreatedAt ?? root.UpdatedAt;
        }

        var isAssistantMsg = rootMsg is not null && string.Equals(rootMsg.Role, "assistant", StringComparison.OrdinalIgnoreCase);
        var excerpt = isAssistantMsg ? DisplayFormatter.ExtractTailExcerpt(rootMsg!.Text) : null;
        var tailTooltip = isAssistantMsg ? DisplayFormatter.ExtractTailTooltip(rootMsg!.Text) : null;

        return new ThreadItem
        {
            ThreadId = root.ThreadId,
            ProjectId = root.ProjectId,
            ProjectTitle = projectTitle,
            Title = root.Title,
            Role = role,
            IsRoleConfirmed = isRoleConfirmed,
            Provider = root.Provider,
            ModelRaw = root.ModelRaw,
            ModelShort = ModelAliases.FormatModelShort(root.ModelRaw, root.Provider, root.ModelEffort, settings.ModelAliases),
            IsAgyOrchestratorModel = DisplayFormatter.IsAgyOrchestratorModel(root.ModelRaw),
            IsPinned = root.PinnedAt is not null,
            IsSnoozed = root.SnoozedUntil is not null && root.SnoozedUntil.Value > now,
            SnoozedUntil = root.SnoozedUntil,
            Branch = root.Branch,
            WorktreePath = root.WorktreePath,
            ParentThreadId = root.ParentThreadId,
            RelationshipToParent = root.RelationshipToParent,
            ExecutionState = execState,
            ExecutionStartedAt = execStartedAt,
            IsPreparing = rootRunStatus == "preparing",
            AttentionItems = attentionItems,
            Bucket = bucket,
            PriorityTimestamp = priorityTs,
            IsUnread = unread,
            IsSuppressedByUser = isSuppressed,
            IsManualActionPinned = hasActiveManualPin,
            UpdatedAt = root.UpdatedAt,
            LastVisitedAt = root.LastVisitedAt,
            LastMessageId = rootMsg?.MessageId,
            LastMessageRole = rootMsg?.Role,
            LastMessageExcerpt = excerpt,
            LastMessageTailTooltip = tailTooltip,
            ActiveSubagents = activeSubs,
            PendingBackgroundTasks = effectiveBgTasks
        };
    }

    /// <summary>
    /// Strict Reviewer (R) visibility rule:
    /// Applies ONLY to confirmed R threads.
    /// Show R ONLY when BOTH conditions hold:
    ///   1. R itself is actively executing (ExecutionState is Working or Waiting),
    ///   2. ALL other active non-R threads in this project are Stopped (IsActivelyExecuting == false).
    /// </summary>
    public static ProjectItem BuildProjectItem(
        RawProjectRow proj,
        IReadOnlyList<ThreadItem> threads,
        MonitorSettings settings)
    {
        // Project Charter mode: prefer explicit user mapping, else derive ONLY from confirmed A/O roles
        string charterMode;
        if (!settings.WorkCharterModeEnabled) charterMode = "Direct";
        else if (settings.ProjectModes.TryGetValue(proj.ProjectId, out var explicitMode) && !string.IsNullOrWhiteSpace(explicitMode))
        {
            charterMode = explicitMode;
        }
        else
        {
            var hasConfirmedA = threads.Any(t => t.Role == ThreadRole.Architect && t.IsRoleConfirmed);
            var hasConfirmedO = threads.Any(t => t.Role == ThreadRole.Orchestrator && t.IsRoleConfirmed);
            charterMode = hasConfirmedA && hasConfirmedO ? "Team+A" : (hasConfirmedO ? "Team" : "Direct");
        }

        var nonReviewers = threads.Where(t => !(t.Role == ThreadRole.Reviewer && t.IsRoleConfirmed)).ToList();
        var confirmedReviewers = threads.Where(t => t.Role == ThreadRole.Reviewer && t.IsRoleConfirmed).ToList();

        var anyOtherExecuting = nonReviewers.Any(t => t.IsActivelyExecuting);

        var visibleReviewers = new List<ThreadItem>();
        var hiddenReviewers = new List<ThreadItem>();

        foreach (var r in confirmedReviewers)
        {
            if (!settings.WorkCharterModeEnabled || r.IsActivelyExecuting && !anyOtherExecuting)
            {
                visibleReviewers.Add(r with { IsHiddenByReviewerRule = false });
            }
            else
            {
                hiddenReviewers.Add(r with { IsHiddenByReviewerRule = true });
            }
        }

        // STABLE INTRA-PROJECT THREAD SORTING:
        // - Attention threads stay at the top sorted by severity/recency.
        // - Non-Attention threads (Working & Standby) use a strictly stable order (Role -> Title -> ThreadId)
        //   so frequent UpdatedAt ticks never cause expanded thread rows to jump under the pointer.
        var allVisible = nonReviewers.Concat(visibleReviewers).ToList();

        var attentionThreads = allVisible
            .Where(t => t.HasAttention)
            .OrderBy(t => ThreadSubBucketRank(t, settings.BlockedAlwaysAboveNeedsAction))
            .ThenByDescending(t => t.PriorityTimestamp)
            .ThenBy(t => RoleTieBreak(t.Role))
            .ThenBy(t => t.Title, StringComparer.OrdinalIgnoreCase)
            .ThenBy(t => t.ThreadId, StringComparer.Ordinal)
            .ToList();

        var nonAttentionThreads = allVisible
            .Where(t => !t.HasAttention)
            .OrderBy(t => RoleTieBreak(t.Role))
            .ThenBy(t => t.Title, StringComparer.OrdinalIgnoreCase)
            .ThenBy(t => t.ThreadId, StringComparer.Ordinal)
            .ToList();

        var visible = new List<ThreadItem>(allVisible.Count);
        visible.AddRange(attentionThreads);
        visible.AddRange(nonAttentionThreads);

        var activeWorking = visible.Where(t => t.IsActivelyExecuting).ToList();
        var isReviewOnlyProgress = visibleReviewers.Any(t => t.IsActivelyExecuting) && !anyOtherExecuting;

        if (visible.Count == 0)
        {
            return new ProjectItem
            {
                ProjectId = proj.ProjectId,
                Title = proj.Title,
                WorkspaceRoot = proj.WorkspaceRoot,
                CharterMode = charterMode,
                Bucket = ProjectBucket.Standby,
                HasBlockedAttention = false,
                PriorityTimestamp = proj.UpdatedAt,
                IsReviewOnlyProgress = false,
                VisibleThreads = visible,
                HiddenReviewerThreads = hiddenReviewers,
                ActiveWorkingThreads = activeWorking
            };
        }

        // Compute PrimaryThread & Bucket independently from stable visual row order!
        // Ensures Working projects (e.g. only R running while A/O stopped) keep Bucket=Working & HeadlineLabel=L("Reviewing").
        ThreadItem primary;
        if (attentionThreads.Count > 0)
        {
            primary = attentionThreads[0];
        }
        else
        {
            primary = nonAttentionThreads
                .Where(t => t.IsActivelyExecuting)
                .OrderByDescending(t => t.PriorityTimestamp)
                .ThenBy(t => RoleTieBreak(t.Role))
                .ThenBy(t => t.Title, StringComparer.OrdinalIgnoreCase)
                .FirstOrDefault()
                ?? nonAttentionThreads
                    .OrderByDescending(t => t.PriorityTimestamp)
                    .ThenBy(t => RoleTieBreak(t.Role))
                    .First();
        }


        return new ProjectItem
        {
            ProjectId = proj.ProjectId,
            Title = proj.Title,
            WorkspaceRoot = proj.WorkspaceRoot,
            CharterMode = charterMode,
            Bucket = primary.Bucket,
            HasBlockedAttention = visible.Any(t => t.HasBlockedAttention),
            PriorityTimestamp = primary.PriorityTimestamp,
            IsReviewOnlyProgress = isReviewOnlyProgress,
            VisibleThreads = visible,
            HiddenReviewerThreads = hiddenReviewers,
            ActiveWorkingThreads = activeWorking,
            PrimaryThread = primary
        };
    }

    private static int ProjectSubBucketRank(ProjectItem p, bool blockedAboveNeedsAction)
    {
        if (p.Bucket != ProjectBucket.Attention || !blockedAboveNeedsAction) return 0;
        return p.HasBlockedAttention ? 0 : 1;
    }

    private static int ThreadSubBucketRank(ThreadItem t, bool blockedAboveNeedsAction)
    {
        if (t.Bucket != ProjectBucket.Attention || !blockedAboveNeedsAction) return 0;
        return t.HasBlockedAttention ? 0 : 1;
    }

    private static int RoleTieBreak(ThreadRole role) => role switch
    {
        ThreadRole.Architect => 1,
        ThreadRole.Orchestrator => 2,
        ThreadRole.Direct => 3,
        ThreadRole.Reviewer => 4,
        ThreadRole.Normal => 5,
        ThreadRole.Scheduled => 6,
        ThreadRole.Subagent => 7,
        _ => 9
    };

    private static string ResolveChildDisplayTitle(
        string childId,
        Dictionary<string, SubagentItem> activeSubByKey,
        Dictionary<string, RawThreadRow> eligibleById)
    {
        if (activeSubByKey.TryGetValue("child:" + childId, out var s)) return s.Title;
        if (eligibleById.TryGetValue(childId, out var r)) return r.Title;
        return L("Agent");
    }

    private static string? ResolveDisplayRoot(
        RawThreadRow child,
        Dictionary<string, RawThreadRow> eligibleById,
        HashSet<string> displayRootIds)
    {
        var visited = new HashSet<string>(StringComparer.Ordinal) { child.ThreadId };
        var curParent = child.ParentThreadId;

        while (!string.IsNullOrEmpty(curParent))
        {
            if (!visited.Add(curParent)) return null;
            if (displayRootIds.Contains(curParent)) return curParent;
            if (!eligibleById.TryGetValue(curParent, out var parentRow)) return null;
            curParent = parentRow.ParentThreadId;
        }
        return null;
    }

    private static bool IsActiveRunStatus(string? status) =>
        status is "preparing" or "queued" or "starting" or "running" or "waiting";

    private static bool IsActiveUsageLimit(RawThreadRow thread, RawRunRow? latestRun, RawFailureInfo? failure)
    {
        if (latestRun is null || latestRun.Status is not ("failed" or "interrupted"))
            return false;

        if (string.Equals(failure?.FailureClass, "usage_limit", StringComparison.OrdinalIgnoreCase))
            return true;

        if (!thread.HasLimitRecovery)
            return false;

        if (!string.IsNullOrWhiteSpace(thread.LimitRecoveryRunId))
            return string.Equals(thread.LimitRecoveryRunId, latestRun.RunId, StringComparison.Ordinal);

        // Unattributed legacy limitRecovery (missing/whitespace runId) only falls back when
        // the current run is failed and carries no authoritative non-limit failure class.
        return latestRun.Status == "failed" && string.IsNullOrWhiteSpace(failure?.FailureClass);
    }

    // =========================================================================
    // SQLite Consistent Snapshot Queries (all bound to one read-only tx)
    // =========================================================================
    private static RawDbSnapshot ReadConsistentDbSnapshot(SqliteConnection con, SqliteTransaction tx, MonitorSettings settings)
    {
        var projects = ReadProjects(con, tx);
        var scheduled = ReadScheduledThreadIds(con, tx);
        var threads = ReadActiveUnsettledThreads(con, tx);
        var activeTids = threads.Select(t => t.ThreadId).ToList();
        var latestRuns = ReadLatestRuns(con, tx, activeTids);
        var failedRunErrors = ReadFailedRunErrors(con, tx, latestRuns);
        var subagents = ReadSubagentsByParent(con, tx, activeTids, settings);
        var pendingReqs = ReadPendingRuntimeRequests(con, tx);
        var bgTasks = ReadPendingBackgroundTasks(con, tx, threads);
        var liveItems = ReadLiveNonTodoTurnItems(con, tx, activeTids, latestRuns);
        var latestMsgs = ReadLatestMessages(con, tx, activeTids);

        return new RawDbSnapshot(
            projects, scheduled, threads, latestRuns, failedRunErrors,
            subagents, pendingReqs, bgTasks, liveItems, latestMsgs);
    }

    private string ReadEnvironmentId()
    {
        try
        {
            var p = Path.Combine(_userDataDir, "environment-id");
            if (File.Exists(p)) return File.ReadAllText(p).Trim();
        }
        catch { }
        return "";
    }

    private string ReadServerOrigin()
    {
        try
        {
            var p = Path.Combine(_userDataDir, "server-runtime.json");
            if (File.Exists(p))
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(p));
                if (doc.RootElement.TryGetProperty("origin", out var orig) && orig.ValueKind == JsonValueKind.String)
                {
                    var val = orig.GetString();
                    if (!string.IsNullOrWhiteSpace(val)) return val.TrimEnd('/');
                }
            }
        }
        catch { }
        return "http://127.0.0.1:3773";
    }

    private static Dictionary<string, RawProjectRow> ReadProjects(SqliteConnection con, SqliteTransaction tx)
    {
        var map = new Dictionary<string, RawProjectRow>(StringComparer.Ordinal);
        using var cmd = con.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            SELECT project_id, title, workspace_root, archived_at, updated_at
            FROM projection_projects
            WHERE deleted_at IS NULL
        """;
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            var row = new RawProjectRow(
                r.GetString(0),
                r.GetString(1),
                r.IsDBNull(2) ? "" : r.GetString(2),
                ParseTs(r.IsDBNull(3) ? null : r.GetString(3)),
                ParseTs(r.IsDBNull(4) ? null : r.GetString(4)) ?? DateTimeOffset.MinValue);
            map[row.ProjectId] = row;
        }
        return map;
    }

    private static HashSet<string> ReadScheduledThreadIds(SqliteConnection con, SqliteTransaction tx)
    {
        var set = new HashSet<string>(StringComparer.Ordinal);
        using var cmd = con.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "SELECT thread_id FROM scheduled_tasks WHERE enabled = 1 AND thread_id IS NOT NULL";
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            if (!r.IsDBNull(0)) set.Add(r.GetString(0));
        }
        return set;
    }

    private static List<RawThreadRow> ReadActiveUnsettledThreads(SqliteConnection con, SqliteTransaction tx)
    {
        var list = new List<RawThreadRow>();
        using var cmd = con.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            SELECT thread_id, project_id, title, default_provider, provider_instance_id,
                   active_provider_thread_id, created_at, updated_at, payload_json
            FROM orchestration_v2_projection_threads
            WHERE deleted_at IS NULL
              AND archived_at IS NULL
              AND json_extract(payload_json, '$.settledAt') IS NULL
              AND COALESCE(json_extract(payload_json, '$.settledOverride'), '') <> 'settled'
            ORDER BY updated_at DESC
        """;
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            var tid = r.GetString(0);
            var pid = r.GetString(1);
            var title = r.GetString(2);
            var defProv = r.IsDBNull(3) ? "" : r.GetString(3);
            var provInst = r.IsDBNull(4) ? defProv : r.GetString(4);
            var activePtId = r.IsDBNull(5) ? null : r.GetString(5);
            var createdAt = ParseTs(r.GetString(6)) ?? DateTimeOffset.UtcNow;
            var updatedAt = ParseTs(r.GetString(7)) ?? createdAt;
            var payload = r.GetString(8);

            string modelRaw = "";
            string? effort = null;
            string? branch = null;
            string? worktreePath = null;
            string? parentTid = null;
            string? rel = null;
            DateTimeOffset? pinnedAt = null;
            DateTimeOffset? snoozedUntil = null;
            DateTimeOffset? lastVisitedAt = null;
            DateTimeOffset? lastSnoozeWakeAt = null;
            bool hasLimitRecovery = false;
            string? limitRecoveryRunId = null;

            try
            {
                using var doc = JsonDocument.Parse(payload);
                var root = doc.RootElement;

                if (root.TryGetProperty("modelSelection", out var ms) && ms.ValueKind == JsonValueKind.Object)
                {
                    if (ms.TryGetProperty("model", out var m) && m.ValueKind == JsonValueKind.String)
                        modelRaw = m.GetString() ?? "";
                    if (ms.TryGetProperty("options", out var opts) && opts.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var opt in opts.EnumerateArray())
                        {
                            var id = opt.TryGetProperty("id", out var oid) ? oid.GetString() : null;
                            if (id is "thought_level" or "reasoningEffort" or "effort" or "variant")
                            {
                                effort = opt.TryGetProperty("value", out var ov) ? ov.GetString() : null;
                                break;
                            }
                        }
                    }
                }

                branch = GetStringOrNull(root, "branch");
                worktreePath = GetStringOrNull(root, "worktreePath");
                pinnedAt = ParseTs(GetStringOrNull(root, "pinnedAt"));
                snoozedUntil = ParseTs(GetStringOrNull(root, "snoozedUntil"));
                lastVisitedAt = ParseTs(GetStringOrNull(root, "lastVisitedAt"));
                lastSnoozeWakeAt = ParseTs(GetStringOrNull(root, "lastSnoozeWakeAt"));
                if (root.TryGetProperty("limitRecovery", out var lr) && lr.ValueKind == JsonValueKind.Object)
                {
                    hasLimitRecovery = true;
                    var rawRunId = GetStringOrNull(lr, "runId");
                    limitRecoveryRunId = string.IsNullOrWhiteSpace(rawRunId) ? null : rawRunId;
                }

                if (root.TryGetProperty("lineage", out var lin) && lin.ValueKind == JsonValueKind.Object)
                {
                    parentTid = GetStringOrNull(lin, "parentThreadId");
                    rel = GetStringOrNull(lin, "relationshipToParent");
                }
            }
            catch { }

            list.Add(new RawThreadRow(
                tid, pid, title, provInst, modelRaw, effort, activePtId,
                branch, worktreePath, parentTid, rel,
                pinnedAt, snoozedUntil, lastVisitedAt, lastSnoozeWakeAt,
                hasLimitRecovery, createdAt, updatedAt) { ProviderKind = defProv, LimitRecoveryRunId = limitRecoveryRunId });
        }
        return list;
    }

    private static Dictionary<string, RawRunRow> ReadLatestRuns(SqliteConnection con, SqliteTransaction tx, List<string> tids)
    {
        var map = new Dictionary<string, RawRunRow>(StringComparer.Ordinal);
        if (tids.Count == 0) return map;

        using var cmd = con.CreateCommand();
        cmd.Transaction = tx;
        var paramNames = BindThreadIds(cmd, tids);
        cmd.CommandText = $"""
            SELECT r.thread_id, r.run_id, r.ordinal, r.status, r.requested_at, r.completed_at, r.payload_json
            FROM orchestration_v2_projection_runs r
            INNER JOIN (
                SELECT thread_id, MAX(ordinal) AS max_ord
                FROM orchestration_v2_projection_runs
                WHERE thread_id IN ({paramNames})
                GROUP BY thread_id
            ) m ON m.thread_id = r.thread_id AND m.max_ord = r.ordinal
        """;

        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            var tid = reader.GetString(0);
            var runId = reader.GetString(1);
            var ordinal = reader.GetInt32(2);
            var status = reader.GetString(3);
            var reqAt = ParseTs(reader.GetString(4)) ?? DateTimeOffset.UtcNow;
            var compAt = ParseTs(reader.IsDBNull(5) ? null : reader.GetString(5));
            var payload = reader.IsDBNull(6) ? "" : reader.GetString(6);

            DateTimeOffset? startedAt = null;
            DateTimeOffset? workStartedAt = null;

            if (!string.IsNullOrEmpty(payload))
            {
                try
                {
                    using var doc = JsonDocument.Parse(payload);
                    var root = doc.RootElement;
                    startedAt = ParseTs(GetStringOrNull(root, "startedAt"));
                    workStartedAt = ParseTs(GetStringOrNull(root, "workStartedAt"));
                }
                catch { }
            }

            map[tid] = new RawRunRow(tid, runId, ordinal, status, reqAt, startedAt, workStartedAt, compAt);
        }

        return map;
    }

    /// <summary>
    /// Reads real failure class & message from orchestration_v2_projection_turn_items (type='error', status='failed'),
    /// hitting the dedicated partial index orchestration_v2_projection_turn_items_failed_error_idx ONLY for failed latest runs!
    /// </summary>
    private static Dictionary<string, RawFailureInfo> ReadFailedRunErrors(
        SqliteConnection con,
        SqliteTransaction tx,
        Dictionary<string, RawRunRow> latestRuns)
    {
        var map = new Dictionary<string, RawFailureInfo>(StringComparer.Ordinal);
        var failedRuns = latestRuns.Values.Where(r => r.Status is "failed" or "interrupted").ToList();
        if (failedRuns.Count == 0) return map;

        using var cmd = con.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            SELECT payload_json
            FROM orchestration_v2_projection_turn_items
            WHERE thread_id = $tid AND run_id = $rid AND type = 'error' AND status = 'failed'
            ORDER BY updated_at DESC, ordinal DESC
            LIMIT 1
        """;
        var pTid = cmd.Parameters.Add("$tid", SqliteType.Text);
        var pRid = cmd.Parameters.Add("$rid", SqliteType.Text);

        foreach (var fr in failedRuns)
        {
            pTid.Value = fr.ThreadId;
            pRid.Value = fr.RunId;
            var payload = cmd.ExecuteScalar() as string;
            if (string.IsNullOrWhiteSpace(payload)) continue;

            try
            {
                using var doc = JsonDocument.Parse(payload);
                var root = doc.RootElement;
                string? cls = null;
                string? msg = null;
                if (root.TryGetProperty("failure", out var fail) && fail.ValueKind == JsonValueKind.Object)
                {
                    cls = GetStringOrNull(fail, "class");
                    msg = GetStringOrNull(fail, "message") ?? GetStringOrNull(fail, "detail");
                }
                msg ??= GetStringOrNull(root, "title");
                if (msg is not null && msg.Length > 120) msg = msg[..119] + "…";
                map[fr.ThreadId] = new RawFailureInfo(cls, msg);
            }
            catch { }
        }

        return map;
    }

    private static Dictionary<string, List<SubagentItem>> ReadSubagentsByParent(
        SqliteConnection con,
        SqliteTransaction tx,
        List<string> tids, MonitorSettings settings)
    {
        var map = new Dictionary<string, List<SubagentItem>>(StringComparer.Ordinal);
        if (tids.Count == 0) return map;

        using var cmd = con.CreateCommand();
        cmd.Transaction = tx;
        var paramNames = BindThreadIds(cmd, tids);

        cmd.CommandText = $"""
            SELECT s.subagent_id, s.thread_id, s.origin, s.provider, s.provider_instance_id, s.child_thread_id,
                   s.status, s.completion_delivery_state, s.started_at, s.completed_at, s.updated_at, s.payload_json
            FROM orchestration_v2_projection_subagents s
            LEFT JOIN orchestration_v2_projection_threads ct ON ct.thread_id = s.child_thread_id
            WHERE s.thread_id IN ({paramNames})
              AND s.status IN ('pending', 'starting', 'running', 'waiting', 'queued')
              AND s.completed_at IS NULL
              AND (
                    ct.thread_id IS NULL
                    OR (
                         ct.deleted_at IS NULL
                         AND ct.archived_at IS NULL
                         AND json_extract(ct.payload_json, '$.settledAt') IS NULL
                         AND COALESCE(json_extract(ct.payload_json, '$.settledOverride'), '') <> 'settled'
                       )
                  )
            ORDER BY s.updated_at DESC
        """;

        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            var subId = reader.GetString(0);
            var parentTid = reader.GetString(1);
            var origin = reader.GetString(2);
            var provider = reader.GetString(3);
            var provInst = reader.IsDBNull(4) ? provider : reader.GetString(4);
            var childTid = reader.IsDBNull(5) ? null : reader.GetString(5);
            var status = reader.GetString(6);
            var delivery = reader.IsDBNull(7) ? null : reader.GetString(7);
            var startedAt = ParseTs(reader.IsDBNull(8) ? null : reader.GetString(8));
            var completedAt = ParseTs(reader.IsDBNull(9) ? null : reader.GetString(9));
            var updatedAt = ParseTs(reader.IsDBNull(10) ? null : reader.GetString(10));
            var payload = reader.IsDBNull(11) ? "" : reader.GetString(11);

            var isRunning = status is "pending" or "starting" or "running" or "waiting" or "queued"
                            && completedAt is null;

            string title = "";
            string modelRaw = "";
            string? effort = null;

            if (!string.IsNullOrEmpty(payload))
            {
                try
                {
                    using var doc = JsonDocument.Parse(payload);
                    var root = doc.RootElement;
                    title = GetStringOrNull(root, "title")
                            ?? GetStringOrNull(root, "label")
                            ?? "";

                    if (title.Contains('\n'))
                    {
                        var lines = title.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
                            .Select(l => l.Trim())
                            .Where(l => !l.StartsWith("Act as the", StringComparison.OrdinalIgnoreCase))
                            .ToList();
                        title = lines.FirstOrDefault() ?? title.Split('\n')[0];
                    }
                    if (title.Length > 42) title = title[..41] + "…";

                    if (root.TryGetProperty("modelSelection", out var ms) && ms.ValueKind == JsonValueKind.Object)
                    {
                        modelRaw = GetStringOrNull(ms, "model") ?? "";
                        if (ms.TryGetProperty("options", out var opts) && opts.ValueKind == JsonValueKind.Array)
                        {
                            foreach (var opt in opts.EnumerateArray())
                            {
                                var id = opt.TryGetProperty("id", out var oid) ? oid.GetString() : null;
                                if (id is "thought_level" or "reasoningEffort" or "effort")
                                {
                                    effort = opt.TryGetProperty("value", out var ov) ? ov.GetString() : null;
                                    break;
                                }
                            }
                        }
                    }
                    if (string.IsNullOrEmpty(modelRaw))
                        modelRaw = GetStringOrNull(root, "model") ?? "";
                }
                catch { }
            }

            if (string.IsNullOrWhiteSpace(title))
                title = origin == "provider_native" ? L("Native") : L("DelegatedAgent");

            var item = new SubagentItem
            {
                SubagentId = subId,
                ParentThreadId = parentTid,
                ChildThreadId = childTid,
                Origin = origin,
                Provider = provider,
                Status = status,
                CompletionDeliveryState = delivery,
                Title = title,
                ModelLabel = ModelAliases.FormatModelShort(modelRaw, provInst, effort, settings.ModelAliases),
                StartedAt = startedAt,
                CompletedAt = completedAt,
                UpdatedAt = updatedAt,
                IsRunning = isRunning
            };

            if (!map.TryGetValue(parentTid, out var list))
            {
                list = new List<SubagentItem>();
                map[parentTid] = list;
            }
            list.Add(item);
        }

        return map;
    }

    private static Dictionary<string, List<RawRuntimeRequest>> ReadPendingRuntimeRequests(SqliteConnection con, SqliteTransaction tx)
    {
        var map = new Dictionary<string, List<RawRuntimeRequest>>(StringComparer.Ordinal);
        using var cmd = con.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            SELECT runtime_request_id, thread_id, kind, status, created_at
            FROM orchestration_v2_projection_runtime_requests
            WHERE status = 'pending'
            ORDER BY created_at DESC
        """;
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            var reqId = r.GetString(0);
            var tid = r.GetString(1);
            var kind = r.GetString(2);
            var status = r.GetString(3);
            var createdAt = ParseTs(r.IsDBNull(4) ? null : r.GetString(4));

            var info = new RawRuntimeRequest(reqId, tid, kind, status, createdAt, DisplayFormatter.FormatRequestKindLabel(kind));
            if (!map.TryGetValue(tid, out var list))
            {
                list = new List<RawRuntimeRequest>();
                map[tid] = list;
            }
            list.Add(info);
        }
        return map;
    }

    private static Dictionary<string, List<BackgroundTaskInfo>> ReadPendingBackgroundTasks(
        SqliteConnection con,
        SqliteTransaction tx,
        List<RawThreadRow> threads)
    {
        var map = new Dictionary<string, List<BackgroundTaskInfo>>(StringComparer.Ordinal);
        if (threads.Count == 0) return map;

        var activePtByTid = threads.ToDictionary(t => t.ThreadId, t => t.ActiveProviderThreadId, StringComparer.Ordinal);
        var tids = threads.Select(t => t.ThreadId).ToList();

        using var cmd = con.CreateCommand();
        cmd.Transaction = tx;
        var paramNames = BindThreadIds(cmd, tids);
        cmd.CommandText = $"""
            SELECT thread_id, provider_thread_id, payload_json
            FROM orchestration_v2_projection_provider_threads
            WHERE thread_id IN ({paramNames})
              AND CASE WHEN json_valid(payload_json)
                  THEN json_array_length(payload_json, '$.pendingBackgroundTasks') > 0
                  ELSE 0 END
        """;

        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            var tid = r.GetString(0);
            var ptId = r.GetString(1);
            var payload = r.GetString(2);

            // P2-1 fix: Require a non-empty active_provider_thread_id match;
            // when active_provider_thread_id is NULL/empty, skip historical provider threads so stale bg tasks never forge Waiting!
            if (!activePtByTid.TryGetValue(tid, out var expectedPt)
                || string.IsNullOrEmpty(expectedPt)
                || !string.Equals(expectedPt, ptId, StringComparison.Ordinal))
            {
                continue;
            }

            try
            {
                using var doc = JsonDocument.Parse(payload);
                if (doc.RootElement.TryGetProperty("pendingBackgroundTasks", out var arr) && arr.ValueKind == JsonValueKind.Array)
                {
                    foreach (var el in arr.EnumerateArray())
                    {
                        var kind = GetStringOrNull(el, "kind") ?? "task";
                        if (string.Equals(kind, "subagent", StringComparison.OrdinalIgnoreCase))
                            continue; // Subagents are already tracked via unified subagents graph
                        var desc = GetStringOrNull(el, "description") ?? "";
                        if (desc.Length > 72) desc = desc[..71] + "…";
                        var childTid = GetStringOrNull(el, "childThreadId");
                        if (!map.TryGetValue(tid, out var list))
                        {
                            list = new List<BackgroundTaskInfo>();
                            map[tid] = list;
                        }
                        list.Add(new BackgroundTaskInfo { Kind = kind, Description = desc, ChildThreadId = childTid });
                    }
                }
            }
            catch { }
        }

        return map;
    }

    private static Dictionary<string, List<LiveTurnItemInfo>> ReadLiveNonTodoTurnItems(
        SqliteConnection con,
        SqliteTransaction tx,
        List<string> tids,
        Dictionary<string, RawRunRow> latestRuns)
    {
        var map = new Dictionary<string, List<LiveTurnItemInfo>>(StringComparer.Ordinal);
        if (tids.Count == 0) return map;

        using var cmd = con.CreateCommand();
        cmd.Transaction = tx;
        var paramNames = BindThreadIds(cmd, tids);
        cmd.CommandText = $"""
            SELECT thread_id, run_id, type, status, updated_at, payload_json
            FROM orchestration_v2_projection_turn_items
            WHERE thread_id IN ({paramNames})
              AND status IN ('pending', 'running', 'waiting')
              AND type IN ('command_execution', 'dynamic_tool', 'link_request')
        """;

        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            var tid = r.GetString(0);
            var runId = r.IsDBNull(1) ? null : r.GetString(1);
            var type = r.GetString(2);
            var status = r.GetString(3);
            var updatedAt = ParseTs(r.IsDBNull(4) ? null : r.GetString(4));
            var payload = r.IsDBNull(5) ? "" : r.GetString(5);

            // Ignore stale non-link_request items from older finished runs
            if (!string.Equals(type, "link_request", StringComparison.OrdinalIgnoreCase)
                && latestRuns.TryGetValue(tid, out var latestRun)
                && !string.IsNullOrEmpty(runId)
                && !string.Equals(runId, latestRun.RunId, StringComparison.Ordinal))
            {
                continue;
            }

            string summary = "";
            if (!string.IsNullOrEmpty(payload))
            {
                try
                {
                    using var doc = JsonDocument.Parse(payload);
                    summary = GetStringOrNull(doc.RootElement, "title")
                              ?? GetStringOrNull(doc.RootElement, "command")
                              ?? GetStringOrNull(doc.RootElement, "toolName")
                              ?? "";
                    if (summary.Length > 64) summary = summary[..63] + "…";
                }
                catch { }
            }

            if (!map.TryGetValue(tid, out var list))
            {
                list = new List<LiveTurnItemInfo>();
                map[tid] = list;
            }
            list.Add(new LiveTurnItemInfo(type, status, summary, updatedAt));
        }

        return map;
    }

    private static Dictionary<string, RawMessageRow> ReadLatestMessages(SqliteConnection con, SqliteTransaction tx, List<string> tids)
    {
        var map = new Dictionary<string, RawMessageRow>(StringComparer.Ordinal);
        if (tids.Count == 0) return map;

        using var cmd = con.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "PRAGMA table_info(orchestration_v2_projection_messages)";
        var columns = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using (var schema = cmd.ExecuteReader())
            while (schema.Read()) columns.Add(schema.GetString(1));
        var run = columns.Contains("run_id") ? "run_id" : "NULL";
        var streaming = columns.Contains("streaming") ? "streaming" : "0";
        cmd.CommandText = $"""
            SELECT message_id, role, created_at, json_extract(payload_json, '$.text'), {run}, {streaming}
            FROM orchestration_v2_projection_messages
            WHERE thread_id = $tid
            ORDER BY created_at DESC, message_id DESC
            LIMIT 1
        """;
        var pTid = cmd.Parameters.Add("$tid", SqliteType.Text);

        foreach (var tid in tids)
        {
            pTid.Value = tid;
            using var r = cmd.ExecuteReader();
            if (r.Read())
            {
                map[tid] = new RawMessageRow(
                    r.GetString(0),
                    r.GetString(1),
                    ParseTs(r.GetString(2)) ?? DateTimeOffset.MinValue,
                    r.IsDBNull(3) ? "" : r.GetString(3),
                    r.IsDBNull(4) ? null : r.GetString(4), !r.IsDBNull(5) && r.GetBoolean(5));
            }
        }

        return map;
    }

    private static string BindThreadIds(SqliteCommand cmd, List<string> tids)
    {
        var names = new List<string>(tids.Count);
        for (int i = 0; i < tids.Count; i++)
        {
            var name = $"$t{i}";
            names.Add(name);
            cmd.Parameters.AddWithValue(name, tids[i]);
        }
        return string.Join(",", names);
    }

    private static string? GetStringOrNull(JsonElement el, string prop)
    {
        if (el.TryGetProperty(prop, out var v) && v.ValueKind == JsonValueKind.String)
            return v.GetString();
        return null;
    }

    private static DateTimeOffset? ParseTs(string? s)
    {
        if (string.IsNullOrWhiteSpace(s)) return null;
        return DateTimeOffset.TryParse(s, out var dto) ? dto : null;
    }

    public sealed record RawProjectRow(
        string ProjectId,
        string Title,
        string WorkspaceRoot,
        DateTimeOffset? ArchivedAt,
        DateTimeOffset UpdatedAt);

    public sealed record RawThreadRow(
        string ThreadId,
        string ProjectId,
        string Title,
        string Provider,
        string ModelRaw,
        string? ModelEffort,
        string? ActiveProviderThreadId,
        string? Branch,
        string? WorktreePath,
        string? ParentThreadId,
        string? RelationshipToParent,
        DateTimeOffset? PinnedAt,
        DateTimeOffset? SnoozedUntil,
        DateTimeOffset? LastVisitedAt,
        DateTimeOffset? LastSnoozeWakeAt,
        bool HasLimitRecovery,
        DateTimeOffset CreatedAt,
        DateTimeOffset UpdatedAt)
    {
        // Keep the canonical provider separate from the instance name for synthesized children.
        public string? ProviderKind { get; init; }
        public string? LimitRecoveryRunId { get; init; }
    }

    public sealed record RawRunRow(
        string ThreadId,
        string RunId,
        int Ordinal,
        string Status,
        DateTimeOffset RequestedAt,
        DateTimeOffset? StartedAt,
        DateTimeOffset? WorkStartedAt,
        DateTimeOffset? CompletedAt);

    public sealed record RawFailureInfo(string? FailureClass, string? Message);

    public sealed record RawRuntimeRequest(
        string RequestId,
        string ThreadId,
        string Kind,
        string Status,
        DateTimeOffset? CreatedAt,
        string Summary);

    public sealed record LiveTurnItemInfo(
        string Type,
        string Status,
        string Summary,
        DateTimeOffset? UpdatedAt);

    public sealed record RawMessageRow(
        string MessageId,
        string Role,
        DateTimeOffset CreatedAt,
        string Text, string? RunId = null, bool Streaming = false);

    public sealed record RawDbSnapshot(
        Dictionary<string, RawProjectRow> Projects,
        HashSet<string> ScheduledThreadIds,
        List<RawThreadRow> Threads,
        Dictionary<string, RawRunRow> LatestRuns,
        Dictionary<string, RawFailureInfo> FailedRunErrors,
        Dictionary<string, List<SubagentItem>> SubagentsByParent,
        Dictionary<string, List<RawRuntimeRequest>> PendingRequests,
        Dictionary<string, List<BackgroundTaskInfo>> PendingBgTasks,
        Dictionary<string, List<LiveTurnItemInfo>> LiveItems,
        Dictionary<string, RawMessageRow> LatestMessages);
}
