using System.IO;

namespace T3Monitor.Services;

/// <summary>
/// Watches statev2.sqlite-wal & statev2.sqlite with low-overhead polling + FileSystemWatcher debounce
/// so snapshot refreshes run only when the database actually changes (plus a gentle periodic heartbeat).
/// </summary>
public sealed class WalWatcher : IDisposable
{
    public string UserDataDir => _userDataDir;
    private readonly string _userDataDir;
    private readonly string _dbPath;
    private readonly string _walPath;
    private readonly Action _onChanged;

    private FileSystemWatcher? _fsw;
    private System.Threading.Timer? _debounceTimer;
    private System.Threading.Timer? _heartbeatTimer;

    private long _lastWalLength = -1;
    private long _lastWalWriteTicks = -1;
    private long _lastDbWriteTicks = -1;
    private int _disposed;

    public WalWatcher(string userDataDir, Action onChanged)
    {
        _userDataDir = userDataDir;
        _dbPath = Path.Combine(userDataDir, "statev2.sqlite");
        _walPath = Path.Combine(userDataDir, "statev2.sqlite-wal");
        _onChanged = onChanged;
    }

    public void Start()
    {
        T3StateReader.BeforeDataAccess?.Invoke(_userDataDir);
        CaptureFileFingerprint();

        if (Directory.Exists(_userDataDir))
        {
            try
            {
                _fsw = new FileSystemWatcher(_userDataDir)
                {
                    Filter = "statev2.sqlite*",
                    NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.Size | NotifyFilters.FileName,
                    EnableRaisingEvents = true
                };
                _fsw.Changed += OnFsEvent;
                _fsw.Created += OnFsEvent;
                _fsw.Renamed += OnFsEvent;
            }
            catch
            {
                // Heartbeat timer still guarantees refresh if FSW fails
            }
        }

        _debounceTimer = new System.Threading.Timer(_ => FireChanged(), null, Timeout.Infinite, Timeout.Infinite);
        // Check WAL file size/mtime every 2 seconds (Windows FSW sometimes misses SQLite memory-mapped WAL writes!)
        _heartbeatTimer = new System.Threading.Timer(_ => CheckFingerprint(), null, TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(2));
    }

    public void TriggerNow()
    {
        CaptureFileFingerprint();
        FireChanged();
    }

    private void OnFsEvent(object sender, FileSystemEventArgs e)
    {
        if (Volatile.Read(ref _disposed) != 0) return;
        try { _debounceTimer?.Change(350, Timeout.Infinite); }
        catch (ObjectDisposedException) when (Volatile.Read(ref _disposed) != 0) { }
    }

    private void CheckFingerprint()
    {
        if (Volatile.Read(ref _disposed) != 0) return;
        if (HasFingerprintChanged())
        {
            FireChanged();
        }
    }

    private bool HasFingerprintChanged()
    {
        var (walLen, walTicks, dbTicks) = ReadFingerprint();
        if (walLen != _lastWalLength || walTicks != _lastWalWriteTicks || dbTicks != _lastDbWriteTicks)
        {
            _lastWalLength = walLen;
            _lastWalWriteTicks = walTicks;
            _lastDbWriteTicks = dbTicks;
            return true;
        }
        return false;
    }

    private void CaptureFileFingerprint()
    {
        var (walLen, walTicks, dbTicks) = ReadFingerprint();
        _lastWalLength = walLen;
        _lastWalWriteTicks = walTicks;
        _lastDbWriteTicks = dbTicks;
    }

    private (long WalLen, long WalTicks, long DbTicks) ReadFingerprint()
    {
        long walLen = 0, walTicks = 0, dbTicks = 0;
        try
        {
            var wi = new FileInfo(_walPath);
            if (wi.Exists)
            {
                walLen = wi.Length;
                walTicks = wi.LastWriteTimeUtc.Ticks;
            }
        }
        catch { }

        try
        {
            var di = new FileInfo(_dbPath);
            if (di.Exists)
            {
                dbTicks = di.LastWriteTimeUtc.Ticks;
            }
        }
        catch { }

        return (walLen, walTicks, dbTicks);
    }

    private void FireChanged()
    {
        if (Volatile.Read(ref _disposed) != 0) return;
        try
        {
            _onChanged();
        }
        catch { }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _fsw?.Dispose();
        _debounceTimer?.Dispose();
        _heartbeatTimer?.Dispose();
    }
}
