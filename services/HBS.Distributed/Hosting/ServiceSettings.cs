namespace HBS.Distributed.Hosting;

public sealed record ServiceSettings
{
    public string Role { get; init; } = "";
    public DateTime? ReplayFromUtc { get; init; }
    public bool ReplayOnly { get; init; }
    public string MongoUri { get; init; } = "mongodb://127.0.0.1:27017/?replicaSet=hbs";
    public string Database { get; init; } = "hbs_distributed";
    public string RedisConfiguration { get; init; } = "127.0.0.1:6379,abortConnect=true";
    public string Namespace { get; init; } = "hbs_distributed";
    public string WorkerId { get; init; } = Environment.MachineName + "-" + Guid.NewGuid().ToString("N");
    public int PartitionCount { get; init; } = 16;
    public int[] Partitions { get; init; } = Enumerable.Range(0, 16).ToArray();
    public int QueueCapacity { get; init; } = 1024;
    public int MaxConcurrentEntities { get; init; } = 16;
    public int RequestTimeoutSeconds { get; init; } = 10;
    public int TokenLifetimeSeconds { get; init; } = 3600;
    public int MaxConnections { get; init; } = 2000;
    public int MaxFrameBytes { get; init; } = 65536;
    public int GatewayPort { get; init; } = 9440;
    public string? TlsCertificatePath { get; init; }
    public string? TlsCertificatePassword { get; init; }
    public string TokenKey { get; init; } = "";
    public bool AllowPlaintextLoopback { get; init; }
    public string ListenAddress { get; init; } = "127.0.0.1";
    public int RequestsPerMinute { get; init; } = 120;

    public static ServiceSettings Load(string[] args)
    {
        var pairs = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < args.Length; i += 2)
        {
            if (!args[i].StartsWith("--", StringComparison.Ordinal) || i + 1 >= args.Length)
                throw new ArgumentException("Arguments must be --key value pairs");
            pairs.Add(args[i][2..], args[i + 1]);
        }
        string Value(string key, string fallback) => pairs.GetValueOrDefault(key) ?? Environment.GetEnvironmentVariable("HBS_" + key.Replace('-', '_').ToUpperInvariant()) ?? fallback;
        int Number(string key, int fallback, int min, int max)
        {
            if (!int.TryParse(Value(key, fallback.ToString()), out int result) || result < min || result > max)
                throw new ArgumentException("Invalid setting: " + key);
            return result;
        }
        int count = Number("partition-count", 16, 1, 4096);
        string partitionText = Value("partitions", "all");
        int[] partitions = partitionText == "all" ? Enumerable.Range(0, count).ToArray() : partitionText.Split(',').Select(int.Parse).Distinct().Order().ToArray();
        if (partitions.Length == 0 || partitions.Any(p => p < 0 || p >= count)) throw new ArgumentException("Invalid partitions");
        var settings = new ServiceSettings
        {
            Role = Value("role", ""), ReplayFromUtc = string.IsNullOrEmpty(Value("replay-from", "")) ? null : DateTime.Parse(Value("replay-from", ""), System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AdjustToUniversal | System.Globalization.DateTimeStyles.AssumeUniversal),
            ReplayOnly = bool.Parse(Value("replay-only", "false")), MongoUri = Value("mongo-uri", "mongodb://127.0.0.1:27017/?replicaSet=hbs"),
            Database = Value("database", "hbs_distributed"), RedisConfiguration = Value("redis", "127.0.0.1:6379,abortConnect=true"),
            Namespace = Value("namespace", "hbs_distributed"), WorkerId = Value("worker-id", Environment.MachineName) + "-" + Guid.NewGuid().ToString("N"),
            PartitionCount = count, Partitions = partitions, QueueCapacity = Number("queue-capacity", 1024, 1, 1000000),
            MaxConcurrentEntities = Number("concurrency", 16, 1, 1024), RequestTimeoutSeconds = Number("request-timeout", 10, 1, 120),
            GatewayPort = Number("port", 9440, 1, 65535), TokenKey = Value("token-key", ""),
            TokenLifetimeSeconds = Number("token-lifetime", 3600, 60, 86400), MaxConnections = Number("max-connections", 2000, 1, 1000000),
            MaxFrameBytes = Number("max-frame-bytes", 65536, 1024, 1048576), ListenAddress = Value("listen", "127.0.0.1"),
            RequestsPerMinute = Number("requests-per-minute", 120, 1, 1000000),
            TlsCertificatePath = Value("tls-certificate", "") is var cert && cert.Length != 0 ? cert : null,
            TlsCertificatePassword = Value("tls-password", ""), AllowPlaintextLoopback = bool.Parse(Value("allow-plaintext-loopback", "false"))
        };
        if (!new[] { "gateway", "auth", "player", "alliance", "battle", "rankings", "jobs", "scheduler", "outbox", "notifications" }.Contains(settings.Role))
            throw new ArgumentException("Role must be gateway, auth, player, alliance, battle, rankings, jobs, scheduler, notifications or outbox");
        if (new[] { "auth", "gateway" }.Contains(settings.Role) && System.Text.Encoding.UTF8.GetByteCount(settings.TokenKey) < 32)
            throw new ArgumentException("HBS_TOKEN_KEY must contain at least 32 UTF-8 bytes");
        if ((settings.ReplayFromUtc != null || settings.ReplayOnly) && settings.Role != "outbox") throw new ArgumentException("Replay options require the outbox role");
        if (settings.ReplayOnly && settings.ReplayFromUtc == null) throw new ArgumentException("replay-only requires replay-from");
        return settings;
    }
}
