using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using T3Monitor.Hub;
using T3Monitor.Models;
using T3Monitor.Services;
using T3Monitor.Sync;

var root = Path.Combine(Path.GetTempPath(), "t3-sync-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(root);
IsolatedHudHost.RestrictTo(root);
int passed = 0, failed = 0;
void Check(bool ok, string name)
{
    if (ok) passed++; else failed++;
    Console.WriteLine($"[{(ok ? "PASS" : "FAIL")}] {name}");
}
bool Rejected(Action action)
{
    try { action(); return false; }
    catch (Exception ex) when (ex is InvalidDataException or JsonException or ArgumentException) { return true; }
}
var token = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
var tokenPath = Path.Combine(root, "sync.token");
var cache = Path.Combine(root, "hub-cache.json");
var config = Path.Combine(root, "hud.json");
var db = Path.Combine(root, "office");
var home = Path.Combine(root, "home");
var now = DateTimeOffset.UtcNow;
var options = new HubOptions { Listen = ["127.0.0.1:0"], LocalEnvironmentId = "office",
    LocalDisplayName = "Node A", LocalClientConfigPath = config, LocalUserDataDir = db };
var clock = new TestClock(now);
var sample = new WireThread("t1","普通线程标题 · 验证足够显示空间", ThreadRole.Normal, false, "Astra H",
    ExecutionState.Working, 120000, 1000, [new(AttentionKind.Approval, AttentionSeverity.Blocked, 1000)],
    [new("app_owned","Neon",5000)],1);
var data = new WireSnapshot(2,"home","Node B",now.AddHours(12),
    [new("p1","Sample Project", "Team",1,false,[sample])]);
var settings = new MonitorSettings { WorkCharterModeEnabled = true, UiLanguage = "zh-CN", SyncEnabled = true, EnvironmentDisplayName = "Node A" };
var local = new WireSnapshot(2,"office","Node A",now.AddHours(-12),data.Projects);
HubPage Page(long ms) => new(2,now,30,[new(now,1,local),new(now.AddMilliseconds(-ms),1,data)]);
MonitorSnapshot Merge(long ms) => SnapshotAggregator.Merge(null,new RemoteView(Page(ms),clock.GetTimestamp()),settings,clock);
try
{
    EndpointTests.Run(Check);
    await CompatibilityTests.Run(Check,root,token);
    await ProjectionTests.Run(Check,root,token);
    Fixture.Create(db, "office");
    Fixture.Create(home, "home");
    SyncTokenStore.Save(tokenPath, token);
    Phase4Tests.Classification(Check,root);
    await R9Tests.Run(Check, root, token);
    var source = new T3StateReader(db).ReadSnapshot(settings);
    var projected = SnapshotProjection.Project(source, "Node A");
    var wire = JsonSerializer.Serialize(projected, Protocol.Json);
    string ProjectIdAlias(string id)
    {
        var project = source.Projects.Single();
        var input = source with { Projects = [project with { VisibleThreads = [project.VisibleThreads.Single() with {ThreadId=id}] }] };
        return SnapshotProjection.Project(input,"Node A").Projects.Single().Threads.Single().ThreadId;
    }
    var longId = "thread:delegated-task:" + new string('x',80);
    var alias = ProjectIdAlias(longId);
    Check(alias.StartsWith("opaque:") && alias.Length == 47 && alias == ProjectIdAlias(longId)
        && alias != ProjectIdAlias(longId+"2") && alias != ProjectIdAlias(alias)
        && ProjectIdAlias("t1") == "t1", "EG-03 sensitive-looking delegated ID stable/distinct, raw ID excluded, ordinary t1 retained");
    Check(source.AllActiveTopLevelThreads.Single().LastMessageExcerpt == "PRIVATE-MESSAGE"
        && !wire.Contains("PRIVATE") && !wire.Contains("Origin") && !wire.Contains("Detail") && !wire.Contains("Message"),
        "EG-03 SQLite projection excludes message, origin, error, path");
    Check(SnapshotProjection.Sensitive("Bearer " + token) && SnapshotProjection.Sensitive("token=hidden"),
        "EG-07 token-shaped title redaction");
    // Compare projected titles, actual request bytes, receiver validation and persisted records.
    string[] normal = ["A/O/R 协同", "Slim/Peek/Detail 切换", "2026/12/28 复盘", "Team/Direct 对比",
        "v1/v2 升级", "HTTP/HTTPS 检查", "研发/交付/验收"];
    string[] paths = [@"C:\demo\src\example.cs", "D:/demo/file", @"\\host\share\private",
        "/home/" + "demo/src/example.cs", "/etc/passwd", "/var/lib/app", "/opt/bin", "/srv/site", "/mnt/d",
        "/Users/demo", "/tmp/file", "/root/key", "/usr/bin", "/run/app", "~/.ssh/config",
        "/custom-zone/reports/a.txt", "/工作区/开发/项目", "/other/.env"];
    WireSnapshot WithTitle(string title)
    {
        var p = source.Projects.Single();
        return SnapshotProjection.Project(source with { EnvironmentId = "paths",
            Projects = [p with { Title = title, VisibleThreads = [p.VisibleThreads.Single() with { Title = title }] }] }, "Node B");
    }
    foreach (var title in normal)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(WithTitle(title), Protocol.Json);
        var row = Protocol.Validate(Protocol.Decode<WireSnapshot>(bytes)).Projects.Single();
        Check(row.Title == title && row.Threads.Single().Title == title, $"EG-01 preserved {title}");
    }
    var boundaryDir = Path.Combine(root,"boundaries");
    Directory.CreateDirectory(boundaryDir);
    SyncTokenStore.Save(Path.Combine(boundaryDir,"sync.token"),token);
    var noDb = new HubOptions { Listen=["127.0.0.1:0"], LocalEnvironmentId="office",
        LocalUserDataDir=Path.Combine(boundaryDir,"missing"), LocalClientConfigPath="absent.json" };
    HubPage noSamples, knownZero;
    await using (var boundaryHub = HubEndpoints.Create(noDb,boundaryDir,TimeProvider.System,true))
    {
        await boundaryHub.StartAsync();
        var boundaryUrl = boundaryHub.Urls.Single();
        using var sender = new SyncClient(boundaryUrl,tokenPath);
        using var direct = new HttpClient(new HttpClientHandler {UseProxy=false}) { BaseAddress = new Uri(boundaryUrl) };
        direct.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer",token);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (true)
        {
            using var health = JsonDocument.Parse(await direct.GetStringAsync("/api/v2/health",deadline.Token));
            if (health.RootElement.GetProperty("status").GetString() == "degraded") break;
            await Task.Delay(50,deadline.Token);
        }
        noSamples = await sender.GetAsync(default);
        Check(noSamples.Environments.Length == 0, "EG-06/08 failed first collection, GET environments=[]");
        await sender.PutAsync(data with {Projects=[]},0,default);
        knownZero = await sender.GetAsync(default);
        Check(knownZero.Environments is [{Snapshot.Projects.Length:0}], "EG-06/08 valid empty sample via PUT -> GET");
        long revision = 0;
        foreach (var path in paths)
        {
            var title = "整理 " + path;
            var safe = WithTitle(title);
            var bytes = JsonSerializer.SerializeToUtf8Bytes(safe,Protocol.Json);
            var decoded = Protocol.Decode<WireSnapshot>(bytes).Projects.Single();
            var clear = data with {EnvironmentId="paths",
                Projects=[data.Projects.Single() with {Threads=[sample with {Title=title}]}]};
            using var req = new HttpRequestMessage(HttpMethod.Put,"/api/v2/environments/paths/snapshot")
            {
                Content = new ByteArrayContent(JsonSerializer.SerializeToUtf8Bytes(clear,Protocol.Json))
            };
            req.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
            if (revision == 0) req.Headers.IfNoneMatch.Add(EntityTagHeaderValue.Any);
            else req.Headers.IfMatch.Add(new EntityTagHeaderValue($"\"{revision}\""));
            using var denied = await direct.SendAsync(req);
            var receipt = await sender.PutAsync(safe,revision,default);
            var cacheBytes = File.ReadAllBytes(Path.Combine(boundaryDir,"hub-cache.json"));
            var cachedProject = Protocol.Validate(Protocol.Decode<HubPage>(cacheBytes)).Environments
                .Single(e => e.Snapshot.EnvironmentId=="paths").Snapshot.Projects.Single();
            var needle = JsonSerializer.SerializeToUtf8Bytes(path,Protocol.Json)[1..^1];
            revision++;
            Check(decoded.Title == "[redacted]" && decoded.Threads.Single().Title == "[redacted]"
                && denied.StatusCode == HttpStatusCode.BadRequest && receipt?.Revision == revision
                && bytes.AsSpan().IndexOf(needle) < 0 && cacheBytes.AsSpan().IndexOf(needle) < 0
                && cachedProject.Title == "[redacted]" && cachedProject.Threads.Single().Title == "[redacted]",
                $"EG-01 path case {revision}: projected and cached redacted, raw PUT {(int)denied.StatusCode}");
        }
        Check(SnapshotProjection.Sensitive("整理/home/example") && SnapshotProjection.Sensitive("配置（/custom/a）")
            && SnapshotProjection.Sensitive("路径=~/dir"),"EG-01 punctuation, attached known root and home shorthand");
        await Phase4Tests.Actions(Check,boundaryUrl,tokenPath,boundaryDir,source,token);
        await boundaryHub.StopAsync();
    }
    var store = new SettingsStore(config);
    File.WriteAllText(config,"""{"CollapsedWidth":540,"ExpandedWidth":580,"ThreadRoles":{"t1":"Reviewer"}}""");
    var upgraded = store.Load();
    Check(upgraded.ConfigVersion == 4 && upgraded.CollapsedWidth == 900 && upgraded.ExpandedWidth == 900 &&
        upgraded.ThreadRoles["t1"] == ThreadRole.Reviewer && !upgraded.SyncEnabled, "EG-05 v1 defaults migrate to v4 900/900, R retained, sync off");
    upgraded.CollapsedWidth = 540;
    upgraded.ExpandedWidth = 580;
    upgraded.HubUrl = "https://example.org";
    upgraded.SyncEnabled = true;
    upgraded.ProjectModes["p1"] = "Team+A";
    upgraded.ManualActionPins["t1"] = new ManualPinEntry { MessageId = "m1" };
    store.Save(upgraded);
    Check(store.Load() is { ConfigVersion:4, CollapsedWidth:540, ExpandedWidth:580, SyncEnabled:true }
        && !File.ReadAllText(config).Contains(token), "EG-05 v2 custom 540/580 unchanged, no secret");
    if (args is ["--legacy-probe", var probe])
    {
        var copy = Path.Combine(root, "legacy.json");
        var legacyCopy = upgraded.Clone();
        legacyCopy.ConfigVersion = 2;
        File.WriteAllText(copy, JsonSerializer.Serialize(legacyCopy));
        var start = new System.Diagnostics.ProcessStartInfo(probe)
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true
        };
        start.ArgumentList.Add(copy);
        using var child = System.Diagnostics.Process.Start(start)!;
        if (!child.WaitForExit(10000)) throw new TimeoutException("Legacy probe");
        var output = child.StandardOutput.ReadToEnd().ReplaceLineEndings(" ").Trim();
        Check(child.ExitCode == 42 && output.Contains("blocked=1") && output.Contains("cards=1, banner=Collapsed"),
            $"EG-04 old P2 expected rejection exit={child.ExitCode}: {output}");
        var rolled = new SettingsStore(copy).Load();
        Check(rolled.ConfigVersion == 4 && !rolled.SyncEnabled && rolled.ThreadRoles["t1"] == ThreadRole.Reviewer
            && rolled.CollapsedWidth == 540 && rolled.ExpandedWidth == 580,
            "EG-05 v2 rollback copy -> old read/save -> v4 reload, v2 mappings retained, sync disabled");
    }
    var privateStore = new SnapshotStore(Path.Combine(root,"local.json"),options,clock);
    var collector = new LocalCollector(options, privateStore, root);
    var before = File.ReadAllBytes(config);
    Check(collector.Capture() && File.ReadAllBytes(config).SequenceEqual(before)
        && privateStore.Read().Environments.Single().Snapshot.Projects.Single() is
            { IsReviewOnlyProgress:true, CharterMode:"Team+A", Threads:[{ IsRoleConfirmed:true, Role:ThreadRole.Reviewer,
                Attention:[{ Kind:AttentionKind.ManualPinned }] }] }, "EG-02 read-only R, mode, manual pin applied");
    File.WriteAllText(config,"{");
    Check(collector.Capture() && privateStore.Read().Environments.Single().Snapshot.Projects[0].IsReviewOnlyProgress
        && File.ReadAllText(config) == "{", "EG-02 broken HUD config retains last good without rewrite");
    File.Delete(config);
    Check(collector.Capture() && !File.Exists(config) && privateStore.Read().Environments.Single().Snapshot.Projects[0].IsReviewOnlyProgress,
        "EG-02 missing HUD config retains last good");
    upgraded.ThreadRoles["t1"] = ThreadRole.Direct;
    upgraded.ManualActionPins.Clear();
    store.Save(upgraded);
    Check(collector.Capture() && privateStore.Read().Environments.Single().Snapshot.Projects[0].Threads[0] is
        { Role:ThreadRole.Direct, Attention.Length:0 }, "EG-02 next capture reloads saved D / unpin");
    upgraded.ThreadRoles["t1"] = ThreadRole.Reviewer;
    store.Save(upgraded);
    var ignoredDir = Path.Combine(root,"ignored");
    Fixture.Create(ignoredDir,"office");
    Fixture.Complete(ignoredDir);
    Phase4Tests.SetText(ignoredDir,"请确认是否继续。\n[待确认]");
    var ignoredConfig = Path.Combine(root,"ignore.json");
    var ignoredOptions = new HubOptions { Listen = ["127.0.0.1:0"], LocalEnvironmentId = "office",
        LocalClientConfigPath = ignoredConfig, LocalUserDataDir = ignoredDir };
    var ignoreCollector = new LocalCollector(ignoredOptions,privateStore,root);
    var ignoreSettings = new MonitorSettings { WorkCharterModeEnabled = true, UiLanguage = "zh-CN" };
    var hasUnread = ignoreCollector.Capture() && privateStore.Read().Environments.Single().Snapshot
        .Projects[0].Threads[0].Attention.Single().Kind == AttentionKind.PendingConfirm;
    ignoreSettings.IgnoredByMessageId["t1"] = "m1";
    new SettingsStore(ignoredConfig).Save(ignoreSettings);
    Check(hasUnread && ignoreCollector.Capture() && privateStore.Read().Environments.Single()
        .Snapshot.Projects[0].Threads[0].Attention.Length == 0, "EG-02 read-only ignore reload: unread 1 -> 0");
    var page = Merge(10000);
    Check(Rejected(() => SnapshotProjection.Project(page, "remote")), "EG-02 prevent re-publishing merged snapshots");
    Check(Rejected(() => Protocol.Validate(data with { EnvironmentId = token })), "EG-07 reject credential-shaped ID");
    Check(page.Projects.Count == 2 && page.Summary is { WorkingCount:2, BlockedCount:2, ActiveProjectCount:2, ActiveSubagentCount:2 }
        && page.Projects.Select(p => p.Source!.Id).Distinct().Count() == 2, "EG-03/06 ±12h, 10 s, same p1/t1 twice, working=2 blocked=2 sub=2");
    var order = new ProjectOrderStabilizer();
    order.Apply(page,false);
    var backup = order.CaptureState();
    var promoted = order.Apply(page with { Projects = page.Projects.Select(p => p.Source!.Id == "office" ?
        p with { Bucket = ProjectBucket.Standby } : p).ToArray() },false);
    Check(backup.StableOrder.Count == 2 && promoted.Projects[0].Source!.Id == "home", "EG-03 composite stable keys, home alone promoted");
    order.RestoreState(backup);
    Check(order.CaptureState().StableOrder.SequenceEqual(backup.StableOrder), "EG-03 ordered key rollback");
    var zero = data with { Projects = [data.Projects[0] with { Threads = [sample with {ElapsedMs = 0}] }] };
    var unknown = zero with { Projects = [zero.Projects[0] with { Threads = [sample with {ElapsedMs = null}] }] };
    ThreadItem TimeRow(WireSnapshot payload) => SnapshotAggregator.Merge(null,
        new RemoteView(new HubPage(2,now,30,[new(now,1,payload)]),clock.GetTimestamp()),settings,clock)
        .Projects.Single().VisibleThreads.Single();
    Check(TimeRow(zero).ExecutionStartedAt == now && TimeRow(unknown).ExecutionStartedAt == null,
        "EG-06 zero ms differs from missing start");
    var edge = Merge(30000);
    var expired = Merge(30001);
    var frozen = expired.Projects.Single(p => p.Source!.Offline).VisibleThreads.Single();
    Check(edge.Summary.WorkingCount == 2 && expired.Summary is { WorkingCount:1, BlockedCount:1, ActiveSubagentCount:1,
        ActiveProjectCount:1, ActiveThreadCount:1, StandbyCount:0 } && frozen is
        { ExecutionState:ExecutionState.Stopped, HasAttention:false, ActiveSubagents.Count:0, ExecutionStartedAt:null }
        && frozen.FrozenElapsed == TimeSpan.FromSeconds(120), "EG-06 30000/30001 ms => 2/1 live, frozen 120 s, old alerts excluded");
    var view = new RemoteView(Page(10000),clock.GetTimestamp());
    clock.Ms += 20001;
    Check(SnapshotAggregator.Merge(null,view,settings,clock).Summary.WorkingCount == 1, "EG-06 disconnected +20001 ms expires remote by monotonic time");
    settings.ShowOfflineEnvironments = false;
    Check(Merge(30001).Projects.Count == 1, "EG-06 hide offline leaves one project");
    settings.ShowOfflineEnvironments = true;
    Check(SnapshotAggregator.Merge(source,new RemoteView(Page(5),clock.GetTimestamp()),settings,clock).Projects.Count == 2,
        "EG-03 own environment deduplicated");
    Check(Rejected(() => Protocol.Validate(data with { Projects = [data.Projects[0],data.Projects[0]] }))
        && Rejected(() => Protocol.Validate(data with { Projects = [data.Projects[0] with { Threads = [sample,sample] }] })),
        "EG-04 duplicate local project/thread IDs rejected");
    Check(Rejected(() => Protocol.Decode<WireSnapshot>("{}"u8)) &&
        Rejected(() => Protocol.Decode<WireSnapshot>(Encoding.UTF8.GetBytes(wire.Insert(1,"\"token\":\"x\",")))) &&
        Rejected(() => Protocol.Decode<WireSnapshot>(Encoding.UTF8.GetBytes(wire.Insert(1,"\"protocolVersion\":1,")))),
        "EG-04 missing, unknown, duplicate fields rejected");
    foreach (var bad in new[] {"0.0.0.0:23456","*:23456","[::]:23456","127.0.0.1:0","localhost:23456"})
        Check(Rejected(() => new HubOptions { Listen=[bad] }.Endpoints()), "EG-07 production rejects " + bad);
    Check(new HubOptions { Listen=["127.0.0.2:23456","127.0.0.1:23456"] }.Endpoints().Length == 2,
        "EG-07 production accepts two explicit endpoints");
    Check(Rejected(() => SyncClient.Endpoint("http://example.com:23456")), "EG-07 refuse arbitrary token destination");
    var invalidDir = Path.Combine(root,"missing");
    var unwritable = new SnapshotStore(Path.Combine(invalidDir,"x"),options,clock);
    Check(unwritable.Put(data,0).Status == 503 && unwritable.Read().Environments.Length == 0, "EG-07 persist failure 503, no phantom write");

    await using (var hub = HubEndpoints.Create(options,root,TimeProvider.System,true))
    {
        await hub.StartAsync();
        var url = hub.Urls.Single();
        Check(url.StartsWith("http://127.0.0.1:") && new Uri(url).Port > 0,"EG-07 Kestrel bound only dynamic loopback");
        using var http = new HttpClient(new HttpClientHandler { UseProxy = false }) { BaseAddress = new Uri(url) };
        var bytes = JsonSerializer.SerializeToUtf8Bytes(data,Protocol.Json);
        const string put = "/api/v2/environments/home/snapshot";
        async Task<(int Code,byte[] Body)> Send(string path, string? bearer, byte[]? body = null, bool chunked = false)
        {
            using var request = new HttpRequestMessage(body == null ? HttpMethod.Get : HttpMethod.Put,path);
            if (bearer != null) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer",bearer);
            if (body != null)
            {
                request.Content = new ByteArrayContent(body);
                request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
                request.Headers.IfNoneMatch.Add(EntityTagHeaderValue.Any);
                if (chunked) request.Headers.TransferEncodingChunked = true;
            }
            using var response = await http.SendAsync(request);
            return ((int)response.StatusCode,await response.Content.ReadAsByteArrayAsync());
        }
        foreach (var path in new[]{"/api/v2/health",Protocol.ListPath,put})
        {
            foreach (var credential in new string?[]{null,new string('0',64)})
            {
                var denied = await Send(path,credential,path == put ? bytes : null);
                Check(denied is (401,{Length:0}), $"EG-07 {path} {(credential == null ? "missing" : "wrong")} => {denied.Code}, {denied.Body.Length} B");
            }
        }
        Check((await Send("/api/v2/health",token)).Code == 200, "EG-07 authenticated health 200");
        Check((await Send(put,token,JsonSerializer.SerializeToUtf8Bytes(data with {ProtocolVersion=1},Protocol.Json))).Code == 400
            && (await Send(put,token,"{"u8.ToArray())).Code == 400, "EG-04/05 version 1 and invalid JSON => 400");
        Check((await Send(put,token,JsonSerializer.SerializeToUtf8Bytes(local,Protocol.Json))).Code == 400,
            "EG-02 path/body mismatch 400");
        Check((await Send(put.Replace("home","office"),token,JsonSerializer.SerializeToUtf8Bytes(local,Protocol.Json))).Code == 403,
            "EG-02 reserved local environment 403");
        var padded = bytes.Concat(Enumerable.Repeat((byte)32,Protocol.MaxBytes - bytes.Length)).ToArray();
        var tooBig = padded.Append((byte)32).ToArray();
        Check((await Send(put,token,tooBig)).Code == 413,"EG-07 524289 B fixed => 413");
        Check((await Send(put,token,tooBig,true)).Code == 413,"EG-07 524289 B chunked => 413");
        Check((await Send(put,token,padded)).Code == 200,"EG-07 exactly 524288 B => 200");
        using var client = new SyncClient(url,tokenPath);
        async Task<HubPage> WaitFor(Func<HubPage,bool> condition, int seconds = 6)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(seconds));
            while (true)
            {
                var current = await client.GetAsync(timeout.Token);
                if (condition(current)) return current;
                await Task.Delay(75,timeout.Token);
            }
        }
        var first = await WaitFor(p => p.Environments.Length == 2);
        var live = SnapshotAggregator.Merge(null,new RemoteView(first,TimeProvider.System.GetTimestamp()),settings,TimeProvider.System);
        Check(live.Projects.Single(p => p.Source!.Id == "office") is { IsReviewOnlyProgress:true, HeadlineLabel:"R 复审中" },
            "EG-08 real WAL -> hosted collector -> HTTP GET -> R 复审中");
        var officeRow = first.Environments.Single(e => e.Snapshot.EnvironmentId=="office").Snapshot.Projects[0].Threads[0];
        var mark = new DispositionRequest(2,officeRow.ThreadId,officeRow.MessageFingerprint!,"pin");
        var pinned = await client.ChangeAsync("office",mark,0,default);
        var refreshed = await client.GetAsync(default);
        var merged = SnapshotAggregator.Merge(source,new RemoteView(refreshed,TimeProvider.System.GetTimestamp()),settings,TimeProvider.System);
        Check(pinned?.Revision==1 && merged.Projects.Single(p=>p.Source!.Remote==false).VisibleThreads.Single().IsManualActionPinned,
            "P4 EG-02 local direct applies remote pin on reserved collector environment");
        var races = await Task.WhenAll(client.PutAsync(data,1,default),client.PutAsync(data,1,default));
        Check(races.Count(x => x?.Revision == 2) == 1 && races.Count(x => x == null) == 1,
            "EG-07 two concurrent If-Match 1 => one revision 2, one 409");
        Check(await client.PutAsync(data,1,default) == null,"EG-07 late revision 1 rejected");
        settings.HubUrl = url;
        settings.CustomT3UserDataDir = home;
        settings.PublishLocalSnapshot = true;
        settings.EnvironmentDisplayName = "Node B";
        long Revision(HubPage p) => p.Environments.Single(x => x.Snapshot.EnvironmentId == "home").Revision;
        using (var cold = new SyncCoordinator(settings,tokenPath,_=>{},(_,_)=>{}))
        {
            var updated = await WaitFor(p => Revision(p) >= 3);
            Check(Revision(updated) == 3 && cold.Conflicts == 0,"EG-07 cold startup GET revision 2 -> PUT 3, zero conflicts");
        }
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using (var restarted = new SyncCoordinator(settings,tokenPath,_=>{},(p,_) =>
        {
            if (p != null && gate.TrySetResult()) release.Task.Wait(TimeSpan.FromSeconds(4));
        }))
        {
            await gate.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var external = await client.PutAsync(data,3,default);
            release.TrySetResult();
            var recovered = await WaitFor(p => Revision(p) >= 5);
            Check(external?.Revision == 4 && Revision(recovered) == 5 && restarted.Conflicts == 1,
                "EG-07 restarted client GET 3 -> concurrent PUT 4 -> 409 -> GET -> fresh PUT 5");
            Fixture.Change(home);
            await WaitFor(p => p.Environments.Any(x => x.Snapshot.EnvironmentId == "home" &&
                x.Snapshot.Projects[0].Threads[0].Title == "更新后的标题"));
            Check(true,"EG-08 WAL change via watcher -> published new title");
        }
        var userSettings = settings.Clone();
        userSettings.CustomT3UserDataDir = invalidDir;
        userSettings.PublishLocalSnapshot = false;
        var history = data with { Projects=[data.Projects[0] with { Threads=[sample,
            sample with {ThreadId="t2", ExecutionState=ExecutionState.Stopped, ElapsedMs=null, Subagents=[],
                BackgroundTaskCount=0, Attention=[new(AttentionKind.ManualPinned,AttentionSeverity.NeedsAction,1000)] }] }] };
        HubPage AtAge(int seconds) => Protocol.Validate(new HubPage(2,now,30,[new(now.AddSeconds(-seconds),1,history)]));
        MonitorSnapshot HistoryAt(int seconds) => SnapshotAggregator.Merge(null,
            new RemoteView(AtAge(seconds),clock.GetTimestamp()),settings,clock);
        var online = HistoryAt(29);
        var offline = HistoryAt(31);
        Check(online.Summary is {BlockedCount:1,NeedsActionCount:1,WorkingCount:1,ActiveSubagentCount:1}
            && online.Projects.Single().VisibleThreads.All(t => t.HasAttention && t.OfflineAttentionLabels.Count == 0),
            "EG-06 29s: blocked=1, action=1, working=1, sub=1, no history");
        var historicalRows = offline.Projects.Single().VisibleThreads;
        Check(offline.Summary == new SummaryCounts() && historicalRows.All(t => !t.HasAttention && !t.IsActivelyExecuting
            && t.ExecutionStartedAt == null && t.ActiveSubagents.Count==0 && t.OfflineAttentionLabels.Count==1)
            && historicalRows.Single(t=>t.ThreadId=="t1").FrozenElapsed == TimeSpan.FromSeconds(120)
            && HistoryAt(1800).Projects.Single().VisibleThreads.Single(t=>t.ThreadId=="t1").FrozenElapsed == TimeSpan.FromSeconds(120),
            "EG-06 31s and 1800s: frozen=120s, no live alerts or timers, all seven summary counters zero");
        HudTests.Run(Check,root,userSettings,live,expired,source,noSamples,knownZero,AtAge(29),AtAge(31));
        var officeRev = first.Environments.Single(e => e.Snapshot.EnvironmentId == "office").Revision;
        var beat = await WaitFor(p => p.Environments.Any(e => e.Snapshot.EnvironmentId == "office" &&
            e.Revision > officeRev),13);
        Check(beat.Environments.Length == 2,"EG-08 idle database heartbeat refreshes within 13 s");
        await hub.StopAsync();
    }
    var cached = File.ReadAllText(cache);
    Check(!cached.Contains(token) && !cached.Contains("PRIVATE") && !cached.Contains("T3Origin"),
        "EG-07 cache excludes token and private SQLite data");
    var restored = new SnapshotStore(cache,options,TimeProvider.System);
    Check(restored.Read().Environments.Select(x=>x.Snapshot.EnvironmentId).SequenceEqual(new[]{"home","office"}),
        "EG-03 restart preserves exact two IDs");
    File.WriteAllText(cache,"{");
    var fallback = new SnapshotStore(cache,options,TimeProvider.System);
    Check(fallback.CacheRecovered && fallback.Read().Environments.Length == 2,
        "EG-03 damaged primary recovers validated backup");
    File.WriteAllText(cache,"{");
    File.WriteAllText(cache+".bak","{");
    var empty = new SnapshotStore(cache,options,TimeProvider.System);
    Check(empty.CacheRecovered && empty.Read().Environments.Length == 0, "EG-03 two corrupt copies quarantined, no fabricated data");
}
catch (Exception ex)
{
    failed++;
    Console.Error.WriteLine(ex);
}
finally
{
    Directory.Delete(root,true);
}
IsolatedHudHost.VerifyAccess(Check);
Console.WriteLine($"=== RESULT: {passed} passed, {failed} failed ===");
return failed == 0 ? 0 : 1;

internal sealed class TestClock(DateTimeOffset start) : TimeProvider
{
    public long Ms;
    public override long TimestampFrequency => 1000;
    public override long GetTimestamp() => Ms;
    public override DateTimeOffset GetUtcNow() => start.AddMilliseconds(Ms);
}
