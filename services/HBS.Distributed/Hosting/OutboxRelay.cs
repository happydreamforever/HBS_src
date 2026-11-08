using HBS.Distributed.Contracts;
using HBS.Distributed.Messaging;
using HBS.Distributed.Persistence;

namespace HBS.Distributed.Hosting;

public sealed class OutboxRelay(MongoEntityStore store, RedisStreamBus bus, string service, ILogger logger)
{
    public async Task RunAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                var pending = await store.ReadPendingOutboxAsync(100, ct);
                foreach (PendingOutbox item in pending)
                {
                    OutboundMessage message = item.Message;
                    if (message.Kind == "command")
                    {
                        var command = new CommandEnvelope
                        {
                            Service = message.Service, EntityId = message.EntityId, OperationId = message.Id,
                            Type = message.Type, Payload = message.Payload, Internal = true,
                            SourceService = service, SourceEntityId = item.EntityId, TraceId = message.TraceId
                        };
                        await bus.EnqueueAsync(command.Service, command.EntityId, command.OperationId, WireJson.Serialize(command), ct);
                    }
                    else if (message.Kind == "event")
                    {
                        var integration = new IntegrationEvent { EventId = item.Id, Service = service,
                            EntityId = item.EntityId, Revision = item.Revision, Type = message.Type, Payload = message.Payload };
                        string[] groups = service switch
                        {
                            "player" => ["rankings", "scheduler", "notifications"],
                            "battle" => ["scheduler", "notifications"],
                            "alliance" or "jobs" => ["notifications"], _ => []
                        };
                        // Trim before publishing as well: a previously full stream
                        // must recover after consumers catch up instead of failing
                        // its capacity check forever before reaching the trim call.
                        if (groups.Length > 0) await bus.TrimEventsAsync(service, bus.GetPartition(item.EntityId), groups, ct);
                        await bus.PublishEventAsync(service, item.EntityId, item.Id, WireJson.Serialize(integration), ct);
                        if (groups.Length > 0) await bus.TrimEventsAsync(service, bus.GetPartition(item.EntityId), groups, ct);
                    }
                    else throw new InvalidOperationException("Unknown outbox message kind");
                    await store.MarkOutboxPublishedAsync(item.Id, ct);
                }
                if (pending.Count == 0) await Task.Delay(100, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
            catch (Exception error)
            {
                // Keep the committed outbox row for retry; never silently discard it.
                logger.LogWarning("Outbox relay {Service} retry after {ErrorType}", service, error.GetType().Name);
                await Task.Delay(1000, ct);
            }
        }
    }
}
