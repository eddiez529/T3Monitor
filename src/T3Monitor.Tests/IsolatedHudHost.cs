using System.Collections.Concurrent;
using System.IO;
using System.Windows.Threading;
using T3Monitor.Services;
using Application = System.Windows.Application;

internal static class IsolatedHudHost
{
    private static readonly ConcurrentDictionary<string,int> Accesses = new(StringComparer.OrdinalIgnoreCase);
    private static int _outside;

    public static void RestrictTo(params string[] roots)
    {
        var allowed = roots.Select(path => Path.TrimEndingDirectorySeparator(Path.GetFullPath(path))).ToArray();
        T3StateReader.BeforeDataAccess = path =>
        {
            var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
            if (!allowed.Any(root => full.Equals(root,StringComparison.OrdinalIgnoreCase) ||
                full.StartsWith(root + Path.DirectorySeparatorChar,StringComparison.OrdinalIgnoreCase)))
            {
                Interlocked.Increment(ref _outside);
                throw new InvalidOperationException("Data access outside the synthetic test roots");
            }
            Accesses.AddOrUpdate(full,1,(_,n) => n+1);
        };
    }

    public static void Start(Action<bool,string> check)
    {
        var app = new Application { ShutdownMode = System.Windows.ShutdownMode.OnExplicitShutdown };
        app.Resources.MergedDictionaries.Add(new System.Windows.ResourceDictionary
        {
            Source = new Uri("/T3Monitor;component/HudStyles.xaml",UriKind.Relative)
        });
        // Drain queued Startup work before constructing even an offscreen window.
        var frame = new DispatcherFrame();
        app.Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, new Action(() => frame.Continue=false));
        Dispatcher.PushFrame(frame);
        check(app.GetType()==typeof(Application) && app.Windows.Count==0 && app.MainWindow==null &&
              app.TryFindResource("TinyActionButton") is System.Windows.Style &&
              !File.Exists(Path.Combine(AppContext.BaseDirectory,"t3-monitor.config.json")),
              $"R1-1 PushFrame host={app.GetType().FullName}, implicit windows={app.Windows.Count}, no production startup or config");
    }

    public static void VerifyAccess(Action<bool,string> check)
    {
        check(Accesses.Count > 0 && Volatile.Read(ref _outside)==0,
            $"R1-1 synthetic data only: directories={Accesses.Count}, reads/watch starts={Accesses.Values.Sum()}, outside={_outside}");
    }
}
