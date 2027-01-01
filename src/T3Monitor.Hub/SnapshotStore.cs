using System.Text.Json;
using T3Monitor.Sync;

namespace T3Monitor.Hub;

public sealed class SnapshotStore
{
    private readonly string _path;
    private readonly HubOptions _options;
    private readonly TimeProvider _clock;
    private readonly object _gate = new();
    // HTTP pages contain only visible rows. Retained dispositions are private disk state.
    private sealed record Retained(string EnvironmentId, Disposition State);
    private sealed record CacheFile(int CacheVersion, HubPage Page, Retained[] Hidden);
    private const int MaxStatesPerEnvironment = 4096;
    private ReceivedSnapshot[] _current = [];
    private Retained[] _hidden = [];
    public bool CacheRecovered { get; private set; }
    public bool WriteFailed { get; private set; }

    public SnapshotStore(string path, HubOptions options, TimeProvider clock)
    {
        _path = path;
        _options = options;
        _clock = clock;
        foreach (var file in new[] { path, path + ".bak" })
        {
            if (!File.Exists(file)) continue;
            try
            {
                Protocol.Check(new FileInfo(file).Length <= Protocol.MaxPageBytes);
                var bytes = File.ReadAllBytes(file);
                using var json = JsonDocument.Parse(bytes);
                Protocol.Check(json.RootElement.ValueKind == JsonValueKind.Object);
                var cache = json.RootElement.TryGetProperty("cacheVersion", out _)
                    ? Protocol.Decode<CacheFile>(bytes)
                    : new CacheFile(1, Protocol.Decode<HubPage>(bytes), []);
                Protocol.Check(cache.CacheVersion == 1);
                var stored = cache.Page;
                if (stored.ProtocolVersion == 1)
                {
                    // v1 samples have no addressable message; never infer a disposition from them.
                    stored = stored with {ProtocolVersion=2, Environments=stored.Environments.Select(e =>
                        e with { Dispositions=null, Snapshot=e.Snapshot with {ProtocolVersion=2,
                            Projects=e.Snapshot.Projects.Select(p=>p with { Threads=p.Threads.Select(t=>t with
                            { MessageFingerprint=null, Attention=t.Attention.Where(a=>a.Kind!=T3Monitor.Models.AttentionKind.UnreadDone).ToArray() })
                            .ToArray() }).ToArray()} }).ToArray()};
                }
                Protocol.Validate(stored);
                Protocol.Check(stored.Environments.All(e => e.ServerReceivedAt <= clock.GetUtcNow()));
                ValidateRetained(stored, cache.Hidden);
                _current = stored.Environments;
                _hidden = cache.Hidden;
                CacheRecovered |= file != path;
                break;
            }
            catch (Exception e) when (e is JsonException or InvalidDataException or ArgumentException or NullReferenceException)
            {
                File.Move(file, file + ".invalid-" + Guid.NewGuid().ToString("N"));
                CacheRecovered = true;
            }
        }
    }

    private static void ValidateRetained(HubPage page, Retained[] hidden)
    {
        var environments = page.Environments.ToDictionary(e => e.Snapshot.EnvironmentId, StringComparer.Ordinal);
        foreach (var group in hidden.GroupBy(entry => entry.EnvironmentId, StringComparer.Ordinal))
        {
            Protocol.Check(environments.ContainsKey(group.Key));
            var env = environments[group.Key];
            Protocol.Check(group.Count() + (env.Dispositions?.Length ?? 0) <= MaxStatesPerEnvironment);
            var ids = env.Snapshot.Projects.SelectMany(p => p.Threads)
                .Select(t => t.ThreadId).ToHashSet(StringComparer.Ordinal);
            foreach (var entry in group)
            {
                var d = entry.State;
                Protocol.Check(!string.IsNullOrWhiteSpace(d.ThreadId) && d.ThreadId.Length <= 256
                    && !d.ThreadId.Any(char.IsControl) && !SnapshotProjection.Sensitive(d.ThreadId)
                    && ids.Add(d.ThreadId) && MessageFingerprint.Valid(d.MessageFingerprint)
                    && d.Revision is > 0 and < long.MaxValue && d.UpdatedAt.Offset == TimeSpan.Zero
                    && d.UpdatedAt.Year is >= 1970 and <= 9900);
            }
        }
    }

    public HubPage Read()
    {
        lock (_gate) return new(2, _clock.GetUtcNow(), _options.StaleAfterSeconds, _current);
    }

    public (int Status, Receipt? Value) Put(WireSnapshot data, long expected) => Commit(data, expected);
    internal (int Status, Receipt? Value) Collect(WireSnapshot data) => Commit(data, null);

