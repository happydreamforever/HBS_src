using System;
using System.IO;
using UCS.Core;
using UCS.Core.Network;
using UCS.Helpers.Binary;
using UCS.Logic;
using UCS.Logic.Manager;
using UCS.Packets.Messages.Server;

namespace UCS.Packets.Messages.Client;

// 14185 — the Defend press. GameMode::update (@0x2897d0) sets transition 5, sends
// this EMPTY message and then WAITS in the loading screen for the server's battle
// load; the 30.125 client never starts the event defence on its own.
//
// LIVE (default): answer with 24107 HammermanDefendHomeDataMessage — a direct-
// attack battle on the player's own base with Hammerman as the attacker. The
// client patch patchLibgHammermanLiveBattle then runs the native event AI
// (startHammermanAttack -> LogicNpcAttack), which lands the boats (605) and fires
// artillery (604) through the command manager; the battle streams them back in
// 14102, where HammermanDefenceRecording captures them. GoHome settles the wave.
//
// REPLAY (rollback, Config/hammerman_replay_only.flag): the round-4 canned 24114.
internal class StartHammerManAttackMessage : Message
{
    internal byte[] data;

    internal string hexString;

    public StartHammerManAttackMessage(Device device, Reader reader)
        : base(device, reader)
    {
    }

    internal override void Decode()
    {
    }

    internal override void Process()
    {
        ClientAvatar avatar = Device.Player.Avatar;
        // A partial recording can be pending if the previous defence never came
        // home (client died mid-battle): flush it first. Finish is keyed to the
        // stage the recording was armed for, so it must run before SettleIfArmed
        // advances that stage. After a completed battle this is a no-op.
        HammermanDefenceRecording.Finish(Device);
        // A defence can still be armed if the previous battle never came home:
        // settle it before arming the next one.
        HammermanDefence.SettleIfArmed(avatar);

        long playerId = avatar.UserID;
        int stage = avatar.HammermanStage;
        Logger.Write($"StartHammerManAttack: player {playerId}, stage {stage}");

        // The fleet the client's own Defend panel shows for this wave (same
        // LogicHammermanAttackHelper math the live AI uses).
        HammermanArmyPredictor.LogFleet(stage, playerId);

        if (HammermanDefenceRecording.ReplayOnlyEnabled())
        {
            AnswerWithReplay(avatar, playerId);
            return;
        }

        HammermanArmyPredictor.Fleet fleet = HammermanArmyPredictor.ComputeFleet(stage);
        if (fleet == null || fleet.BoatCount < 1)
        {
            Logger.Write($"StartHammerManAttack: no Hammerman fleet for stage {stage} — defence refused");
            new HomeBattleReplayFailedMessage(Device) { Reason = 0 }.Send();
            return;
        }

        // The client pays the Defend price inside startHammermanAttack
        // (payForAttack(owner, true)); take the same here so the next 24101
        // agrees with the device wallet.
        HammermanDefence.ChargeDefendPrice(avatar);
        // Arm BEFORE the battle exists, so the settle consumes exactly this wave.
        HammermanDefence.Arm(avatar);

        // This battle is neither a PvP, an npc raid, a coop raid nor an outpost
        // capture: clear every marker those settles (GoHome, EndCombat 603) key on.
        Device.PendingBattleTargetId = 0L;
        Device.PendingBattleIsNpc = false;
        Device.PendingBattleNpcKind = 0;
        Device.PendingBattleNpcName = null;
        Device.PendingBattleIsCoop = false;
        Device.PendingCoopBaseId = 0;
        Device.PendingNpcBuildingCount = 0;
        Device.PendingCoopReplayId = 0;
        Device.PendingReplayCommands = null;
        Device.PendingOutpostLevelId = 0;
        Device.PendingOutpostNpcName = null;
        Device.PendingOutpostLevelFile = null;
        Device.PendingOutpostRes = 0;
        Device.PendingOutpostProduction = 0;

        HammermanDefenceRecording.Begin(Device, stage);
        ReadLiveMode(out int mode, out int tile);
        new HammermanDefendHomeDataMessage(Device) { Fleet = fleet, Mode = mode, TileIndex = tile }.Send();
        Logger.Write($"StartHammerManAttack: LIVE defence for player {playerId}, stage {stage} — 24107 sent, " +
            $"{fleet.BoatCount} boats, client mode {mode} (bit0 fleet data, bit1 AI), tile {tile}; " +
            "device steps log to logcat tag HBSLIVE");
    }

    // Config/hammerman_live_mode.txt: "<mode> [tile]", read on every press so a crash
    // can be bisected without restarting anything. Default "3 -1" = the live defence.
    private static void ReadLiveMode(out int mode, out int tile)
    {
        mode = 3;
        tile = -1;
        try
        {
            if (!File.Exists(LiveModePath))
            {
                return;
            }
            string[] parts = File.ReadAllText(LiveModePath).Split((char[])null, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length > 0 && int.TryParse(parts[0], out int m))
            {
                mode = m & 3;
            }
            if (parts.Length > 1 && int.TryParse(parts[1], out int t))
            {
                tile = t;
            }
        }
        catch (Exception ex)
        {
            Logger.Write($"StartHammerManAttack: {LiveModePath} unreadable ({ex.Message}); using mode 3 tile -1");
        }
    }

    private const string LiveModePath = "Config/hammerman_live_mode.txt";

    // Round-4 rollback: the canned 24114 replay of the wave.
    private void AnswerWithReplay(ClientAvatar avatar, long playerId)
    {
        if (!HammermanEventManager.ReplayConfigExists())
        {
            Logger.WriteDebug($"StartHammerManAttack: missing {HammermanEventManager.ReplayConfigPath}");
            new HomeBattleReplayFailedMessage(Device) { Reason = 0 }.Send();
            return;
        }
        HammermanDefence.Arm(avatar);
        new HomeBattleReplayDataMessage(Device)
        {
            TargetPlayerId = playerId,
            IsHammermanDefence = true
        }.Send();
        Logger.Write($"StartHammerManAttack: REPLAY rollback for player {playerId} (Config/hammerman_replay_only.flag)");
    }
}
