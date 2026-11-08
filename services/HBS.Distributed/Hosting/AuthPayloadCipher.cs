using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using HBS.Distributed.Contracts;

namespace HBS.Distributed.Hosting;

// Redis AOF/replication must not retain public login passwords in plaintext.
// Only gateways and auth workers require the transport secret.
public static class AuthPayloadCipher
{
    public static CommandEnvelope Seal(CommandEnvelope command, string secret)
    {
        byte[] key = Derive(secret), nonce = RandomNumberGenerator.GetBytes(12), tag = new byte[16];
        byte[] plaintext = Encoding.UTF8.GetBytes(command.Payload.ToJsonString(WireJson.Options));
        byte[] ciphertext = new byte[plaintext.Length];
        try
        {
            using var aes = new AesGcm(key, 16);
            aes.Encrypt(nonce, plaintext, ciphertext, tag, Associated(command));
            return command with { Payload = new JsonObject { ["sealed"] = Convert.ToBase64String(nonce.Concat(tag).Concat(ciphertext).ToArray()) } };
        }
        finally { CryptographicOperations.ZeroMemory(key); CryptographicOperations.ZeroMemory(plaintext); }
    }
    public static CommandEnvelope Open(CommandEnvelope command, string secret)
    {
        string value = command.Payload["sealed"]?.GetValue<string>() ?? throw new CryptographicException("Unsealed authentication request rejected");
        byte[] bytes = Convert.FromBase64String(value);
        if (bytes.Length is < 28 or > 4096) throw new CryptographicException("Invalid authentication envelope");
        byte[] key = Derive(secret), plaintext = new byte[bytes.Length - 28];
        try
        {
            using var aes = new AesGcm(key, 16);
            aes.Decrypt(bytes.AsSpan(0, 12), bytes.AsSpan(28), bytes.AsSpan(12, 16), plaintext, Associated(command));
            return command with { Payload = WireJson.Deserialize<JsonObject>(Encoding.UTF8.GetString(plaintext)) };
        }
        finally { CryptographicOperations.ZeroMemory(key); CryptographicOperations.ZeroMemory(plaintext); }
    }
    private static byte[] Associated(CommandEnvelope command) => Encoding.UTF8.GetBytes(WireJson.Serialize(new
        { command.SchemaVersion, command.Service, command.EntityId, command.OperationId, command.Type }));
    private static byte[] Derive(string secret)
    {
        if (Encoding.UTF8.GetByteCount(secret) < 32) throw new ArgumentException("Weak authentication transport key");
        return HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), Encoding.UTF8.GetBytes("HBS.auth.transport.v1"));
    }
}
