using static T3Monitor.Services.LocalText;
using System.Security.Cryptography;
using System.Text;

namespace T3Monitor.Sync;

public static class SyncTokenStore
{
    // A 32-byte random value encoded as 64 hexadecimal digits, never embedded in settings.
    public static string Read(string path)
    {
        var value = File.ReadAllText(path).Trim();
        if (!Valid(value)) throw new InvalidDataException("Invalid Sync token");
        return value;
    }

    public static bool Valid(string value) => value.Length == 64 && value.All(char.IsAsciiHexDigit);

    public static byte[] Digest(string value) => SHA256.HashData(Encoding.ASCII.GetBytes(value));

    public static bool Matches(string? header, byte[] expected) =>
        header is { Length: 71 } && header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)
        && Valid(header[7..]) && CryptographicOperations.FixedTimeEquals(Digest(header[7..]), expected);

    public static void Save(string path, string value)
    {
        if (!Valid(value)) throw new InvalidDataException(L("BadToken"));
        var tmp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var stream = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                stream.Write(Encoding.ASCII.GetBytes(value));
                stream.Flush(true);
            }
            File.Move(tmp, path, true);
        }
        finally { File.Delete(tmp); }
    }
}
