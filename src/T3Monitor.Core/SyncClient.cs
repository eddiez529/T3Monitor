using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;

namespace T3Monitor.Sync;

public sealed class SyncClient : IDisposable
{
    private readonly HttpClient _http;
    public static Uri Endpoint(string url, bool allowInsecureHttp = false) =>
        EndpointPolicy.Client(url, allowInsecureHttp);

    public SyncClient(string url, string tokenPath, bool allowInsecureHttp = false)
    {
        var endpoint = Endpoint(url, allowInsecureHttp);
        var token = SyncTokenStore.Read(tokenPath);
        _http = new HttpClient(CreateHandler())
        {
            BaseAddress = endpoint, Timeout = TimeSpan.FromSeconds(4), MaxResponseContentBufferSize = Protocol.MaxPageBytes
        };
        _http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
    }

    internal static HttpClientHandler CreateHandler() => new()
    {
        UseProxy = false, AllowAutoRedirect = false, UseCookies = false
    };

    public async Task<HubPage> GetAsync(CancellationToken stop)
    {
        var bytes = await _http.GetByteArrayAsync(Protocol.ListPath, stop).ConfigureAwait(false);
        return Protocol.Validate(Protocol.Decode<HubPage>(bytes));
    }

    public async Task<Receipt?> PutAsync(WireSnapshot data, long revision, CancellationToken stop)
    {
        var payload = JsonSerializer.SerializeToUtf8Bytes(Protocol.Validate(data), Protocol.Json);
        Protocol.Check(payload.Length <= Protocol.MaxBytes);
        using var request = new HttpRequestMessage(HttpMethod.Put, $"/api/v2/environments/{data.EnvironmentId}/snapshot");
        request.Content = new ByteArrayContent(payload);
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        if (revision == 0) request.Headers.IfNoneMatch.Add(EntityTagHeaderValue.Any);
        else request.Headers.IfMatch.Add(new EntityTagHeaderValue($"\"{revision}\""));
        using var response = await _http.SendAsync(request, stop).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.Conflict) return null;
        response.EnsureSuccessStatusCode();
        var receipt = Protocol.Decode<Receipt>(await response.Content.ReadAsByteArrayAsync(stop).ConfigureAwait(false));
        Protocol.Check(receipt.ProtocolVersion == 2 && receipt.EnvironmentId == data.EnvironmentId
            && receipt.Revision == revision + 1);
        return receipt;
    }

    public async Task<Disposition?> ChangeAsync(string id, DispositionRequest data, long revision, CancellationToken stop)
    {
        Protocol.Check(Protocol.Id(id) && revision >= 0);
        using var request = new HttpRequestMessage(HttpMethod.Put, $"/api/v2/environments/{id}/dispositions");
        request.Content = new ByteArrayContent(JsonSerializer.SerializeToUtf8Bytes(data, Protocol.Json));
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        request.Headers.IfMatch.Add(new EntityTagHeaderValue($"\"{revision}\""));
        using var response = await _http.SendAsync(request,stop).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.Conflict) return null;
        response.EnsureSuccessStatusCode();
        var result = Protocol.Decode<Disposition>(await response.Content.ReadAsByteArrayAsync(stop).ConfigureAwait(false));
        Protocol.Check(result.ThreadId == data.ThreadId && result.MessageFingerprint == data.MessageFingerprint
            && result.Revision == revision + 1);
        return result;
    }

    public void Dispose() => _http.Dispose();
}
