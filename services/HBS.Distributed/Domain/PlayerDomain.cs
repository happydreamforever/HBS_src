using System.Text.Json.Nodes;
using HBS.Distributed.Contracts;

namespace HBS.Distributed.Domain;

public sealed partial class DomainRouter
{
    private JsonObject Player(CommandEnvelope command, JsonObject state, DateTimeOffset now, List<OutboundMessage> messages)
    {
        if (command.Type == "session.open")
        {
            Internal(command, "gateway");
            Require(state["name"] != null, "player_not_found");
            return Copy(state);
        }
        if (command.Type == "player.create")
        {
            Internal(command, "auth");
            if (state["name"] == null)
            {
                state["name"] = Text(command.Payload, "name", 32);
                var resources = new JsonObject();
                foreach (var pair in catalog.StartingResources) resources[pair.Key] = pair.Value;
                state["resources"] = resources;
                var army = new JsonObject(); foreach (var pair in catalog.StartingArmy) army[pair.Key] = pair.Value;
                state["army"] = army;
                var buildings = new JsonObject(); foreach (string type in catalog.Buildings.Keys) buildings[type] = new JsonObject { ["level"] = 0 };
                state["buildings"] = buildings;
                state["victoryPoints"] = 0L;
                PlayerChanged(command, state, messages);
            }
            return Copy(state);
        }
        if (state["name"] == null && command.Type == "player.reserveMembership")
        {
            Internal(command, "alliance");
            string allianceId = Text(command.Payload, "allianceId");
            Require(command.SourceEntityId == allianceId, "forbidden");
            string requestId = Text(command.Payload, "requestId");
            Send(messages, command, "alliance", allianceId, "alliance.membershipRejected", Step(requestId, "rejected"),
                new JsonObject { ["playerId"] = command.EntityId, ["requestId"] = requestId });
            return new JsonObject { ["reserved"] = false };
        }
        if (state["name"] == null && command.Type is "player.reserveBattle" or "player.releaseBattle")
        {
            Internal(command, "battle");
            string battleId = Text(command.Payload, "battleId");
            Require(command.SourceEntityId == battleId, "forbidden");
            string role = command.Type == "player.reserveBattle" ? Text(command.Payload, "role") : "";
            Require(role is "attacker" or "defender" or "", "invalid_role");
            Send(messages, command, "battle", battleId, command.Type == "player.reserveBattle" ? "battle.reservationRejected" : "battle.releaseApplied",
                Step(battleId, command.Type == "player.reserveBattle" ? "reserve-" + role + "-reply" : "released-" + command.EntityId),
                new JsonObject { ["playerId"] = command.EntityId, ["role"] = role });
            return new JsonObject { ["accepted"] = false };
        }
        Require(state["name"] != null, "player_not_found");
        switch (command.Type)
        {
            case "player.get": OwnPlayer(command); return Copy(state);
            case "player.authorize":
            {
                OwnPlayer(command);
                string targetService = Text(command.Payload, "targetService", 32);
                string targetEntity = Text(command.Payload, "targetEntity");
                string targetType = Text(command.Payload, "targetType", 64);
                string targetOperation = Text(command.Payload, "targetOperationId");
                Require(targetService is "alliance" or "battle" && IsPublicCommand(targetService, targetType), "forbidden");
                Require(command.Payload["targetPayload"] is JsonObject, "invalid_target_payload");
                var targetPayload = Copy((JsonObject)command.Payload["targetPayload"]!);
                targetPayload["actorPlayerId"] = command.EntityId;
                Send(messages, command, targetService, targetEntity, targetType, targetOperation, targetPayload);
                return new JsonObject { ["playerId"] = command.EntityId };
            }
            case "player.upgrade":
            {
                OwnPlayer(command);
                Require(state["activeBattle"] == null, "battle_locked");
                string type = Text(command.Payload, "building", 64);
                Require(catalog.Buildings.TryGetValue(type, out var rules), "unknown_building");
                var building = Object(Object(state, "buildings"), type);
                int level = checked((int)Number(building, "level"));
                Require(building["completesAt"] == null, "upgrade_in_progress");
                Require(level >= 0 && level < rules!.Count, "max_level");
                UpgradeRule rule = rules![level];
                Spend(state, "gold", rule.Gold); Spend(state, "wood", rule.Wood);
                building["completesAt"] = Unix(now.AddSeconds(rule.DurationSeconds));
                Event(messages, command, "player.upgradeStarted", new JsonObject { ["playerId"] = command.EntityId,
                    ["building"] = type, ["completesAt"] = building["completesAt"]!.DeepClone() });
                PlayerChanged(command, state, messages);
                return Copy(building);
            }
            case "player.finishUpgrade":
            {
                OwnPlayer(command);
                string type = Text(command.Payload, "building", 64);
                Require(catalog.Buildings.ContainsKey(type), "unknown_building");
                var building = Object(Object(state, "buildings"), type);
                if (command.Internal)
                {
                    Internal(command, "scheduler");
                    long expected = Number(command.Payload, "expectedCompletesAt");
                    Require(expected > 0, "invalid_expected_timer");
                    // A completed upgrade's timer can arrive after another upgrade
                    // started. It must neither finish nor block that newer timer.
                    if (building["completesAt"] == null || Number(building, "completesAt") != expected)
                        return Copy(building);
                }
                Require(building["completesAt"] != null, "no_upgrade");
                Require(Number(building, "completesAt") <= Unix(now), "upgrade_not_due");
                building["level"] = checked(Number(building, "level") + 1);
                building.Remove("completesAt");
                PlayerChanged(command, state, messages);
                return Copy(building);
            }
            case "player.reserveMembership":
            {
                Internal(command, "alliance");
                string allianceId = Text(command.Payload, "allianceId");
                Require(command.SourceEntityId == allianceId, "forbidden");
                string requestId = Text(command.Payload, "requestId");
                long expiresAt = Number(command.Payload, "expiresAt");
                var cancelled = Object(state, "cancelledMemberships");
                foreach (string key in cancelled.Where(pair => pair.Value!.GetValue<long>() < Unix(now)).Select(pair => pair.Key).ToArray()) cancelled.Remove(key);
                bool reserved = Value(state, "allianceId") == "" && Value(state, "pendingAllianceId") == ""
                    && expiresAt > Unix(now) && expiresAt <= Unix(now.AddHours(1)) && cancelled[requestId] == null;
                if (reserved)
                { state["pendingAllianceId"] = allianceId; state["membershipRequestId"] = requestId; state["pendingAllianceExpiresAt"] = expiresAt; }
                Send(messages, command, "alliance", allianceId, reserved ? "alliance.membershipReserved" : "alliance.membershipRejected",
                    Step(requestId, reserved ? "reserved" : "rejected"), new JsonObject { ["playerId"] = command.EntityId,
                        ["requestId"] = requestId, ["name"] = Value(state, "name"), ["victoryPoints"] = Number(state, "victoryPoints") });
                return new JsonObject { ["reserved"] = reserved };
            }
            case "player.commitMembership":
            case "player.cancelMembership":
            case "player.clearMembership":
            {
                Internal(command, "alliance");
                string allianceId = Text(command.Payload, "allianceId");
                Require(command.SourceEntityId == allianceId, "forbidden");
                string requestId = Text(command.Payload, "requestId");
                long expiresAt = Number(command.Payload, "expiresAt", Unix(now.AddMinutes(5)));
                if (command.Type != "player.commitMembership" && expiresAt > Unix(now)) Object(state, "cancelledMemberships")[requestId] = expiresAt;
                if (command.Type == "player.clearMembership" && Value(state, "allianceId") == allianceId
                    && Value(state, "allianceMembershipRequestId") == requestId)
                { state.Remove("allianceId"); state.Remove("allianceMembershipRequestId"); }
                if (Value(state, "pendingAllianceId") == allianceId && Value(state, "membershipRequestId") == requestId)
                {
                    if (command.Type == "player.commitMembership")
                    { state["allianceId"] = allianceId; state["allianceMembershipRequestId"] = requestId; }
                    state.Remove("pendingAllianceId"); state.Remove("membershipRequestId"); state.Remove("pendingAllianceExpiresAt");
                }
                PlayerChanged(command, state, messages);
                return new JsonObject();
            }
            case "player.reserveBattle": return ReserveBattle(command, state, now, messages);
            case "player.releaseBattle": return ReleaseBattle(command, state, now, messages);
            case "player.settleBattle": return SettleBattle(command, state, now, messages);
            default: throw new Rejected("unknown_command");
        }
    }

