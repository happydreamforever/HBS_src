using System.Text.Json.Nodes;
using HBS.Distributed.Contracts;
using HBS.Distributed.Domain;

namespace HBS.Distributed.Tests;

public static class DomainChecks
{
    public static void Run()
    {
        var driver = new Driver();
        var denied = driver.Call("player", "1", "session.open", new() { ["name"] = "forged" }, source: "gateway", sourceEntity: "gw");
        Check(!denied.Success && denied.Code == "player_not_found", "Session open cannot provision a player");
        driver.Create("1", "Alice"); driver.Create("2", "Bob"); driver.Create("3", "Carol");
        Check(driver.State("player", "1")["name"]!.GetValue<string>() == "Alice", "Trusted provisioning succeeds");
        var forged = driver.Call("player", "4", "player.create", new() { ["name"] = "forged" }, source: "gateway", sourceEntity: "gw");
        Check(!forged.Success, "Gateway cannot provision state");
        var foreign = driver.Call("player", "1", "player.upgrade", new() { ["actorPlayerId"] = "2", ["building"] = "hq" });
        Check(!foreign.Success && foreign.Code == "forbidden", "A player cannot change another home");
        var upgrade = driver.Call("player", "1", "player.upgrade", new() { ["actorPlayerId"] = "1", ["building"] = "hq", ["goldCost"] = 0 });
        Check(upgrade.Success && driver.Resources("1") == 900, "Upgrade uses server catalog cost");
        var early = driver.Call("player", "1", "player.finishUpgrade", new() { ["actorPlayerId"] = "1", ["building"] = "hq" });
        Check(!early.Success && early.Code == "upgrade_not_due", "Early completion is rejected");
        driver.Now = driver.Now.AddMinutes(2);
        Check(driver.Call("player", "1", "player.finishUpgrade", new() { ["actorPlayerId"] = "1", ["building"] = "hq" }).Success,
            "Due upgrade completes");
        Check(driver.State("player", "1")["buildings"]!["hq"]!["level"]!.GetValue<long>() == 1, "Upgrade advances exactly one level");
        var timerDriver = new Driver(); timerDriver.Create("timer-player", "Timer");
        timerDriver.Call("player", "timer-player", "player.upgrade", new() { ["actorPlayerId"] = "timer-player", ["building"] = "hq" });
        long oldDue = timerDriver.State("player", "timer-player")["buildings"]!["hq"]!["completesAt"]!.GetValue<long>();
        timerDriver.Now = timerDriver.Now.AddMinutes(2);
        timerDriver.Call("player", "timer-player", "player.finishUpgrade", new() { ["actorPlayerId"] = "timer-player", ["building"] = "hq" });
        var alreadyFinished = timerDriver.Call("player", "timer-player", "player.finishUpgrade", new()
            { ["actorPlayerId"] = "timer-player", ["building"] = "hq", ["expectedCompletesAt"] = oldDue }, source: "scheduler", sourceEntity: "old-timer-absent");
        Check(alreadyFinished.Success, "Delayed timer for a completed upgrade is a successful no-op");
        timerDriver.Call("player", "timer-player", "player.upgrade", new() { ["actorPlayerId"] = "timer-player", ["building"] = "hq" });
        long newerDue = timerDriver.State("player", "timer-player")["buildings"]!["hq"]!["completesAt"]!.GetValue<long>();
        long newerGold = timerDriver.Resources("timer-player");
        var staleTimer = timerDriver.Call("player", "timer-player", "player.finishUpgrade", new()
            { ["actorPlayerId"] = "timer-player", ["building"] = "hq", ["expectedCompletesAt"] = oldDue }, source: "scheduler", sourceEntity: "old-timer-late");
        Check(staleTimer.Success && timerDriver.State("player", "timer-player")["buildings"]!["hq"]!["completesAt"]!.GetValue<long>() == newerDue,
            "Old upgrade timer cannot finish or block a newer upgrade");
        Check(timerDriver.Resources("timer-player") == newerGold
            && timerDriver.State("player", "timer-player")["buildings"]!["hq"]!["level"]!.GetValue<long>() == 1,
            "Stale upgrade timer preserves resources and level");
        var unidentifiedTimer = timerDriver.Call("player", "timer-player", "player.finishUpgrade", new()
            { ["actorPlayerId"] = "timer-player", ["building"] = "hq" }, source: "scheduler", sourceEntity: "missing-deadline");
        Check(!unidentifiedTimer.Success && unidentifiedTimer.Code == "invalid_expected_timer", "Internal timer requires positive expected completion time");
        var earlyTimer = timerDriver.Call("player", "timer-player", "player.finishUpgrade", new()
            { ["actorPlayerId"] = "timer-player", ["building"] = "hq", ["expectedCompletesAt"] = newerDue }, source: "scheduler", sourceEntity: "new-timer-early");
        Check(!earlyTimer.Success && earlyTimer.Code == "upgrade_not_due", "Matching timer still requires due time");
        timerDriver.Now = timerDriver.Now.AddMinutes(3);
        Check(timerDriver.Call("player", "timer-player", "player.finishUpgrade", new()
            { ["actorPlayerId"] = "timer-player", ["building"] = "hq", ["expectedCompletesAt"] = newerDue }, source: "scheduler", sourceEntity: "new-timer-due").Success,
            "Matching due timer completes the newer upgrade");

        Check(driver.Call("alliance", "a", "alliance.create", new() { ["actorPlayerId"] = "1", ["name"] = "Alpha" }).Success,
            "Alliance creation reserves canonical player membership");
        Check(driver.State("player", "1")["allianceId"]!.GetValue<string>() == "a", "Membership saga commits player projection");
        driver.Call("alliance", "b", "alliance.create", new() { ["actorPlayerId"] = "1", ["name"] = "Beta" });
        Check(driver.State("alliance", "b")["status"]!.GetValue<string>() == "abandoned", "Player cannot join two independent alliances");
        driver.Call("alliance", "a", "alliance.join", new() { ["actorPlayerId"] = "2" });
        var leaderLeave = driver.Call("alliance", "a", "alliance.leave", new() { ["actorPlayerId"] = "1" });
        Check(!leaderLeave.Success && leaderLeave.Code == "transfer_leadership_first", "Leader cannot orphan members");
        driver.Call("alliance", "a", "alliance.setRole", new() { ["actorPlayerId"] = "1", ["playerId"] = "2", ["role"] = "leader" });
        driver.Call("alliance", "a", "alliance.leave", new() { ["actorPlayerId"] = "1" });
        Check(driver.State("player", "1")["allianceId"] == null, "Leave clears canonical player membership");
        for (int i = 0; i < 102; i++) driver.Call("alliance", "a", "alliance.chat", new() { ["actorPlayerId"] = "2", ["text"] = "message" });
        Check(((JsonArray)driver.State("alliance", "a")["chat"]!).Count == 100, "Chat history is bounded");
        var nonmember = driver.Call("alliance", "a", "alliance.chat", new() { ["actorPlayerId"] = "3", ["text"] = "injected" });
        Check(!nonmember.Success, "Nonmembers cannot post chat");
        var mission = driver.Call("alliance", "a", "alliance.startMission", new() { ["actorPlayerId"] = "2" });
        Check(!mission.Success && mission.Code == "insufficient_intel", "Missions require earned intel");

        long goldBefore = driver.Resources("1");
        Check(driver.Call("battle", "fight", "battle.start", new() { ["actorPlayerId"] = "1", ["defenderPlayerId"] = "2" }).Success,
            "Battle reservation workflow starts");
        Check(driver.State("battle", "fight")["status"]!.GetValue<string>() == "ready", "Both reservations make battle ready");
        Check(driver.Resources("1") == goldBefore - 10, "Attacker cost reserved once");
        var forbidden = driver.Call("battle", "fight", "battle.validated", new() { ["valid"] = true, ["won"] = true }, source: "player", sourceEntity: "1");
        Check(!forbidden.Success && forbidden.Code == "forbidden", "Player cannot forge trusted combat validation");
        driver.Call("battle", "fight", "battle.finish", new() { ["actorPlayerId"] = "1", ["won"] = true, ["goldReward"] = 999999,
            ["replay"] = new JsonArray(new JsonObject { ["command"] = "deploy" }) });
        Check(driver.State("battle", "fight")["status"]!.GetValue<string>() == "awaitingValidation", "Client finish waits for trusted validation");
        Check(driver.Resources("1") == goldBefore - 10, "Client-supplied victory cannot mint resources");
        Check(driver.State("jobs", "fight")["sha256"] != null, "Replay is durably represented by job state and hash");
        driver.Call("battle", "fight", "battle.validated", new() { ["valid"] = true, ["won"] = true }, source: "combat", sourceEntity: "fight", operation: "verified-fight");
        Check(driver.State("battle", "fight")["status"]!.GetValue<string>() == "completed", "Participant acknowledgments complete settlement");
        Check(driver.Resources("1") == goldBefore + 10, "Reward comes from catalog after server validation");
        driver.Call("battle", "fight", "battle.validated", new() { ["valid"] = true, ["won"] = true }, source: "combat", sourceEntity: "fight", operation: "verified-fight");
        Check(driver.Resources("1") == goldBefore + 10, "Repeated durable operation produces no duplicate grant");
        var completedExpiry = driver.Call("battle", "fight", "battle.expire", new(), source: "scheduler", sourceEntity: "completed-early-timer");
        Check(completedExpiry.Success && completedExpiry.Data["status"]!.GetValue<string>() == "completed",
            "Expiration of an already completed battle is a successful no-op before deadline");

        driver.Call("battle", "expire", "battle.start", new() { ["actorPlayerId"] = "1", ["defenderPlayerId"] = "3" });
        long reservedGold = driver.Resources("1");
        driver.Now = driver.Now.AddMinutes(6);
        driver.Call("battle", "expire", "battle.expire", new(), source: "scheduler", sourceEntity: "timer");
        Check(driver.State("battle", "expire")["status"]!.GetValue<string>() == "aborted", "Expired battle compensation completes");
        Check(driver.Resources("1") == reservedGold + 10 && driver.State("player", "1")["activeBattle"] == null,
            "Compensation refunds attacker reservation");
        driver.Call("battle", "missing-defender", "battle.start", new() { ["actorPlayerId"] = "1", ["defenderPlayerId"] = "nonexistent" });
        Check(driver.State("battle", "missing-defender")["status"]!.GetValue<string>() == "aborted", "Missing defender does not strand reservations");
        Check(driver.State("player", "1")["activeBattle"] == null, "Missing defender compensation unlocks attacker");
        var wrongSource = driver.Call("player", "1", "player.reserveBattle", new() { ["battleId"] = "other", ["role"] = "attacker",
            ["expiresAt"] = driver.Now.AddMinutes(1).ToUnixTimeMilliseconds() }, source: "battle", sourceEntity: "forged");
        Check(!wrongSource.Success, "Internal service identity also checks source entity");

        long expiry = driver.Now.AddMinutes(1).ToUnixTimeMilliseconds();
        driver.Call("player", "1", "player.releaseBattle", new() { ["battleId"] = "race", ["expiresAt"] = expiry }, source: "battle", sourceEntity: "race");
        var lateReserve = driver.Call("player", "1", "player.reserveBattle", new() { ["battleId"] = "race", ["expiresAt"] = expiry,
            ["role"] = "attacker" }, source: "battle", sourceEntity: "race");
        Check(lateReserve.Success && !lateReserve.Data["accepted"]!.GetValue<bool>(), "Release-before-reserve tombstone prevents late lock");

        var authorization = driver.Call("player", "3", "player.authorize", new() { ["actorPlayerId"] = "3",
            ["targetService"] = "alliance", ["targetEntity"] = "authorized", ["targetType"] = "alliance.create",
            ["targetOperationId"] = "authorized-create", ["targetPayload"] = new JsonObject { ["actorPlayerId"] = "attacker", ["name"] = "Authorized" } });
        Check(authorization.Success && driver.State("player", "3")["allianceId"]!.GetValue<string>() == "authorized",
            "Authorization durably dispatches target and overwrites forged actor");
        var escalation = driver.Call("player", "3", "player.authorize", new() { ["actorPlayerId"] = "3",
            ["targetService"] = "battle", ["targetEntity"] = "fight", ["targetType"] = "battle.validated",
            ["targetOperationId"] = "escalate", ["targetPayload"] = new JsonObject { ["valid"] = true, ["won"] = true } });
        Check(!escalation.Success, "Authorization refuses privileged target commands");
        var router = new DomainRouter();
        var direct = router.Handle(new CommandEnvelope { Service = "alliance", EntityId = "bypass", OperationId = "bypass",
            Type = "alliance.create", Payload = new JsonObject { ["actorPlayerId"] = "1", ["name"] = "Bypass" } }, new(), driver.Now);
        Check(!direct.Result.Success && direct.Result.Code == "forbidden", "Cross-domain direct ingress cannot bypass player owner");
        var generation = new CommandEnvelope { Service = "jobs", EntityId = "map", Type = "npc.generate", OperationId = "deterministic-map",
            Internal = true, SourceService = "player", SourceEntityId = "1", Payload = new() { ["playerId"] = "1", ["width"] = 4, ["height"] = 4, ["count"] = 16 } };
        var first = router.Handle(generation, new(), driver.Now); var second = router.Handle(generation, new(), driver.Now);
        Check(first.Result.Success && first.State.ToJsonString() == second.State.ToJsonString(), "NPC generation is deterministic");
        var positions = (JsonArray)first.State["placements"]!;
        Check(positions.Select(value => value!.ToJsonString()).Distinct().Count() == 16, "Saturated NPC grid has unique finite placements");
        var huge = router.Handle(generation with { Payload = new() { ["playerId"] = "1", ["width"] = 1000000 } }, new(), driver.Now);
        Check(!huge.Result.Success, "Generation rejects unbounded grid sizes");
        Check(DomainRouter.IsPublicCommand("player", "player.upgrade") && !DomainRouter.IsPublicCommand("player", "player.settleBattle"),
            "Public command allowlist excludes privileged effects");
        Console.WriteLine("Domain checks passed");
    }

