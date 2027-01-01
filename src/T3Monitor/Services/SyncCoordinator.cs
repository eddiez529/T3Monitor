using static T3Monitor.Services.UiText;
using System.Threading.Channels;
using T3Monitor.Models;
using T3Monitor.Sync;

namespace T3Monitor.Services;

// One loop owns all HTTP and revisions. A separate worker reads only committed local settings.
public sealed class SyncCoordinator : IDisposable
{
    private readonly CancellationTokenSource _stop = new();
    private readonly Channel<bool> _read = Channel.CreateBounded<bool>(1);
    private readonly Channel<bool> _network = Channel.CreateBounded<bool>(1);
    private readonly MonitorSettings _settings;
    private readonly T3StateReader _reader;
    private readonly string _tokenPath;
    private readonly Action<MonitorSnapshot?> _onLocal;
    private readonly Action<RemoteView?, string?> _onRemote;
    private (long Generation, MonitorSnapshot Sample)? _pending;
    private readonly object _gate = new();
    private long _generation;
    public int Conflicts { get; private set; }
    private int _pull = 1;
    private readonly WalWatcher? _watcher;
    private readonly System.Threading.Timer _periodic;
    private readonly Task _workers;
    private int _ticks;
    public volatile bool Preview;

    public async Task<string> SubmitAsync(string id, DispositionRequest request, long revision)
    {
        if (Preview || _stop.IsCancellationRequested) return L("NotSubmitted");
        try
        {
            using var client = new SyncClient(_settings.HubUrl, _tokenPath, _settings.AllowInsecureHttp);
            var state = await client.ChangeAsync(id, request, revision, _stop.Token).ConfigureAwait(false);
            RequestPull();
            return state == null ? L("Conflict") : L("Submitted");
        }
        catch (Exception)
        {
            RequestPull();
            return L("UnknownReceipt");
        }
    }

    public SyncCoordinator(MonitorSettings settings, string tokenPath, Action<MonitorSnapshot?> onLocal,
        Action<RemoteView?, string?> onRemote)
    {
        _settings = settings.Clone();
        _reader = new(_settings.CustomT3UserDataDir);
        _tokenPath = tokenPath;
        _onLocal = onLocal;
        _onRemote = onRemote;
        if (settings.LocalReadEnabled)
        {
            _watcher = new WalWatcher(_reader.UserDataDir, RequestRead);
            _watcher.Start();
        }
        _workers = Task.WhenAll(Task.Run(() => ReadLoop(_stop.Token)), Task.Run(() => NetworkLoop(_stop.Token)));
        _periodic = new(_ =>
        {
            if (Interlocked.Increment(ref _ticks) % 2 == 0) RequestRead();
            RequestPull();
        }, null, TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(5));
        Refresh();
    }

    public void Refresh() { RequestPull(); RequestRead(); }
    private void RequestRead() { if (_settings.LocalReadEnabled) _read.Writer.TryWrite(true); }
    private void RequestPull() { Interlocked.Exchange(ref _pull, 1); _network.Writer.TryWrite(true); }

    private async Task ReadLoop(CancellationToken stop)
    {
        await foreach (var signal in _read.Reader.ReadAllAsync(stop))
        {
            var generation = Interlocked.Read(ref _generation);
            var snapshot = _reader.ReadSnapshot(_settings);
            stop.ThrowIfCancellationRequested();
            _onLocal(snapshot.ReadError == null ? snapshot : null);
            if (_settings.PublishLocalSnapshot)
            {
                lock (_gate) _pending = snapshot.ReadError == null ? (generation, snapshot) : null;
                _network.Writer.TryWrite(true);
            }
            await Task.Delay(350, stop);
        }
    }

    private async Task NetworkLoop(CancellationToken stop)
    {
        SyncClient? client = null;
        HubPage? page = null;
        var revisions = new Dictionary<string, long>(StringComparer.Ordinal);
        try
        {
            await foreach (var signal in _network.Reader.ReadAllAsync(stop))
            {
                try
                {
                    client ??= new SyncClient(_settings.HubUrl, _tokenPath, _settings.AllowInsecureHttp);
                    if (Interlocked.Exchange(ref _pull, 0) == 1 || page == null)
                    {
                        page = await client.GetAsync(stop);
                        revisions = page.Environments.ToDictionary(e => e.Snapshot.EnvironmentId, e => e.Revision);
                        _onRemote(new RemoteView(page, TimeProvider.System.GetTimestamp()), null);
                    }

                    MonitorSnapshot? next;
                    lock (_gate)
                    {
                        next = _pending is { } queued && queued.Generation == _generation ? queued.Sample : null;
                        _pending = null;
                    }
                    // This worker reads only its committed clone. Preview samples are
                    // rendered by MainWindow and never enter this channel.
                    if (next is null) continue;
                    var snapshot = SnapshotProjection.Project(next, _settings.EnvironmentDisplayName);
                    var receipt = await client.PutAsync(snapshot, revisions.GetValueOrDefault(snapshot.EnvironmentId), stop);
                    if (receipt is null)
                    {
                        Conflicts++;
                        // Discard every pre-conflict sample. Never replay an old body with a new revision.
                        page = await client.GetAsync(stop);
                        revisions = page.Environments.ToDictionary(e => e.Snapshot.EnvironmentId, e => e.Revision);
                        _onRemote(new RemoteView(page, TimeProvider.System.GetTimestamp()), null);
                        lock (_gate) { _pending = null; Interlocked.Increment(ref _generation); }
                        await Task.Delay(500, stop);
                        RequestRead();
                    }
                    else revisions[receipt.EnvironmentId] = receipt.Revision;
                }
                catch (Exception error) when (!stop.IsCancellationRequested)
                {
                    client?.Dispose();
                    client = null;
                    page = null;
                    lock (_gate) { _pending = null; Interlocked.Increment(ref _generation); }
                    _onRemote(null,error is System.Net.Http.HttpRequestException {StatusCode:System.Net.HttpStatusCode.NotFound or System.Net.HttpStatusCode.UpgradeRequired}
                        ? "Upgrade" : "SyncError");
                    await Task.Delay(1500, stop);
                }
            }
        }
        finally { client?.Dispose(); }
    }

    public void Dispose()
    {
        _periodic.Dispose();
        _watcher?.Dispose();
        _stop.Cancel();
        _ = _workers.ContinueWith(t => { _ = t.Exception; _stop.Dispose(); }, TaskScheduler.Default);
    }
}