    private static void Spend(JsonObject state, string resource, long amount)
    {
        var resources = Object(state, "resources");
        long balance = Number(resources, resource);
        Require(amount >= 0 && balance >= amount, "insufficient_resources");
        resources[resource] = checked(balance - amount);
    }
    private static void Credit(JsonObject state, string resource, long amount)
    {
        Require(amount >= 0, "invalid_credit");
        var resources = Object(state, "resources");
        resources[resource] = checked(Number(resources, resource) + amount);
    }
    private static void PlayerChanged(CommandEnvelope command, JsonObject state, List<OutboundMessage> messages)
    {
        Event(messages, command, "player.changed", new JsonObject { ["playerId"] = command.EntityId,
            ["name"] = Value(state, "name"), ["victoryPoints"] = Number(state, "victoryPoints"),
            ["allianceId"] = Value(state, "allianceId"), ["megabaseScore"] = Number(state, "megabaseScore") });
    }

    private JsonObject ReserveBattle(CommandEnvelope command, JsonObject state, DateTimeOffset now, List<OutboundMessage> messages)
    {
        Internal(command, "battle");
        string battleId = Text(command.Payload, "battleId");
        Require(command.SourceEntityId == battleId, "forbidden");
        string role = Text(command.Payload, "role");
        Require(role is "attacker" or "defender", "invalid_role");
        long expiresAt = Number(command.Payload, "expiresAt");
        var cancellations = Object(state, "cancelledBattles");
        foreach (string key in cancellations.Where(pair => pair.Value!.GetValue<long>() < Unix(now)).Select(pair => pair.Key).ToArray()) cancellations.Remove(key);
        bool accepted = state["activeBattle"] == null && cancellations[battleId] == null && expiresAt > Unix(now)
            && expiresAt <= Unix(now.AddSeconds(catalog.BattleLifetimeSeconds + 5))
            && (role != "attacker" || Number(Object(state, "resources"), "gold") >= catalog.AttackGoldCost);
        if (accepted)
        {
            if (role == "attacker") Spend(state, "gold", catalog.AttackGoldCost);
            state["activeBattle"] = new JsonObject { ["battleId"] = battleId, ["role"] = role, ["expiresAt"] = expiresAt,
                ["goldCost"] = role == "attacker" ? catalog.AttackGoldCost : 0 };
        }
        Send(messages, command, "battle", battleId, accepted ? "battle.reservationAccepted" : "battle.reservationRejected",
            Step(battleId, "reserve-" + role + "-reply"), new JsonObject { ["playerId"] = command.EntityId, ["role"] = role,
                ["snapshot"] = accepted ? CombatSnapshot(state) : null });
        if (accepted) PlayerChanged(command, state, messages);
        return new JsonObject { ["accepted"] = accepted };
    }

