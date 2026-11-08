using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using HBS.Distributed.Contracts;

namespace HBS.Distributed.Hosting;

public sealed class TokenService
{
    private readonly byte[] key;
    private readonly TimeSpan lifetime;
    public TokenService(string secret, TimeSpan lifetime)
    {
        key = Encoding.UTF8.GetBytes(secret);
        if (key.Length < 32 || lifetime <= TimeSpan.Zero) throw new ArgumentException("Invalid token settings");
        this.lifetime = lifetime;
    }
    public string Issue(string playerId, DateTimeOffset now)
    {
        string payload = Encode(Encoding.UTF8.GetBytes(new JsonObject { ["playerId"] = playerId, ["expires"] = now.Add(lifetime).ToUnixTimeSeconds(), ["nonce"] = Guid.NewGuid().ToString("N") }.ToJsonString()));
        return payload + "." + Encode(HMACSHA256.HashData(key, Encoding.ASCII.GetBytes(payload)));
    }
    public string? Validate(string? token, DateTimeOffset now)
    {
        if (token is null || token.Length > 2048) return null;
        string[] parts = token.Split('.');
        if (parts.Length != 2) return null;
        try
        {
            byte[] expected = HMACSHA256.HashData(key, Encoding.ASCII.GetBytes(parts[0]));
            byte[] actual = Decode(parts[1]);
            if (!CryptographicOperations.FixedTimeEquals(expected, actual)) return null;
            JsonObject value = WireJson.Deserialize<JsonObject>(Encoding.UTF8.GetString(Decode(parts[0])));
            return value["expires"]!.GetValue<long>() > now.ToUnixTimeSeconds() ? value["playerId"]!.GetValue<string>() : null;
        }
        catch (Exception e) when (e is FormatException or System.Text.Json.JsonException or InvalidOperationException or NullReferenceException) { return null; }
    }
    private static string Encode(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    private static byte[] Decode(string text) { string base64 = text.Replace('-', '+').Replace('_', '/'); return Convert.FromBase64String(base64.PadRight((base64.Length + 3) / 4 * 4, '=')); }
}
