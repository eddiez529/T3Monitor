using System.IO;
using System.Text.Json;
using T3Monitor.Hub;
using T3Monitor.Models;
using T3Monitor.Sync;
using T3Monitor.Services;

internal static class ProjectionTests
{
    internal static async Task Run(Action<bool,string> check,string root,string token)
    {
        var dir=Path.Combine(root,"projection");
        Fixture.Create(dir,"demo");
        Fixture.Complete(dir);
        var marker=Guid.NewGuid().ToString("N");
        Phase4Tests.SetText(dir,marker+"\n[NEEDS-CHOICE]");
        var cfg=new MonitorSettings { SyncEnabled=true };
        var source=new T3StateReader(dir).ReadSnapshot(cfg);
        var project=source.Projects.Single();
        var row=project.VisibleThreads.Single();
        const string ordinary="Token rotation and password policy";
        var secretRow=row with { LastMessageId=marker,WorktreePath=marker,Branch=marker,
            LastMessageTailTooltip=marker,LastMessageExcerpt=marker,
            PendingBackgroundTasks=[],AttentionItems=[row.PrimaryAttention! with {Detail=marker}] };
        source=source with { Projects=[project with { WorkspaceRoot=marker,Title=ordinary,
            VisibleThreads=[secretRow with {Title="Bearer "+token}],
            HiddenReviewerThreads=[secretRow with {ThreadId=marker,Title=marker}] }] };
        var wire=SnapshotProjection.Project(source,"Demo");
        var json=JsonSerializer.Serialize(wire,Protocol.Json);
        check(row.LastMessageExcerpt!.Contains(marker) && !json.Contains(marker) && !json.Contains(token)
            && wire.Projects.Single() is {Title:ordinary, HiddenReviewerCount:1,
                Threads:[{Title:"[redacted]",Attention:[{Kind:AttentionKind.PendingChoice}]}]},
            "EG-10 source DTO preserves ordinary words, excludes unmarked private fields");
        var key=Path.Combine(dir,"sync.token");
        SyncTokenStore.Save(key,token);
        await using var hub=HubEndpoints.Create(new HubOptions{Listen=["127.0.0.1:0"]},dir,TimeProvider.System,true);
        await hub.StartAsync();
        using var client=new SyncClient(hub.Urls.Single(),key);
        await client.PutAsync(wire,0,default);
        var prior=wire with {Projects=[wire.Projects[0] with {Title="已隐藏"}]};
        await client.PutAsync(prior,1,default);
        var page=await client.GetAsync(default);
        bool Clean(string value) => !value.Contains(marker) && !value.Contains(token);
        check(page.Environments.Single().Snapshot.Projects.Single().Title=="已隐藏" &&
            Clean(JsonSerializer.Serialize(page,Protocol.Json)) &&
            new[]{"hub-cache.json","hub-cache.json.bak"}.All(f=>Clean(File.ReadAllText(Path.Combine(dir,f)))),
            "EG-10 GET and both cache slots contain neither private fields nor token");
        await hub.StopAsync();
    }
}
