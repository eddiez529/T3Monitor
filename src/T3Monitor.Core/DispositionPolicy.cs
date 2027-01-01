using T3Monitor.Models;

namespace T3Monitor.Sync;

public sealed record Disposition(string ThreadId, string MessageFingerprint, bool Done, bool Pinned,
    long Revision, DateTimeOffset UpdatedAt);
public sealed record DispositionRequest(int ProtocolVersion, string ThreadId, string MessageFingerprint, string Action);

public static class DispositionPolicy
{
    public static bool Smart(AttentionKind kind) => kind is AttentionKind.PendingChoice
        or AttentionKind.PendingConfirm or AttentionKind.PendingAction;

    public static string LocalKey(string environment, string thread) => $"{environment.Length}:{environment}{thread}";

    public static Disposition Change(Disposition? previous, DispositionRequest request, DateTimeOffset now)
    {
        Protocol.Check(request.ProtocolVersion == 2 && MessageFingerprint.Valid(request.MessageFingerprint)
            && request.Action is "pin" or "unpin" or "done");
        if (previous?.MessageFingerprint != request.MessageFingerprint) previous = null;
        return new(request.ThreadId,request.MessageFingerprint,request.Action == "done" || previous?.Done == true,
            request.Action == "pin",checked((previous?.Revision ?? 0)+1),now);
    }

    public static ThreadItem Apply(ThreadItem row, Disposition? state, bool blockedFirst)
    {
        if (state == null || state.MessageFingerprint != row.MessageFingerprint) return row;
        var items = row.AttentionItems.Where(a => a.Kind != AttentionKind.ManualPinned &&
            !(Smart(a.Kind) && (state.Done || state.Pinned))).ToList();
        if (state.Pinned)
            items.Add(new AttentionItem { Kind = AttentionKind.ManualPinned, Severity = AttentionSeverity.NeedsAction,
                OccurredAt = state.UpdatedAt, SourceThreadId = row.ThreadId });
        var sorted = items.OrderBy(a => blockedFirst ? (int)a.Severity : 0).ThenByDescending(a => a.OccurredAt).ToArray();
        return row with { AttentionItems = sorted, IsManualActionPinned = state.Pinned,
            IsSuppressedByUser = state.Done && !state.Pinned, DispositionRevision = state.Revision,
            Bucket = sorted.Length > 0 ? ProjectBucket.Attention : row.IsActivelyExecuting ? ProjectBucket.Working : ProjectBucket.Standby,
            PriorityTimestamp = sorted.FirstOrDefault()?.OccurredAt ?? row.PriorityTimestamp };
    }
}