    private (int Status, Receipt? Value) Commit(WireSnapshot data, long? expected)
    {
        Protocol.Validate(data);
        if ((data.EnvironmentId == _options.LocalEnvironmentId) != (expected is null)) return (403, null);
        if (JsonSerializer.SerializeToUtf8Bytes(data, Protocol.Json).Length > Protocol.MaxBytes) return (413, null);
        lock (_gate)
        {
            var old = _current.FirstOrDefault(e => e.Snapshot.EnvironmentId == data.EnvironmentId);
            var revision = old?.Revision ?? 0;
            if (expected.HasValue && expected.Value != revision) return (409, null);
            if (old is null && _current.Length >= Protocol.MaxEnvironments) return (503, null);
            var now = _clock.GetUtcNow();
            var fingerprints = data.Projects.SelectMany(p=>p.Threads).ToDictionary(t=>t.ThreadId,t=>t.MessageFingerprint);
            var hidden = _hidden.Where(e => e.EnvironmentId != data.EnvironmentId).ToList();
            var visible = new List<Disposition>();
            var prior = (old?.Dispositions ?? []).Concat(_hidden
                .Where(e => e.EnvironmentId == data.EnvironmentId).Select(e => e.State));
            foreach (var state in prior)
            {
                // Absence can also mean snooze or a role change. Only a replacement
                // observed on the same visible thread invalidates its old decision.
                if (!fingerprints.TryGetValue(state.ThreadId, out var fingerprint))
                    hidden.Add(new Retained(data.EnvironmentId, state));
                else if (fingerprint == state.MessageFingerprint)
                    visible.Add(state);
            }
            var kept = visible.Count == 0 ? null : visible.ToArray();
            var next = _current.Where(e => e.Snapshot.EnvironmentId != data.EnvironmentId)
                .Append(new ReceivedSnapshot(now, checked(revision + 1), data, kept))
                .OrderBy(e => e.Snapshot.EnvironmentId, StringComparer.Ordinal).ToArray();
            if (!Persist(next,now,hidden.ToArray())) return (503,null);
            return (200,new(2,data.EnvironmentId,revision+1,now));
        }
    }

    public (int Status, Disposition? Value) Change(string id, DispositionRequest request, long expected)
    {
        Protocol.Check(Protocol.Id(id) && request.ProtocolVersion == 2 && MessageFingerprint.Valid(request.MessageFingerprint)
            && !string.IsNullOrWhiteSpace(request.ThreadId) && request.Action is "done" or "pin" or "unpin");
        lock (_gate)
        {
            var now = _clock.GetUtcNow();
            var old = _current.FirstOrDefault(e=>e.Snapshot.EnvironmentId==id);
            if (old == null || now - old.ServerReceivedAt > TimeSpan.FromSeconds(_options.StaleAfterSeconds)) return (409,null);
            var thread = old.Snapshot.Projects.SelectMany(p=>p.Threads).FirstOrDefault(t=>t.ThreadId==request.ThreadId);
            if (thread?.MessageFingerprint != request.MessageFingerprint) return (409,null);
            var states = old.Dispositions ?? [];
            var previous = states.FirstOrDefault(x=>x.ThreadId==request.ThreadId);
            if ((previous?.Revision ?? 0) != expected) return (409,null);
            // Refuse new entries at capacity instead of resetting existing CAS versions.
            if (previous == null && states.Length + _hidden.Count(e => e.EnvironmentId == id) >= MaxStatesPerEnvironment)
                return (503,null);
            var value = DispositionPolicy.Change(previous,request,now);
            var updated = old with {Dispositions=states.Where(x=>x.ThreadId!=request.ThreadId).Append(value).ToArray()};
            var next = _current.Select(e=>e==old ? updated : e).ToArray();
            return Persist(next,now,_hidden) ? (200,value) : (503,null);
        }
    }

    // Caller holds _gate across validation, disk commit and publication.
    private bool Persist(ReceivedSnapshot[] next, DateTimeOffset now, Retained[] hidden)
    {
        var tmp = _path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            var page = Protocol.Validate(new HubPage(2, now, _options.StaleAfterSeconds, next));
            using (var stream = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                if (hidden.Length == 0) JsonSerializer.Serialize(stream, page, Protocol.Json);
                else JsonSerializer.Serialize(stream, new CacheFile(1, page, hidden), Protocol.Json);
                Protocol.Check(stream.Length <= Protocol.MaxPageBytes);
                stream.Flush(true);
            }
            if (File.Exists(_path)) File.Replace(tmp, _path, _path + ".bak");
            else File.Move(tmp, _path);
            _current = next;
            _hidden = hidden;
            WriteFailed = false;
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            WriteFailed = true;
            return false;
        }
        finally
        {
            try { File.Delete(tmp); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { WriteFailed = true; }
        }
    }
}
