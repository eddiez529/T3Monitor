using System.IO;
using T3Monitor.Hub;
using T3Monitor.Models;
using T3Monitor.Services;
using T3Monitor.Sync;

internal static class EndpointTests
{
    internal static void Run(Action<bool,string> check)
    {
        using var handler = SyncClient.CreateHandler();
        check(!handler.AllowAutoRedirect && !handler.UseProxy && !handler.UseCookies,
            "EG-07 token transport disables proxies, redirects and cookies");
        bool Accept(Action action)
        {
            try { action(); return true; }
            catch (InvalidDataException) { return false; }
        }
        static string Address(params byte[] octets) => new System.Net.IPAddress(octets).ToString();
        foreach (var (host,valid) in new[]{("localhost",true),("127.42.0.1",true),("[::1]",true),
            ("[fc00::1]",true),("[fdff::1]",true),("[fe00::1]",false),("[fbff::1]",false),
            ("[::ffff:127.0.0.1]",true),("[::ffff:203.0.113.1]",false),("example.org",false),
            (Address(10,0,0,1),true),(Address(172,15,255,255),false),(Address(172,16,0,1),true),(Address(172,31,255,255),true),
            (Address(172,32,0,1),false),(Address(192,168,0,1),true),(Address(100,63,255,255),false),(Address(100,64,0,0),true),
            (Address(100,127,255,255),true),(Address(100,128,0,0),false)})
        {
            string url = "http://"+host+":65535/";
            var cfg = new MonitorSettings { SyncEnabled=true,HubUrl=url };
            check(Accept(()=>SyncClient.Endpoint(url))==valid &&
                Accept(()=>SettingsContract.Validate(cfg,true))==valid &&
                Accept(()=>SyncClient.Endpoint(url,true)) && Accept(()=>SyncClient.Endpoint("https://"+host)),
                "HTTP origin policy "+host);
        }
        foreach (var url in new[]{"https://user@example.org","https://@example.org","https://example.org/path/..",
            "https://example.org?","https://example.org#","http://127.1","http://0x7f000001",
            "http://[::]","https://example.org:0","http://example.org:65536","file:///x","https://example.org:"})
            check(!Accept(()=>SyncClient.Endpoint(url,true)),"malformed origin denied");
        foreach (string address in new[]{"*:1","+:1","0.0.0.0:1","[::]:1","[::ffff:0.0.0.0]:1"})
            check(!Accept(()=>new HubOptions{Listen=[address]}.Endpoints()) &&
                Accept(()=>new HubOptions{Listen=[address],AllowWildcardListen=true}.Endpoints()),"wildcard requires opt-in");
        check(new HubOptions{Listen=["[2001:db8::1]:65535","192.0.2.1:1"]}.Endpoints().Length==2 &&
            !Accept(()=>new HubOptions{Listen=["[::1]:0"]}.Endpoints(true)) &&
            !Accept(()=>new HubOptions{Listen=["127.0.0.1:1","[::ffff:127.0.0.1]:1"]}.Endpoints()),
            "listener limits, restricted test mode and normalized duplicates");
    }
}
