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

        // DEFAULT (device-proven, round 4): answer the press with the 24114
        // replay, preempting the client's native defence before it can run.
        // The native path aborts on the test device during the battle load —
        // rounds 3b and 5 crashed identically (SIGABRT in GLThread via
        // libhoudini, zero commands streamed) — so live capture is OPT-IN.
        if (!HammermanDefenceRecording.LiveCaptureEnabled())
        {
            if (!HammermanEventManager.ReplayConfigExists())
            {
                Logger.WriteDebug($"StartHammerManAttack: missing {HammermanEventManager.ReplayConfigPath}");
                new HomeBattleReplayFailedMessage(Device) { Reason = 0 }.Send();
                return;
            }
            new HomeBattleReplayDataMessage(Device)
            {
                TargetPlayerId = playerId,
                IsHammermanDefence = true
            }.Send();
            return;
        }

        // OPT-IN live capture (Config/hammerman_live_capture.flag): send
        // nothing. The client fights the native defence itself (game-mode
        // state 2) and streams every AI command back in 14102 turn batches —
        // ExecuteCommandsMessage records them and GoHomeMessage finishes the
        // recording, which the NEXT 24114 for this stage serves as the replay.
        // WARNING: this is the path that aborts on the test device; expect the
        // GLThread SIGABRT until the crash is root-caused.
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
