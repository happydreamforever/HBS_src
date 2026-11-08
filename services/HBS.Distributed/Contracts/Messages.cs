using System.Text.Json;
using System.Text.Json.Nodes;

namespace HBS.Distributed.Contracts;

public sealed record CommandEnvelope
{
    public int SchemaVersion { get; init; } = 1;
    public string Service { get; init; } = "";
    public string EntityId { get; init; } = "";
    public string OperationId { get; init; } = "";
    public string Type { get; init; } = "";
    public JsonObject Payload { get; init; } = new();
    public string? SessionId { get; init; }
    public long? Sequence { get; init; }
    public DateTimeOffset? Deadline { get; init; }
    public string TraceId { get; init; } = "";
    // Only a trusted service host sets this; public ingress always overwrites it.
    public string SourceService { get; init; } = "";
    public string SourceEntityId { get; init; } = "";
    public bool Internal { get; init; }
}

public sealed record CommandResult
{
    public bool Success { get; init; }
    public string Code { get; init; } = "";
    public JsonObject Data { get; init; } = new();
    public long Revision { get; init; }
    public bool Duplicate { get; init; }
    public static CommandResult Ok(JsonObject? data = null) => new() { Success = true, Code = "ok", Data = data ?? new() };
    public static CommandResult Reject(string code, JsonObject? data = null) => new() { Success = false, Code = code, Data = data ?? new() };
}

public sealed record OutboundMessage
{
    public string Id { get; init; } = "";
    public string Kind { get; init; } = "event";
    public string Service { get; init; } = "";
    public string EntityId { get; init; } = "";
    public string Type { get; init; } = "";
    public JsonObject Payload { get; init; } = new();
    public string TraceId { get; init; } = "";
}

public sealed record Transition
{
    public JsonObject State { get; init; } = new();
    public CommandResult Result { get; init; } = CommandResult.Ok();
    public IReadOnlyList<OutboundMessage> Outbox { get; init; } = Array.Empty<OutboundMessage>();
}

public static class WireJson
{
    public static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web);
    public static string Serialize<T>(T value) => JsonSerializer.Serialize(value, Options);
    public static T Deserialize<T>(string json) => JsonSerializer.Deserialize<T>(json, Options) ?? throw new JsonException("Missing message");
}

public sealed record IntegrationEvent
{
    public string EventId { get; init; } = "";
    public string Service { get; init; } = "";
    public string EntityId { get; init; } = "";
    public long Revision { get; init; }
    public string Type { get; init; } = "";
    public JsonObject Payload { get; init; } = new();
}
