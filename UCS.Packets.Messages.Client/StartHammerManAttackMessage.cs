using UCS.Core;
using UCS.Core.Network;
using UCS.Helpers.Binary;
using UCS.Logic;
using UCS.Logic.Manager;
using UCS.Packets.Messages.Server;

namespace UCS.Packets.Messages.Client;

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
        // A partial LIVE recording can be pending if the previous defence never
        // came home (client died mid-battle): flush it first. Finish is keyed
        // to the stage the recording was armed for, so it must run before
        // SettleIfArmed advances that stage. After a completed battle this is
        // a no-op (GoHome already finished the recording).
        HammermanDefenceRecording.Finish(Device);
        // A defence can still be armed if the previous battle never came home
        // (client died mid-battle): settle it before arming the next one.
        HammermanDefence.SettleIfArmed(avatar);

        long playerId = avatar.UserID;
        Logger.Write($"StartHammerManAttack: player {playerId}, stage {avatar.HammermanStage}");

        // What the client's own Defend panel will show for this wave. It is built
        // client-side from csv/events.csv + csv/characters.csv and is not the
        // battle that follows, so logging it is the only way to compare the two.
        HammermanArmyPredictor.LogFleet(avatar.HammermanStage, playerId);

        // Arm BEFORE anything the client could battle against, so the wave the
        // settle consumes is exactly the wave armed here (stage is untouched
        // by Arm; SettleIfArmed above already handled the previous one).
        HammermanDefence.Arm(avatar);

        if (HammermanDefenceRecording.LegacyModeEnabled())
        {
            // Rollback path (Config/hammerman_replay_only.flag): the round-4
            // behaviour — answer the press with the canned 24114 replay,
            // preempting the client's native defence before it can run.
            if (!HammermanEventManager.ReplayConfigExists())
            {
                Logger.WriteDebug($"StartHammerManAttack: missing {HammermanEventManager.ReplayConfigPath}");
                new HomeBattleReplayFailedMessage(Device) { Reason = 0 }.Send();
                return;
            }
            Logger.Write($"StartHammerManAttack: legacy replay defence for player {playerId} (flag set)");
            new HomeBattleReplayDataMessage(Device)
            {
                TargetPlayerId = playerId,
                IsHammermanDefence = true
            }.Send();
            return;
        }

        // LIVE capture (default): send nothing. The client fights the native
        // defence itself (game-mode state 2) and streams every AI command back
        // in 14102 turn batches — ExecuteCommandsMessage records them and
        // GoHomeMessage finishes the recording, which the NEXT 24114 for this
        // stage serves as the replay. Round-3b warning: this native path
        // crashed on the device once (GLThread during the battle load); if it
        // reproduces, create Config/hammerman_replay_only.flag for the
        // zero-rebuild rollback to the replay answer above.
        Device.PendingBattleIsNpc = false;
        Device.PendingBattleIsCoop = false;
        Device.PendingCoopBaseId = 0;
        Device.PendingNpcBuildingCount = 0;
        Device.PendingCoopReplayId = 0;
        Device.PendingReplayCommands = null;
        HammermanDefenceRecording.Begin(Device, avatar.HammermanStage);
        Logger.Write($"StartHammerManAttack: LIVE defence for player {playerId}, stage {avatar.HammermanStage} — " +
            "no 24114; the native defend's commands are recorded and become this stage's replay");
    }
}
