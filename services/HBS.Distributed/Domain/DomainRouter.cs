using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using HBS.Distributed.Contracts;

namespace HBS.Distributed.Domain;

public sealed partial class DomainRouter
{
    private readonly DomainCatalog catalog;
    public DomainRouter(DomainCatalog? catalog = null)
    {
        this.catalog = catalog ?? new DomainCatalog();
        this.catalog.Validate();
    }

    public static bool IsPublicCommand(string service, string type) => service switch
    {
        "player" => type is "player.get" or "player.upgrade" or "player.finishUpgrade",
        "alliance" => type is "alliance.get" or "alliance.create" or "alliance.join" or "alliance.leave" or "alliance.chat" or "alliance.setRole" or "alliance.startMission",
        "battle" => type is "battle.start" or "battle.get" or "battle.finish",
        _ => false
    };

    public Transition Handle(CommandEnvelope command, JsonObject state, DateTimeOffset now)
    {
        var next = (JsonObject)state.DeepClone();
        var messages = new List<OutboundMessage>();
        try
        {
            if (command.EntityId.Length is < 1 or > 128 || command.OperationId.Length is < 1 or > 200)
                return Reject(state, "invalid_identity");
            if (command.Service is "alliance" or "battle" && IsPublicCommand(command.Service, command.Type))
            {
                Internal(command, "player");
                Require(command.SourceEntityId == Actor(command), "forbidden");
            }
            JsonObject result = command.Service switch
            {
                "player" => Player(command, next, now, messages),
                "alliance" => Alliance(command, next, now, messages),
                "battle" => Battle(command, next, now, messages),
                "jobs" => Job(command, next, now, messages),
                _ => throw new Rejected("unknown_service")
            };
            return new Transition { State = next, Result = CommandResult.Ok(result), Outbox = messages };
        }
        catch (Rejected error) { return Reject(state, error.Code); }
        catch (Exception error) when (error is FormatException or InvalidOperationException or JsonException or OverflowException or ArgumentOutOfRangeException)
        { return Reject(state, "invalid_payload"); }
    }

    private static Transition Reject(JsonObject state, string code) => new() { State = (JsonObject)state.DeepClone(), Result = CommandResult.Reject(code) };
    private sealed class Rejected(string code) : Exception(code) { public string Code { get; } = code; }
    private static void Require(bool condition, string code) { if (!condition) throw new Rejected(code); }
    private static string Text(JsonObject value, string key, int maximum = 128)
    {
        string text = value[key]?.GetValue<string>() ?? "";
        Require(text.Length is > 0 && text.Length <= maximum, "invalid_" + key);
        return text;
    }
    private static string Actor(CommandEnvelope command) => Text(command.Payload, "actorPlayerId");
    private static void OwnPlayer(CommandEnvelope command) => Require(Actor(command) == command.EntityId, "forbidden");
    private static void Internal(CommandEnvelope command, string source)
    {
        Require(command.Internal && command.SourceService == source && !string.IsNullOrWhiteSpace(command.SourceEntityId), "forbidden");
    }
    private static JsonObject Object(JsonObject state, string key)
    {
        if (state[key] == null) { var created = new JsonObject(); state[key] = created; return created; }
        return state[key] as JsonObject ?? throw new Rejected("invalid_state");
    }
    private static JsonArray Array(JsonObject state, string key)
    {
        if (state[key] == null) { var created = new JsonArray(); state[key] = created; return created; }
        return state[key] as JsonArray ?? throw new Rejected("invalid_state");
    }
    private static long Number(JsonObject value, string key, long fallback = 0)
    {
        if (value[key] == null) return fallback;
        if (value[key] is JsonValue number)
        {
            if (number.TryGetValue<long>(out long wide)) return wide;
            if (number.TryGetValue<int>(out int narrow)) return narrow;
        }
        throw new Rejected("invalid_" + key);
    }
    private static string Value(JsonObject value, string key, string fallback = "") => value[key]?.GetValue<string>() ?? fallback;
    private static JsonObject Copy(JsonObject source) => (JsonObject)source.DeepClone();
    private static long Unix(DateTimeOffset time) => time.ToUnixTimeMilliseconds();
    private static string Step(string workflow, string step)
    {
        string identity = workflow + ":" + step;
        return identity.Length <= 128 ? identity : Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(identity)));
    }
    private static void Send(List<OutboundMessage> messages, CommandEnvelope source, string service, string entity, string type, string operationId, JsonObject payload)
    {
        messages.Add(new OutboundMessage { Id = operationId, Kind = "command", Service = service, EntityId = entity, Type = type,
            Payload = payload, TraceId = source.TraceId });
    }
    private static void Event(List<OutboundMessage> messages, CommandEnvelope source, string type, JsonObject payload)
    {
        messages.Add(new OutboundMessage { Id = Step(source.OperationId, type), Kind = "event", Service = source.Service,
            EntityId = source.EntityId, Type = type, Payload = payload, TraceId = source.TraceId });
    }
    private static JsonObject Identity(string playerId) => new() { ["playerId"] = playerId };
}
