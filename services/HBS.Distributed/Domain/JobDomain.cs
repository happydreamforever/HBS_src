using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using HBS.Distributed.Contracts;

namespace HBS.Distributed.Domain;

public sealed partial class DomainRouter
{
    private JsonObject Job(CommandEnvelope command, JsonObject state, DateTimeOffset now, List<OutboundMessage> messages)
    {
        if (command.Type == "replay.store")
        {
            Internal(command, "battle");
            Require(command.SourceEntityId == command.EntityId && Text(command.Payload, "battleId") == command.EntityId, "forbidden");
            Require(command.Payload["commands"] is JsonArray commands && commands.Count <= 4096, "invalid_replay");
            string json = command.Payload.ToJsonString();
            Require(Encoding.UTF8.GetByteCount(json) <= 65536, "replay_too_large");
            Require(state["sha256"] == null, "replay_exists");
            string hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(json)));
            state["battleId"] = command.EntityId; state["sha256"] = hash;
            state["storedAt"] = Unix(now); state["replay"] = command.Payload.DeepClone();
            Event(messages, command, "replay.stored", new JsonObject { ["battleId"] = command.EntityId, ["sha256"] = hash });
            return new JsonObject { ["sha256"] = hash };
        }
        if (command.Type == "npc.generate")
        {
            Internal(command, "player");
            Require(command.SourceEntityId == Text(command.Payload, "playerId"), "forbidden");
            int width = checked((int)Number(command.Payload, "width", 16));
            int height = checked((int)Number(command.Payload, "height", 16));
            int count = checked((int)Number(command.Payload, "count", 8));
            Require(width is >= 4 and <= 64 && height is >= 4 and <= 64 && count >= 0 && count <= Math.Min(128, width * height), "invalid_generation_size");
            // Seed from durable operation identity, not shared mutable RNG. Shuffle
            // a bounded finite grid so saturated maps cannot loop indefinitely.
            byte[] seed = SHA256.HashData(Encoding.UTF8.GetBytes(command.OperationId));
            var random = new Random(BitConverter.ToInt32(seed, 0));
            int[] cells = Enumerable.Range(0, width * height).ToArray();
            for (int i = cells.Length - 1; i > 0; i--) { int j = random.Next(i + 1); (cells[i], cells[j]) = (cells[j], cells[i]); }
            var placements = new JsonArray();
            for (int i = 0; i < count; i++) placements.Add(new JsonObject { ["x"] = cells[i] % width, ["y"] = cells[i] / width });
            state["width"] = width; state["height"] = height; state["placements"] = placements;
            Event(messages, command, "npc.generated", new JsonObject { ["playerId"] = command.SourceEntityId, ["jobId"] = command.EntityId });
            return Copy(state);
        }
        throw new Rejected("unknown_command");
    }
}
