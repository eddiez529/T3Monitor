using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using T3Monitor.Models;

namespace T3Monitor.Sync;

public static partial class SnapshotProjection
{
    [GeneratedRegex(@"(?i)(?:bearer\s|(?:token|password|secret|api[_-]?key)\s*[:=]|sk-[a-z0-9_-]{12,}|[a-z0-9_-]{48,}|[a-z]:[\\/]|\\\\|https?://)", RegexOptions.CultureInvariant)]
    private static partial Regex PrivateText();
    // A slash within a word, acronym or date is not an absolute path boundary.
    // Also recognize common root directories next to Chinese text without a space.
    [GeneratedRegex(@"~/|(?<![a-z0-9_./-])/(?:home|etc|var|opt|srv|mnt|users|tmp|root|usr|run|bin|sbin|dev|proc|sys|boot|lib|media|volumes|private|applications)(?=/|\s|$)|(?<![\p{L}\p{N}_./-])/+[^\s/]+/",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex UnixPath();

    public static bool Sensitive(string s) => PrivateText().IsMatch(s) || UnixPath().IsMatch(s);

    // Delegated-task IDs can contain long request identifiers and even free-form task names.
    // Remote clients need only a stable identity. Reserve the alias prefix to avoid collisions.
    public static string WireId(string id)
    {
        Protocol.Check(!string.IsNullOrWhiteSpace(id));
        if (id.Length <= 256 && !id.StartsWith("opaque:", StringComparison.Ordinal)
            && !id.StartsWith("thread:", StringComparison.Ordinal) && !Sensitive(id) && !id.Any(char.IsControl))
            return id;
        var digest = SHA256.HashData(Encoding.UTF8.GetBytes(id));
        return "opaque:" + Convert.ToHexString(digest.AsSpan(0, 20));
    }

    private static string Clean(string text, int max)
    {
        if (string.IsNullOrWhiteSpace(text) || text.Any(char.IsControl) || Sensitive(text)) return "[redacted]";
        if (text.Length <= max) return text;
        return text[..(char.IsHighSurrogate(text[max - 2]) ? max - 2 : max - 1)] + "…";
    }

    public static string DisplayName(string name) => Clean(name, 24);

    public static WireSnapshot Project(MonitorSnapshot source, string name)
    {
        Protocol.Check(string.IsNullOrEmpty(source.ReadError) && source.Sources.Count == 0
            && source.Projects.All(p => p.Source == null && p.VisibleThreads.All(t => t.Source == null)));
        long Age(DateTimeOffset t) => Math.Clamp((source.CapturedAt - t).Ticks / TimeSpan.TicksPerMillisecond,
            0, 3155760000000L);
        long? Timer(DateTimeOffset? start) => start.HasValue ? Age(start.Value) : null;
        var projects = source.Projects.Select(p => new WireProject(WireId(p.ProjectId), Clean(p.Title, 160), p.CharterMode,
            p.HiddenReviewerThreads.Count, p.IsReviewOnlyProgress, p.VisibleThreads.Select(t =>
                new WireThread(WireId(t.ThreadId), Clean(t.Title, 256), t.Role, t.IsRoleConfirmed, Clean(t.ModelShort, 48),
                    t.ExecutionState, Timer(t.ExecutionStartedAt), Age(t.PriorityTimestamp),
                    t.AttentionItems.Select(a => new WireAttention(a.Kind, a.Severity, Age(a.OccurredAt))).ToArray(),
                    t.ActiveSubagents.Select(s => new WireSubagent(s.Origin, Clean(s.ModelLabel, 48),
                        Timer(s.StartedAt))).ToArray(), t.PendingBackgroundTasks.Count, t.MessageFingerprint, t.IsUnread)).ToArray())).ToArray();
        return Protocol.Validate(new WireSnapshot(2, source.EnvironmentId,
            Clean(string.IsNullOrWhiteSpace(name) ? source.EnvironmentId[..Math.Min(8, source.EnvironmentId.Length)] : name, 24),
            source.CapturedAt.ToUniversalTime(), projects));
    }
}
