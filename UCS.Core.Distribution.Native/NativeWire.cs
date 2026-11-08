#if HBS_NATIVE
using System;
using System.Security.Cryptography;
using System.Text;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace UCS.Core.Distribution.Native;

internal sealed class NativeRequest
{
    public string Kind;
    public long PlayerId;
    public string SessionId;
    public string GatewayId;
    public string PassToken;
    public string IPAddress;
    public long Sequence;
    public string Frame;
    public string EffectType;
    public JObject Payload;
}
internal sealed class NativeReply
{
    public bool Success = true;
    public string Error;
    public string SessionId;
    public long OutputSequence;
    public string[] Packets = Array.Empty<string>();
    public bool Close;
}
internal sealed class NativePush
{
    public string SessionId;
    public long OutputSequence;
    public string[] Packets = Array.Empty<string>();
    public bool Close;
}
internal static class NativeWire
{
    internal static string Seal(object value, string secret, string identity)
    {
        byte[] key = SHA256.HashData(Encoding.UTF8.GetBytes("HBS.Native.v1:" + secret));
        byte[] nonce = RandomNumberGenerator.GetBytes(12), plain = Encoding.UTF8.GetBytes(JsonConvert.SerializeObject(value));
        byte[] encrypted = new byte[plain.Length], tag = new byte[16];
        try
        {
            using var aes = new AesGcm(key, 16);
            aes.Encrypt(nonce, plain, encrypted, tag, Encoding.UTF8.GetBytes(identity));
            byte[] result = new byte[28 + encrypted.Length];
            Buffer.BlockCopy(nonce, 0, result, 0, 12); Buffer.BlockCopy(tag, 0, result, 12, 16); Buffer.BlockCopy(encrypted, 0, result, 28, encrypted.Length);
            return Convert.ToBase64String(result);
        }
        finally { CryptographicOperations.ZeroMemory(key); CryptographicOperations.ZeroMemory(plain); }
    }
    internal static T Open<T>(string encoded, string secret, string identity)
    {
        byte[] bytes = Convert.FromBase64String(encoded);
        if (bytes.Length < 28 || bytes.Length > 12 * 1024 * 1024) throw new InvalidOperationException("Invalid native envelope");
        byte[] key = SHA256.HashData(Encoding.UTF8.GetBytes("HBS.Native.v1:" + secret)), plain = new byte[bytes.Length - 28];
        try
        {
            using var aes = new AesGcm(key, 16);
            aes.Decrypt(bytes.AsSpan(0, 12), bytes.AsSpan(28), bytes.AsSpan(12, 16), plain, Encoding.UTF8.GetBytes(identity));
            return JsonConvert.DeserializeObject<T>(Encoding.UTF8.GetString(plain)) ?? throw new InvalidOperationException("Empty native envelope");
        }
        finally { CryptographicOperations.ZeroMemory(key); CryptographicOperations.ZeroMemory(plain); }
    }
}
#endif
