using System.Text.Json.Nodes;
using HBS.Distributed.Contracts;

namespace HBS.Distributed.Persistence;

public sealed record EntitySnapshot(string EntityId, JsonObject State, long Revision,
    long OwnerEpoch, string OwnerId, DateTime LeaseUntil, string? SessionId, long LastSequence);

public sealed record PendingOutbox(string Id, string OperationId, string EntityId,
    long Revision, int EventIndex, OutboundMessage Message, DateTime CreatedAtUtc);

public sealed class OwnershipUnavailableException(string entityId)
    : Exception("Entity is owned by another active worker: " + entityId);
public sealed class OwnershipLostException(string entityId)
    : Exception("Entity ownership expired or was superseded: " + entityId);
public sealed class OperationConflictException(string operationId)
    : Exception("Operation ID was already used for a different command: " + operationId);
public sealed class CommandSequenceException(string detail) : Exception(detail);
