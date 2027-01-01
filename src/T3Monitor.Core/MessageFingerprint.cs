using System.Security.Cryptography;
using System.Text;

namespace T3Monitor.Sync;

public static class MessageFingerprint
{
    public static string? Create(string environment, string thread, string? message)
    {
        if (string.IsNullOrEmpty(message)) return null;
        using var stream = new MemoryStream();
        using (var writer = new BinaryWriter(stream, Encoding.UTF8, true))
        {
            writer.Write(environment);
            writer.Write(thread);
            writer.Write(message);
        }
        return Convert.ToHexString(SHA256.HashData(stream.ToArray()).AsSpan(0,16));
    }

    public static bool Valid(string? value) => value is { Length:32 } && value.All(char.IsAsciiHexDigit);
}
