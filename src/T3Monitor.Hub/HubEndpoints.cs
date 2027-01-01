using System.Globalization;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using T3Monitor.Sync;

namespace T3Monitor.Hub;

public static class HubEndpoints
{
    public static WebApplication Create(HubOptions options, string root, TimeProvider clock, bool test = false)
    {
        var endpoints = options.Endpoints(test);
        var digest = SyncTokenStore.Digest(SyncTokenStore.Read(Path.Combine(root, "sync.token")));
        var store = new SnapshotStore(Path.Combine(root, "hub-cache.json"), options, clock);
        var builder = WebApplication.CreateEmptyBuilder(new WebApplicationOptions { ContentRootPath = root });
        builder.Logging.ClearProviders();
        builder.Services.AddRouting();
        builder.WebHost.UseKestrelCore().UseSockets().ConfigureKestrel(server =>
        {
            server.AddServerHeader = false;
            server.Limits.MaxRequestBodySize = Protocol.MaxBytes;
            foreach (var ep in endpoints) server.Listen(ep.Address, ep.Port);
        });
        LocalCollector? collector = null;
        if (options.LocalEnvironmentId is not null)
        {
            collector = new LocalCollector(options, store, root);
            builder.Services.AddHostedService(_ => collector);
        }
        var app = builder.Build();
        app.Run(async context =>
        {
            var req = context.Request;
            var res = context.Response;
            res.Headers.CacheControl = "no-store";
            async Task RejectLarge()
            {
                res.StatusCode = 413;
                res.ContentLength = 0;
                res.Headers.Connection = "close";
                await res.CompleteAsync();
            }
            if (req.Headers.Authorization.Count != 1 || !SyncTokenStore.Matches(req.Headers.Authorization[0], digest))
            {
                res.StatusCode = 401;
                res.ContentLength = 0;
                if (req.ContentLength > Protocol.MaxBytes || req.Headers.TransferEncoding.Count != 0)
                {
                    res.Headers.Connection = "close";
                    await res.CompleteAsync();
                }
                return;
            }
            try
            {
                if (req.Path.StartsWithSegments("/api/v1")) { res.StatusCode = 426; return; }
                if (req.ContentLength > Protocol.MaxBytes) { await RejectLarge(); return; }
                if (HttpMethods.IsGet(req.Method) && req.Path == "/api/v2/health")
                {
                    var status = store.CacheRecovered || store.WriteFailed || collector?.Failed == true ? "degraded" : "ok";
                    await res.WriteAsJsonAsync(new { protocolVersion = 2, serverNow = clock.GetUtcNow(),
                        staleAfterSeconds = options.StaleAfterSeconds, status }, Protocol.Json);
                    return;
                }
                if (HttpMethods.IsGet(req.Method) && req.Path == Protocol.ListPath)
                {
                    await res.WriteAsJsonAsync(store.Read(), Protocol.Json);
                    return;
                }
                if (HttpMethods.IsPut(req.Method) && req.Path.Value?.Split('/') is
                    ["", "api", "v2", "environments", var id, var resource] && resource is "snapshot" or "dispositions")
                {
                    if (!req.HasJsonContentType() || req.Headers.ContentEncoding.Count != 0)
                    { res.StatusCode = 400; return; }
                    using var body = new MemoryStream();
                    await req.Body.CopyToAsync(body, context.RequestAborted);
                    if (body.Length > Protocol.MaxBytes) { await RejectLarge(); return; }
                    if (resource == "dispositions")
                    {
                        var condition = req.Headers.IfMatch.ToString();
                        if (req.Headers.IfNoneMatch.Count != 0 || condition.Length < 3 || condition[0] != '"'
                            || condition[^1] != '"' || !long.TryParse(condition.AsSpan(1,condition.Length-2),
                                NumberStyles.None,CultureInfo.InvariantCulture,out var version))
                        { res.StatusCode = 400; return; }
                        var request = Protocol.Decode<DispositionRequest>(body.ToArray());
                        context.RequestAborted.ThrowIfCancellationRequested();
                        var changed = store.Change(id,request,version);
                        res.StatusCode = changed.Status;
                        if (changed.Value != null) await res.WriteAsJsonAsync(changed.Value,Protocol.Json);
                        return;
                    }
                    var data = Protocol.Validate(Protocol.Decode<WireSnapshot>(body.ToArray()));
                    Protocol.Check(id == data.EnvironmentId);
                    if (id == options.LocalEnvironmentId) { res.StatusCode = 403; return; }
                    var match = req.Headers.IfMatch.ToString();
                    long expected;
                    if (req.Headers.IfNoneMatch.ToString() == "*" && req.Headers.IfMatch.Count == 0) expected = 0;
                    else if (req.Headers.IfNoneMatch.Count != 0 || match.Length < 3 || match[0] != '"'
                        || match[^1] != '"' || !long.TryParse(match.AsSpan(1, match.Length - 2),
                        NumberStyles.None, CultureInfo.InvariantCulture, out expected) || expected < 1)
                    { res.StatusCode = 400; return; }
                    context.RequestAborted.ThrowIfCancellationRequested();
                    var result = store.Put(data, expected);
                    res.StatusCode = result.Status;
                    if (result.Value != null) await res.WriteAsJsonAsync(result.Value, Protocol.Json);
                    return;
                }
                res.StatusCode = 404;
            }
            catch (BadHttpRequestException e) when (e.StatusCode == 413) { await RejectLarge(); }
            catch (BadHttpRequestException e) { res.StatusCode = e.StatusCode; }
            catch (Exception e) when (e is JsonException or InvalidDataException or ArgumentException)
            { res.StatusCode = 400; }
        });
        return app;
    }
}
