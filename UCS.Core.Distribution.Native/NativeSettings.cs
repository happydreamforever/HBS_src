#if HBS_NATIVE
using System;
using System.Linq;
using System.Text;
using UCS.Helpers;

namespace UCS.Core.Distribution.Native;

internal sealed class NativeSettings
{
    internal string Role;
    internal string Redis;
    internal string Namespace;
    internal string Secret;
    internal string WorkerId = Guid.NewGuid().ToString("N");
    internal int PartitionCount;
    internal int[] Partitions;
    internal int Port;
    internal string Listen;
    internal string Certificate;
    internal string CertificatePassword;
    internal bool PlaintextLoopback;
    internal int MaxConnections;
    internal int MaxFrame;
    internal static NativeSettings Load(string[] arguments)
    {
        string Argument(string key, string fallback)
        {
            int index = Array.IndexOf(arguments, "--" + key);
            return index >= 0 && index + 1 < arguments.Length ? arguments[index + 1] : Environment.GetEnvironmentVariable("HBS_NATIVE_" + key.Replace('-', '_').ToUpperInvariant()) ?? fallback;
        }
        int Number(string key, int fallback, int minimum, int maximum)
        {
            if (!int.TryParse(Argument(key, fallback.ToString()), out int value) || value < minimum || value > maximum) throw new ArgumentException("Invalid native setting: " + key);
            return value;
        }
        var result = new NativeSettings
        {
            Role = Argument("role", ""), Redis = Argument("redis", "127.0.0.1:6379,abortConnect=true"), Namespace = Argument("namespace", "hbs-native"),
            Secret = Argument("secret", ""), PartitionCount = Number("partition-count", 16, 1, 4096), Port = Number("port", 9443, 1, 65535),
            Listen = Argument("listen", "127.0.0.1"), Certificate = Argument("certificate", ""), CertificatePassword = Argument("certificate-password", ""),
            PlaintextLoopback = bool.Parse(Argument("plaintext-loopback", "false")), MaxConnections = Number("max-connections", 10000, 1, 100000),
            MaxFrame = Number("max-frame", 1024 * 1024, 1024, 4 * 1024 * 1024)
        };
        if (!new[] { "gateway", "worker", "shared", "auth", "migrate" }.Contains(result.Role)) throw new ArgumentException("Native role must be gateway, worker, shared, auth or migrate");
        if (Encoding.UTF8.GetByteCount(result.Secret) < 32) throw new ArgumentException("Native secret requires at least 32 bytes");
        string partitions = Argument("partitions", "all");
        result.Partitions = partitions == "all" ? Enumerable.Range(0, result.PartitionCount).ToArray() : partitions.Split(',').Select(int.Parse).Distinct().ToArray();
        if (result.Partitions.Any(p => p < 0 || p >= result.PartitionCount)) throw new ArgumentException("Invalid native partitions");
        string mongo = Argument("mongo-uri", Utils.ParseConfigString("MongoConnectionString", "mongodb://127.0.0.1:27017"));
        string database = Argument("database", Utils.ParseConfigString("MongoDatabaseName", "ubsdb"));
        ConfigurationManager.AppSettings["MongoConnectionString"] = mongo;
        ConfigurationManager.AppSettings["MongoDatabaseName"] = database;
        ConfigurationManager.AppSettings["spectateMock"] = "false";
        return result;
    }
}
#endif
