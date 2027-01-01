using System.Threading.Channels;
using Microsoft.Extensions.Hosting;
using T3Monitor.Models;
using T3Monitor.Services;
using T3Monitor.Sync;

namespace T3Monitor.Hub;

public sealed class LocalCollector(HubOptions options, SnapshotStore store, string root) : BackgroundService
{
    private readonly SettingsStore _settings = new(Path.GetFullPath(options.LocalClientConfigPath, root));
    private MonitorSettings _lastGood = new();
    private readonly Channel<bool> _pending = Channel.CreateBounded<bool>(1);
    public volatile bool Failed;

    public bool Capture()
    {
        _lastGood = _settings.TryLoad() ?? _lastGood;
        var reader = new T3StateReader(options.LocalUserDataDir ?? _lastGood.CustomT3UserDataDir);
        var settings = _lastGood.Clone();
        settings.SyncEnabled = true; // Keep offline-only dispositions out of shared source samples.
        var snap = reader.ReadSnapshot(settings);
        if (snap.ReadError != null || snap.EnvironmentId != options.LocalEnvironmentId) return false;
        return store.Collect(SnapshotProjection.Project(snap, options.LocalDisplayName)).Status == 200;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        WalWatcher? watcher = null;
        string? directory = null;
        using var timer = new System.Threading.Timer(_ => _pending.Writer.TryWrite(true), null,
            TimeSpan.Zero, TimeSpan.FromSeconds(10));
        try
        {
            await foreach (var signal in _pending.Reader.ReadAllAsync(stoppingToken))
            {
                try
                {
                    Failed = !Capture();
                    var path = new T3StateReader(options.LocalUserDataDir ?? _lastGood.CustomT3UserDataDir).UserDataDir;
                    if (path != directory)
                    {
                        watcher?.Dispose();
                        watcher = new WalWatcher(path, () => _pending.Writer.TryWrite(true));
                        watcher.Start();
                        directory = path;
                    }
                }
                catch (Exception) { Failed = true; } // Never log SQLite content, paths or credentials.
                await Task.Delay(350, stoppingToken);
            }
        }
        finally { watcher?.Dispose(); }
    }
}
