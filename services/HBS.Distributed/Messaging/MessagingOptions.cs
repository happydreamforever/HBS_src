namespace HBS.Distributed.Messaging;

public sealed class MessagingOptions
{
    public string RedisConfiguration { get; init; } = "127.0.0.1:6379,abortConnect=true";
    public string Namespace { get; init; } = "hbs";
    public int PartitionCount { get; init; } = 256;
    public int QueueCapacity { get; init; } = 1024;
    public int EventCapacity { get; init; } = 100_000;
    public int MaxPayloadBytes { get; init; } = 256 * 1024;
    public int MaxConcurrentEntities { get; init; } = 32;
    public int MaxInFlightPerPartition { get; init; } = 128;
    public int LeaseMilliseconds { get; init; } = 15_000;
    public int PollMilliseconds { get; init; } = 25;
    public int ResponseRetentionSeconds { get; init; } = 300;
}

public sealed record RedisDelivery(string OperationId, string EntityId, string Payload,
    int Partition, string EntryId, string CorrelationId);

public sealed class QueueCapacityException(string message) : InvalidOperationException(message);
