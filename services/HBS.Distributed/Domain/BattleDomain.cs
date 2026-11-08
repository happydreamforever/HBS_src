using System.Text.Json.Nodes;
using HBS.Distributed.Contracts;

namespace HBS.Distributed.Domain;

public sealed partial class DomainRouter
{
    private JsonObject Battle(CommandEnvelope command, JsonObject state, DateTimeOffset now, List<OutboundMessage> messages)
    {
        if (command.Type == "battle.start")
        {
            Require(state["status"] == null, "battle_exists");
            string attacker = Actor(command);
            string defender = Text(command.Payload, "defenderPlayerId");
            Require(attacker != defender, "self_attack");
            state["attackerId"] = attacker; state["defenderId"] = defender;
            state["status"] = "reserving";
            state["expiresAt"] = Unix(now.AddSeconds(catalog.BattleLifetimeSeconds));
            Event(messages, command, "battle.started", new JsonObject { ["battleId"] = command.EntityId, ["attackerId"] = attacker,
                ["defenderId"] = defender, ["expiresAt"] = Number(state, "expiresAt") });
            foreach (string role in new[] { "attacker", "defender" })
                Send(messages, command, "player", role == "attacker" ? attacker : defender, "player.reserveBattle",
                    Step(command.EntityId, "reserve-" + role), new JsonObject { ["battleId"] = command.EntityId,
                        ["role"] = role, ["expiresAt"] = Number(state, "expiresAt") });
            return BattleView(state);
        }
        Require(state["status"] != null, "battle_not_found");
        string status = Value(state, "status");
        switch (command.Type)
        {
            case "battle.get":
                Require(Actor(command) == Value(state, "attackerId") || Actor(command) == Value(state, "defenderId"), "forbidden");
                if (Number(state, "expiresAt") <= Unix(now) && status is "reserving" or "ready" or "awaitingValidation")
                    AbortBattle(command, state, messages, "expired");
                return BattleView(state);
            case "battle.reservationAccepted":
            case "battle.reservationRejected":
            {
                Internal(command, "player");
                string role = Text(command.Payload, "role");
                Require(role is "attacker" or "defender", "invalid_role");
                string player = Value(state, role == "attacker" ? "attackerId" : "defenderId");
                Require(command.SourceEntityId == player && Text(command.Payload, "playerId") == player, "forbidden");
                if (status is "aborting" or "aborted")
                {
                    if (command.Type == "battle.reservationAccepted") ReleaseParticipant(command, state, messages, player);
                    return BattleView(state);
                }
                Require(status == "reserving", "invalid_battle_state");
                if (command.Type == "battle.reservationRejected" || Number(state, "expiresAt") <= Unix(now))
                    AbortBattle(command, state, messages, command.Type == "battle.reservationRejected" ? "reservation_rejected" : "expired");
                else
                {
                    Require(command.Payload["snapshot"] is JsonObject, "missing_snapshot");
                    state[role + "Snapshot"] = command.Payload["snapshot"]!.DeepClone();
                    if (state["attackerSnapshot"] != null && state["defenderSnapshot"] != null)
                    {
                        state["status"] = "ready";
                        Event(messages, command, "battle.ready", new JsonObject { ["battleId"] = command.EntityId,
                            ["attackerId"] = Value(state, "attackerId"), ["defenderId"] = Value(state, "defenderId"),
                            ["expiresAt"] = Number(state, "expiresAt") });
                    }
                }
                return BattleView(state);
            }
            case "battle.finish":
            {
                Require(Actor(command) == Value(state, "attackerId"), "forbidden");
                Require(status == "ready", "battle_not_ready");
                Require(Number(state, "expiresAt") > Unix(now), "battle_expired");
                Require(command.Payload["replay"] is JsonArray replay && replay.Count <= 4096, "invalid_replay");
                Require(System.Text.Encoding.UTF8.GetByteCount(command.Payload["replay"]!.ToJsonString()) <= 32000, "replay_too_large");
                state["status"] = "awaitingValidation";
                state["replayId"] = command.EntityId;
                Send(messages, command, "jobs", command.EntityId, "replay.store", Step(command.EntityId, "store-replay"),
                    new JsonObject { ["battleId"] = command.EntityId, ["commands"] = command.Payload["replay"]!.DeepClone(),
                        ["attackerSnapshot"] = state["attackerSnapshot"]!.DeepClone(), ["defenderSnapshot"] = state["defenderSnapshot"]!.DeepClone() });
                Event(messages, command, "battle.validationRequested", new JsonObject { ["battleId"] = command.EntityId,
                    ["attackerId"] = Value(state, "attackerId"), ["defenderId"] = Value(state, "defenderId"),
                    ["replayId"] = command.EntityId, ["expiresAt"] = Number(state, "expiresAt") });
                return BattleView(state);
            }
            case "battle.validated":
            {
                Internal(command, "combat");
                Require(command.SourceEntityId == command.EntityId, "forbidden");
                Require(status == "awaitingValidation", "not_awaiting_validation");
                if (Number(state, "expiresAt") <= Unix(now)) { AbortBattle(command, state, messages, "validation_expired"); return BattleView(state); }
                bool valid = command.Payload["valid"]!.GetValue<bool>();
                if (!valid) { AbortBattle(command, state, messages, "invalid_replay"); return BattleView(state); }
                bool won = command.Payload["won"]!.GetValue<bool>();
                state["won"] = won; state["status"] = "settling";
                foreach (string key in new[] { "attackerId", "defenderId" })
                    Send(messages, command, "player", Value(state, key), "player.settleBattle", Step(command.EntityId, "settle-" + key),
                        new JsonObject { ["battleId"] = command.EntityId, ["won"] = won });
                return BattleView(state);
            }
            case "battle.effectApplied":
            {
                Internal(command, "player");
                string player = Text(command.Payload, "playerId");
                Require(command.SourceEntityId == player && (player == Value(state, "attackerId") || player == Value(state, "defenderId")), "forbidden");
                Require(status == "settling", "not_settling");
                Object(state, "applied")[player] = true;
                if (Object(state, "applied").Count == 2)
                {
                    state["status"] = "completed";
                    Event(messages, command, "battle.completed", new JsonObject { ["battleId"] = command.EntityId,
                        ["attackerId"] = Value(state, "attackerId"), ["defenderId"] = Value(state, "defenderId"), ["won"] = state["won"]!.DeepClone() });
                    string alliance = Value((JsonObject)state["attackerSnapshot"]!, "allianceId");
                    if (state["won"]!.GetValue<bool>() && alliance != "")
                        Send(messages, command, "alliance", alliance, "alliance.recordVictory", Step(command.EntityId, "alliance-victory"),
                            new JsonObject { ["playerId"] = Value(state, "attackerId") });
                }
                return BattleView(state);
            }
            case "battle.releaseApplied":
            {
                Internal(command, "player");
                string player = Text(command.Payload, "playerId");
                Require(command.SourceEntityId == player && (player == Value(state, "attackerId") || player == Value(state, "defenderId")), "forbidden");
                Require(status is "aborting" or "aborted", "not_aborting");
                Object(state, "released")[player] = true;
                if (Object(state, "released").Count == 2) state["status"] = "aborted";
                return BattleView(state);
            }
            case "battle.expire":
                Internal(command, "scheduler");
                if (status is "completed" or "aborted" or "settling" or "aborting") return BattleView(state);
                Require(Number(state, "expiresAt") <= Unix(now), "not_expired");
                if (status is "reserving" or "ready" or "awaitingValidation") AbortBattle(command, state, messages, "expired");
                return BattleView(state);
            default: throw new Rejected("unknown_command");
        }
    }

    private static JsonObject BattleView(JsonObject state) => new() { ["status"] = Value(state, "status"),
        ["attackerId"] = Value(state, "attackerId"), ["defenderId"] = Value(state, "defenderId"),
        ["expiresAt"] = Number(state, "expiresAt"), ["reason"] = Value(state, "reason"), ["replayId"] = Value(state, "replayId"),
        ["won"] = state["won"]?.DeepClone() };

    private static void AbortBattle(CommandEnvelope command, JsonObject state, List<OutboundMessage> messages, string reason)
    {
        state["status"] = "aborting"; state["reason"] = reason;
        ReleaseParticipant(command, state, messages, Value(state, "attackerId"));
        ReleaseParticipant(command, state, messages, Value(state, "defenderId"));
        Event(messages, command, "battle.aborted", new JsonObject { ["battleId"] = command.EntityId, ["reason"] = reason });
    }

    private static void ReleaseParticipant(CommandEnvelope command, JsonObject state, List<OutboundMessage> messages, string player)
    {
        Send(messages, command, "player", player, "player.releaseBattle", Step(command.EntityId, "release-" + player),
            new JsonObject { ["battleId"] = command.EntityId, ["expiresAt"] = Number(state, "expiresAt") });
    }
}
