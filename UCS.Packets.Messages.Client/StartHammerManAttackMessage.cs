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
        // A defence can still be armed if the previous battle never came home
        // (client died mid-battle): settle it before arming the next one.
        HammermanDefence.SettleIfArmed(avatar);

        // The live defence (the client fighting the wave itself via
        // LogicGameMode::startHammermanAttack) aborts on the device — GLThread
        // SIGSEGV/SIGABRT during the battle load, first on-device test
        // 2026-10-04. The replay defence below is the device-proven flow
        // (2026-09-17): answer the press with 24114 and the client plays Lt.
        // Hammerman's attack as a real-time replay against the player's own
        // base, ending in the battle result screen. The replay answer also
        // preempts the client's own startHammermanAttack before it can crash.
        if (!HammermanEventManager.ReplayConfigExists())
        {
            Logger.WriteDebug($"StartHammerManAttack: missing {HammermanEventManager.ReplayConfigPath}");
            new HomeBattleReplayFailedMessage(Device) { Reason = 0 }.Send();
            return;
        }

        long playerId = avatar.UserID;
        Logger.Write($"StartHammerManAttack: replay defence for player {playerId}, stage {avatar.HammermanStage}");

        // What the client's own Defend panel will show for this wave. It is built
        // client-side from csv/events.csv + csv/characters.csv and is not the replay
        // below, so logging it is the only way to compare the two.
        HammermanArmyPredictor.LogFleet(avatar.HammermanStage, playerId);

        // Arm BEFORE the reply is encoded, so the wave the replay serves is
        // exactly the wave armed for the GoHome settle (stage is untouched by
        // Arm; SettleIfArmed above already handled the previous one).
        HammermanDefence.Arm(avatar);
        new HomeBattleReplayDataMessage(Device)
        {
            TargetPlayerId = playerId,
            IsHammermanDefence = true
        }.Send();
    }
}