    private static void Check(bool condition, string message) { if (!condition) throw new Exception(message); }

    private sealed class Driver
    {
        private readonly DomainRouter router = new();
        private readonly Dictionary<string, JsonObject> states = new();
        private readonly Dictionary<string, CommandResult> receipts = new();
        private readonly Queue<CommandEnvelope> pending = new();
        private int sequence;
        public DateTimeOffset Now { get; set; } = DateTimeOffset.Parse("2026-11-08T00:00:00Z");
        public JsonObject State(string service, string entity) => states.GetValueOrDefault(service + ":" + entity) ?? new();
        public long Resources(string player) => State("player", player)["resources"]!["gold"]!.GetValue<long>();
        public void Create(string player, string name) => Call("player", player, "player.create", new() { ["name"] = name }, source: "auth", sourceEntity: player);
        public CommandResult Call(string service, string entity, string type, JsonObject payload, string source = "", string sourceEntity = "", string? operation = null)
        {
            if (source == "" && service is "alliance" or "battle" && DomainRouter.IsPublicCommand(service, type))
            { source = "player"; sourceEntity = payload["actorPlayerId"]!.GetValue<string>(); }
            var command = new CommandEnvelope { Service = service, EntityId = entity, Type = type, Payload = payload,
                OperationId = operation ?? "op-" + ++sequence, Internal = source != "", SourceService = source, SourceEntityId = sourceEntity };
            CommandResult result = Apply(command);
            int budget = 1000;
            while (pending.TryDequeue(out var outbound)) { if (--budget == 0) throw new Exception("Workflow did not converge"); Apply(outbound); }
            return result;
        }
        private CommandResult Apply(CommandEnvelope command)
        {
            string key = command.Service + ":" + command.EntityId;
            string operation = key + ":" + command.OperationId;
            if (receipts.TryGetValue(operation, out var duplicate)) return duplicate;
            Transition transition = router.Handle(command, State(command.Service, command.EntityId), Now);
            // Production receipts and outbox are committed by the Mongo kernel;
            // this driver only checks pure transition/workflow behavior.
            states[key] = transition.State; receipts[operation] = transition.Result;
            foreach (var message in transition.Outbox.Where(value => value.Kind == "command"))
                pending.Enqueue(new CommandEnvelope { Service = message.Service, EntityId = message.EntityId, Type = message.Type,
                    OperationId = message.Id, Payload = message.Payload, Internal = true, SourceService = command.Service, SourceEntityId = command.EntityId });
            return transition.Result;
        }
    }
}
