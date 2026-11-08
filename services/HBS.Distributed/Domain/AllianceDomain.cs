using System.Text.Json.Nodes;
using HBS.Distributed.Contracts;

namespace HBS.Distributed.Domain;

public sealed partial class DomainRouter
{
    private JsonObject Alliance(CommandEnvelope command, JsonObject state, DateTimeOffset now, List<OutboundMessage> messages)
    {
        if (command.Type == "alliance.create")
        {
            string actor = Actor(command);
            Require(state["name"] == null, "alliance_exists");
            state["name"] = Text(command.Payload, "name", 32);
            state["description"] = command.Payload["description"]?.GetValue<string>() ?? "";
            Require(Value(state, "description").Length <= 256, "description_too_long");
            state["members"] = new JsonObject(); state["pendingJoins"] = new JsonObject();
            state["intel"] = 0L; state["status"] = "forming";
            BeginJoin(command, state, now, messages, actor, true);
            return new JsonObject { ["status"] = "pending" };
        }
        Require(state["name"] != null, "alliance_not_found");
        var members = Object(state, "members");
        var pending = Object(state, "pendingJoins");
        switch (command.Type)
        {
            case "alliance.get":
                return new JsonObject { ["name"] = Value(state, "name"), ["description"] = Value(state, "description"),
                    ["members"] = members.DeepClone(), ["status"] = Value(state, "status"), ["intel"] = Number(state, "intel"),
                    ["chat"] = members[Actor(command)] != null ? Array(state, "chat").DeepClone() : new JsonArray(), ["mission"] = state["mission"]?.DeepClone() };
            case "alliance.join":
            {
                Require(Value(state, "status") == "active", "alliance_unavailable");
                string actor = Actor(command);
                Require(members[actor] == null && pending[actor] == null, "already_joined_or_pending");
                BeginJoin(command, state, now, messages, actor, false);
                return new JsonObject { ["status"] = "pending" };
            }
            case "alliance.membershipReserved":
            case "alliance.membershipRejected":
            {
                Internal(command, "player");
                string player = Text(command.Payload, "playerId");
                string requestId = Text(command.Payload, "requestId");
                Require(command.SourceEntityId == player, "forbidden");
                if (pending[player] is not JsonObject request || Value(request, "requestId") != requestId)
                {
                    if (command.Type == "alliance.membershipReserved")
                        Send(messages, command, "player", player, "player.cancelMembership", Step(requestId, "cancel-stale"),
                            new JsonObject { ["allianceId"] = command.EntityId, ["requestId"] = requestId });
                    return new JsonObject();
                }
                bool founder = request["founder"]!.GetValue<bool>();
                pending.Remove(player);
                long expiresAt = Number(request, "expiresAt");
                bool accepted = command.Type == "alliance.membershipReserved" && members.Count < catalog.MaxAllianceMembers && expiresAt > Unix(now);
                if (accepted)
                {
                    members[player] = new JsonObject { ["name"] = Text(command.Payload, "name", 32), ["role"] = founder ? "leader" : "member",
                        ["victoryPoints"] = Number(command.Payload, "victoryPoints"), ["requestId"] = requestId, ["expiresAt"] = expiresAt };
                    state["status"] = "active";
                }
                else if (founder) state["status"] = "abandoned";
                Send(messages, command, "player", player, accepted ? "player.commitMembership" : "player.cancelMembership",
                    Step(requestId, accepted ? "commit-member" : "cancel-member"), new JsonObject { ["allianceId"] = command.EntityId, ["requestId"] = requestId, ["expiresAt"] = expiresAt });
                Event(messages, command, "alliance.membershipChanged", new JsonObject { ["allianceId"] = command.EntityId,
                    ["playerId"] = player, ["joined"] = accepted });
                return new JsonObject { ["joined"] = accepted };
            }
            case "alliance.leave":
            {
                string actor = Actor(command);
                Require(members[actor] is JsonObject, "not_a_member");
                Require(Value((JsonObject)members[actor]!, "role") != "leader" || members.Count == 1, "transfer_leadership_first");
                var leaving = Copy((JsonObject)members[actor]!);
                members.Remove(actor);
                if (members.Count == 0) state["status"] = "closed";
                Send(messages, command, "player", actor, "player.clearMembership", Step(command.OperationId, "clear-member"),
                    new JsonObject { ["allianceId"] = command.EntityId, ["requestId"] = Value(leaving, "requestId"),
                        ["expiresAt"] = Number(leaving, "expiresAt") });
                Event(messages, command, "alliance.membershipChanged", new JsonObject { ["allianceId"] = command.EntityId,
                    ["playerId"] = actor, ["joined"] = false });
                return new JsonObject();
            }
            case "alliance.setRole":
            {
                string actor = Actor(command);
                Require(members[actor] is JsonObject member && Value(member, "role") == "leader", "forbidden");
                string target = Text(command.Payload, "playerId");
                string role = Text(command.Payload, "role");
                Require(target != actor && members[target] is JsonObject, "invalid_member");
                Require(role is "member" or "officer" or "leader", "invalid_role");
                if (role == "leader") ((JsonObject)members[actor]!)["role"] = "officer";
                ((JsonObject)members[target]!)["role"] = role;
                return new JsonObject();
            }
            case "alliance.chat":
            {
                string actor = Actor(command);
                Require(members[actor] != null, "not_a_member");
                string text = Text(command.Payload, "text", 512);
                var entry = new JsonObject { ["id"] = command.OperationId, ["playerId"] = actor, ["text"] = text, ["at"] = Unix(now) };
                var chat = Array(state, "chat"); chat.Add(entry);
                while (chat.Count > 100) chat.RemoveAt(0);
                Event(messages, command, "alliance.chatPosted", Copy(entry));
                return Copy(entry);
            }
            case "alliance.startMission":
            {
                string actor = Actor(command);
                Require(members[actor] is JsonObject member && Value(member, "role") is "leader" or "officer", "forbidden");
                Require(Number(state, "intel") >= 1, "insufficient_intel");
                Require(state["mission"] == null || Value((JsonObject)state["mission"]!, "status") == "completed", "mission_in_progress");
                state["intel"] = Number(state, "intel") - 1;
                state["mission"] = new JsonObject { ["id"] = command.OperationId, ["status"] = "active", ["progress"] = 0L, ["target"] = 10L };
                return Copy((JsonObject)state["mission"]!);
            }
            case "alliance.recordVictory":
            {
                Internal(command, "battle");
                string player = Text(command.Payload, "playerId");
                Require(members[player] != null, "not_a_member");
                state["intel"] = Math.Min(1000, checked(Number(state, "intel") + 1));
                if (state["mission"] is JsonObject mission && Value(mission, "status") == "active")
                {
                    mission["progress"] = checked(Number(mission, "progress") + 1);
                    if (Number(mission, "progress") >= Number(mission, "target")) mission["status"] = "completed";
                }
                return new JsonObject();
            }
            default: throw new Rejected("unknown_command");
        }
    }

    private void BeginJoin(CommandEnvelope command, JsonObject state, DateTimeOffset now, List<OutboundMessage> messages, string player, bool founder)
    {
        var members = Object(state, "members"); var pending = Object(state, "pendingJoins");
        Require(members.Count + pending.Count < catalog.MaxAllianceMembers, "alliance_full");
        long expiresAt = Unix(now.AddMinutes(5));
        pending[player] = new JsonObject { ["requestId"] = command.OperationId, ["founder"] = founder, ["expiresAt"] = expiresAt };
        Send(messages, command, "player", player, "player.reserveMembership", Step(command.OperationId, "reserve-member"),
            new JsonObject { ["allianceId"] = command.EntityId, ["requestId"] = command.OperationId, ["expiresAt"] = expiresAt });
    }
}
