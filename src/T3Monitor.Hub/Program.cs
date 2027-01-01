using T3Monitor.Sync;
using T3Monitor.Hub;

var root = AppContext.BaseDirectory;
using var mutex = new Mutex(false, OperatingSystem.IsWindows() ? @"Global\T3Monitor_SyncHub_v1" : "T3Monitor_SyncHub_v1",
    out var first);
if (!first) return 2;
try
{
    var options = Protocol.Decode<HubOptions>(File.ReadAllBytes(Path.Combine(root, "hub.config.json")));
    await using var hub = HubEndpoints.Create(options, root, TimeProvider.System);
    await hub.RunAsync();
    return 0;
}
catch (Exception) { return 1; }
