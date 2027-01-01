using System.Net;
using System.Net.Sockets;
using System.Globalization;

namespace T3Monitor.Sync;

public static class EndpointPolicy
{
    private static InvalidDataException Invalid() => new("Invalid endpoint");

    private static int Port(string value)
    {
        if (!int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out int port)
            || port is < 1 or > 65535 || !value.All(char.IsAsciiDigit)) throw Invalid();
        return port;
    }

    private static IPAddress? Literal(string host)
    {
        bool bracketed = host.StartsWith('[') && host.EndsWith(']');
        if (!IPAddress.TryParse(bracketed ? host[1..^1] : host, out var ip)) return null;
        if (ip.AddressFamily == AddressFamily.InterNetwork)
        {
            if (host != ip.ToString()) throw Invalid();
        }
        else if (!bracketed || host.Contains('%')) throw Invalid();
        return ip.IsIPv4MappedToIPv6 ? ip.MapToIPv4() : ip;
    }

    private static bool Private(IPAddress ip)
    {
        if (IPAddress.IsLoopback(ip)) return true;
        var b = ip.GetAddressBytes();
        if (b.Length == 16) return (b[0] & 0xfe) == 0xfc;
        return b[0] == 10 || b[0] == 172 && b[1] is >= 16 and <= 31
            || b[0] == 192 && b[1] == 168 || b[0] == 100 && b[1] is >= 64 and <= 127;
    }

    public static Uri Client(string url, bool allowInsecureHttp = false)
    {
        if (string.IsNullOrWhiteSpace(url) || url.Any(ch => char.IsControl(ch) || char.IsWhiteSpace(ch))
            || url.IndexOfAny(['@', '?', '#', '\\', '%']) >= 0
            || !Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme is not ("https" or "http")
            || !url.StartsWith(uri.Scheme + "://", StringComparison.OrdinalIgnoreCase)
            || uri.UserInfo.Length != 0 || uri.AbsolutePath != "/" || uri.Port is < 1 or > 65535)
            throw Invalid();
        string host = url[(uri.Scheme.Length + 3)..];
        if (host.EndsWith('/')) host = host[..^1];
        if (host.Contains('/')) throw Invalid();
        int colon = host.LastIndexOf(':');
        if (colon > host.LastIndexOf(']'))
        {
            if (Port(host[(colon + 1)..]) != uri.Port) throw Invalid();
            host = host[..colon];
        }
        var ip = Literal(host);
        if (ip != null)
        {
            if (ip.Equals(IPAddress.Any) || ip.Equals(IPAddress.IPv6Any)) throw Invalid();
        }
        else if (uri.HostNameType != UriHostNameType.Dns ||
            !string.Equals(host,uri.Host,StringComparison.OrdinalIgnoreCase) ||
            uri.IdnHost.TrimEnd('.').Split('.').Any(part => part.Length is 0 or > 63 ||
                part.StartsWith('-') || part.EndsWith('-') ||
                part.Any(ch => !(char.IsAsciiLetterOrDigit(ch) || ch == '-')))) throw Invalid();
        if (uri.Scheme == "http")
        {
            if (host.Equals("localhost",StringComparison.OrdinalIgnoreCase))
                return new UriBuilder(uri) { Host = "127.0.0.1" }.Uri;
            if (!allowInsecureHttp && (ip == null || !Private(ip))) throw Invalid();
        }
        return uri;
    }

    public static IPEndPoint[] Listen(string[] values, bool allowWildcard, bool test)
    {
        if (test) return values is ["127.0.0.1:0"] ? [new(IPAddress.Loopback,0)] : throw Invalid();
        if (values is not { Length: > 0 }) throw Invalid();
        var result = new HashSet<IPEndPoint>();
        foreach (var value in values)
        {
            if (string.IsNullOrEmpty(value) || value.Any(char.IsWhiteSpace)) throw Invalid();
            int colon = value.LastIndexOf(':');
            if (colon < 1) throw Invalid();
            string host = value[..colon];
            var ip = host is "*" or "+" ? IPAddress.IPv6Any : Literal(host) ?? throw Invalid();
            if (!allowWildcard && (ip.Equals(IPAddress.Any) || ip.Equals(IPAddress.IPv6Any))) throw Invalid();
            if (!result.Add(new(ip,Port(value[(colon+1)..])))) throw Invalid();
        }
        return result.ToArray();
    }
}
