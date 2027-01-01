using System.Net;
using T3Monitor.Sync;

namespace T3Monitor.Hub;

public sealed class HubOptions
{
    public required string[] Listen { get; init; }
    public string? LocalEnvironmentId { get; init; }
    public string LocalDisplayName { get; init; } = SnapshotProjection.DisplayName(Environment.MachineName);
    public bool AllowWildcardListen { get; init; }
    public string LocalClientConfigPath { get; init; } = "../app/t3-monitor.config.json";
    public string? LocalUserDataDir { get; init; }
    public int StaleAfterSeconds { get; init; } = 30;

    public IPEndPoint[] Endpoints(bool test = false)
    {
        Protocol.Check(StaleAfterSeconds is >= 1 and <= 3600);
        Protocol.Check(LocalEnvironmentId is null || Protocol.Id(LocalEnvironmentId));
        return EndpointPolicy.Listen(Listen, AllowWildcardListen, test);
    }
}