    private JsonObject CombatSnapshot(JsonObject state)
    {
        long defense = 10;
        foreach (var pair in Object(state, "buildings"))
        {
            int level = checked((int)Number((JsonObject)pair.Value!, "level"));
            if (level > 0 && catalog.Buildings.TryGetValue(pair.Key, out var rules)) defense = checked(defense + rules[Math.Min(level, rules.Count) - 1].Defense);
        }
        return new JsonObject { ["name"] = Value(state, "name"), ["army"] = Object(state, "army").DeepClone(), ["defense"] = defense,
            ["buildings"] = Object(state, "buildings").DeepClone(), ["allianceId"] = Value(state, "allianceId") };
    }

    private JsonObject ReleaseBattle(CommandEnvelope command, JsonObject state, DateTimeOffset now, List<OutboundMessage> messages)
    {
        Internal(command, "battle");
        string battleId = Text(command.Payload, "battleId");
        Require(command.SourceEntityId == battleId, "forbidden");
        long expiresAt = Number(command.Payload, "expiresAt");
        if (expiresAt > Unix(now)) Object(state, "cancelledBattles")[battleId] = expiresAt;
        if (state["activeBattle"] is JsonObject reservation && Value(reservation, "battleId") == battleId)
        {
            Credit(state, "gold", Number(reservation, "goldCost"));
            state.Remove("activeBattle");
            PlayerChanged(command, state, messages);
        }
        Send(messages, command, "battle", battleId, "battle.releaseApplied", Step(battleId, "released-" + command.EntityId), Identity(command.EntityId));
        return new JsonObject();
    }

    private JsonObject SettleBattle(CommandEnvelope command, JsonObject state, DateTimeOffset now, List<OutboundMessage> messages)
    {
        Internal(command, "battle");
        string battleId = Text(command.Payload, "battleId");
        Require(command.SourceEntityId == battleId, "forbidden");
        Require(state["activeBattle"] is JsonObject, "missing_reservation");
        var reservation = (JsonObject)state["activeBattle"]!;
        Require(Value(reservation, "battleId") == battleId, "wrong_reservation");
        bool won = command.Payload["won"]!.GetValue<bool>();
        if (Value(reservation, "role") == "attacker" && won)
        {
            Credit(state, "gold", catalog.VictoryGold);
            state["victoryPoints"] = checked(Number(state, "victoryPoints") + catalog.VictoryPoints);
        }
        else if (Value(reservation, "role") == "defender" && won)
        {
            var resources = Object(state, "resources");
            resources["gold"] = Math.Max(0, Number(resources, "gold") - catalog.DefenderGoldLoss);
            state["victoryPoints"] = Math.Max(0, Number(state, "victoryPoints") - catalog.VictoryPoints);
        }
        state.Remove("activeBattle");
        Send(messages, command, "battle", battleId, "battle.effectApplied", Step(battleId, "settled-" + command.EntityId), Identity(command.EntityId));
        PlayerChanged(command, state, messages);
        return new JsonObject();
    }
}
