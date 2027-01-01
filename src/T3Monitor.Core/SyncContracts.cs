using System.Text.Json;
using System.Text.Json.Serialization;
using T3Monitor.Models;

namespace T3Monitor.Sync;

public sealed record WireSnapshot(int ProtocolVersion, string EnvironmentId, string DisplayName,
    DateTimeOffset CapturedAt, WireProject[] Projects);
public sealed record WireProject(string ProjectId, string Title, string CharterMode,
    int HiddenReviewerCount, bool IsReviewOnlyProgress, WireThread[] Threads);
public sealed record WireThread(string ThreadId, string Title, ThreadRole Role, bool IsRoleConfirmed,
    string ModelShort, ExecutionState ExecutionState, long? ElapsedMs, long PriorityAgeMs,
    WireAttention[] Attention, WireSubagent[] Subagents, int BackgroundTaskCount, string? MessageFingerprint = null, bool IsUnread = false);
public sealed record WireAttention(AttentionKind Kind, AttentionSeverity Severity, long AgeMs);
public sealed record WireSubagent(string Origin, string ModelShort, long? ElapsedMs);
public sealed record ReceivedSnapshot(DateTimeOffset ServerReceivedAt, long Revision, WireSnapshot Snapshot, Disposition[]? Dispositions = null);
public sealed record HubPage(int ProtocolVersion, DateTimeOffset ServerNow, int StaleAfterSeconds,
    ReceivedSnapshot[] Environments);
public sealed record Receipt(int ProtocolVersion, string EnvironmentId, long Revision, DateTimeOffset ServerReceivedAt);

public static class Protocol
{
    public const int MaxBytes = 512 * 1024;
    public const int MaxEnvironments = 32;
    public const int MaxPageBytes = (MaxEnvironments + 1) * MaxBytes;
    public const string ListPath = "/api/v2/environments/snapshots";
    public static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        AllowDuplicateProperties = false,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        RespectNullableAnnotations = true,
        RespectRequiredConstructorParameters = true,
        MaxDepth = 16,
        Converters = { new JsonStringEnumConverter(allowIntegerValues: false) }
    };

    public static T Decode<T>(ReadOnlySpan<byte> bytes) where T : class =>
        JsonSerializer.Deserialize<T>(bytes, Json) ?? throw new JsonException();

    public static bool Id(string? id) => id is { Length: > 0 and <= 128 }
        && !SnapshotProjection.Sensitive(id)
        && id.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');

    public static void Check(bool condition)
    {
        if (!condition) throw new InvalidDataException("Invalid v2 snapshot");
    }

    public static HubPage Validate(HubPage page)
    {
        Check(page.ProtocolVersion == 2 && page.StaleAfterSeconds is >= 1 and <= 3600
            && ValidTime(page.ServerNow) && page.Environments.Length <= MaxEnvironments);
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in page.Environments)
        {
            ArgumentNullException.ThrowIfNull(item);
            Check(item.Revision is > 0 and < long.MaxValue && ValidTime(item.ServerReceivedAt)
                && item.ServerReceivedAt <= page.ServerNow && ids.Add(item.Snapshot.EnvironmentId));
            Validate(item.Snapshot);
            var threads = item.Snapshot.Projects.SelectMany(p=>p.Threads).ToDictionary(t=>t.ThreadId);
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var state in item.Dispositions ?? [])
            {
                Check(state != null && seen.Add(state.ThreadId) && state.Revision is > 0 and < long.MaxValue
                    && ValidTime(state.UpdatedAt) && MessageFingerprint.Valid(state.MessageFingerprint)
                    && threads.TryGetValue(state.ThreadId,out var row) && state.MessageFingerprint == row.MessageFingerprint);
            }
        }
        return page;
    }

    private static bool ValidTime(DateTimeOffset time) =>
        time.Offset == TimeSpan.Zero && time.Year is >= 1970 and <= 9900;

    public static WireSnapshot Validate(WireSnapshot data)
    {
        Check(data.ProtocolVersion == 2 && Id(data.EnvironmentId) && ValidTime(data.CapturedAt));
        Text(data.DisplayName, 24);
        var projects = new HashSet<string>(StringComparer.Ordinal);
        var threads = new HashSet<string>(StringComparer.Ordinal);
        foreach (var p in data.Projects)
        {
            ArgumentNullException.ThrowIfNull(p);
            Text(p.ProjectId, 256);
            Text(p.Title, 160);
            Check(projects.Add(p.ProjectId) && p.CharterMode is "Team+A" or "Team" or "Direct"
                && p.HiddenReviewerCount is >= 0 and <= 100000);
            foreach (var t in p.Threads)
            {
                ArgumentNullException.ThrowIfNull(t);
                Text(t.ThreadId, 256);
                Text(t.Title, 256);
                Text(t.ModelShort, 48);
                Check(t.MessageFingerprint == null || MessageFingerprint.Valid(t.MessageFingerprint));
                Check(t.Attention.Count(a=>a != null && DispositionPolicy.Smart(a.Kind)) <= 1);
                Check(threads.Add(t.ThreadId) && Enum.IsDefined(t.Role) && Enum.IsDefined(t.ExecutionState)
                    && t.BackgroundTaskCount is >= 0 and <= 100000 && Age(t.PriorityAgeMs) && Age(t.ElapsedMs)
                    && (t.ExecutionState != ExecutionState.Stopped ||
                        (t.ElapsedMs is null && t.Subagents.Length == 0 && t.BackgroundTaskCount == 0)));
                foreach (var a in t.Attention)
                    Check(a is not null && Enum.IsDefined(a.Kind) && a.Kind != AttentionKind.UnreadDone && Enum.IsDefined(a.Severity)
                        && (!DispositionPolicy.Smart(a.Kind) || (t.ExecutionState == ExecutionState.Stopped && t.Role != ThreadRole.Reviewer && t.MessageFingerprint != null)) && Age(a.AgeMs)
                        && (DispositionPolicy.Smart(a.Kind) || a.Kind is AttentionKind.ManualPinned or AttentionKind.Woke)
                            == (a.Severity == AttentionSeverity.NeedsAction));
                foreach (var sub in t.Subagents)
                {
                    ArgumentNullException.ThrowIfNull(sub);
                    Check(sub.Origin is "provider_native" or "app_owned" && Age(sub.ElapsedMs));
                    Text(sub.ModelShort, 48);
                }
            }
            var running = p.Threads.Where(t => t.ExecutionState != ExecutionState.Stopped).ToArray();
            Check(p.IsReviewOnlyProgress == (running.Length > 0 &&
                running.All(t => t.Role == ThreadRole.Reviewer && t.IsRoleConfirmed)));
        }
        return data;
    }

    private static bool Age(long? ms) => ms is null or >= 0 and <= 3155760000000L;

    private static void Text(string value, int limit) =>
        Check(!string.IsNullOrWhiteSpace(value) && value.Length <= limit
            && !value.Any(char.IsControl) && !SnapshotProjection.Sensitive(value));
}
