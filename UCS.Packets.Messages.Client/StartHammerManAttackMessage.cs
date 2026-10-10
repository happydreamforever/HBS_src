using UCS.Core;
using UCS.Core.Network;
using UCS.Helpers.Binary;
using UCS.Logic.Manager;
using UCS.Packets.Messages.Server;

namespace UCS.Packets.Messages.Client;

internal class StartHammerManAttackMessage : Message
{
    public StartHammerManAttackMessage(Device device, Reader reader) : base(device, reader) { }

    internal override void Process()
    {
        var avatar = Device.Player.Avatar;
        if (Device.PendingBattleIsHammermanDefence || avatar.HammermanEventCompleted)
        {
            Logger.Write("[Hammerman] Defend refused: battle already active or event complete.");
            new HomeBattleReplayFailedMessage(Device) { Reason = 0 }.Send();
            return;
        }
        var fleet = HammermanArmyPredictor.ComputeFleet(avatar.HammermanStage);
        int cost = HammermanLiveDefence.DefendCost(avatar);
        if (fleet == null || fleet.BoatCount < 1 || cost <= 0 || avatar.Resource_Resource1 < cost)
        {
            Logger.Write("[Hammerman] Defend refused: fleet unavailable or insufficient gold.");
            new HomeBattleReplayFailedMessage(Device) { Reason = 0 }.Send();
            return;
        }

        HammermanArmyPredictor.LogFleet(avatar.HammermanStage, avatar.UserID);
        HammermanLiveDefence.Begin(Device);
        // Encode BEFORE charging: startHammermanAttack charges the snapshot on
        // the device. Sending the already charged balance would charge twice.
        var battle = new HammermanDefendHomeDataMessage(Device) { Fleet = fleet };
        battle.Encode();
        avatar.Resource_Resource1 -= cost;
        VictoryPointManager.PersistAvatar(avatar);
        battle.Send();
        Logger.Write($"[Hammerman] LIVE defence 24107: player {avatar.UserID}, stage {avatar.HammermanStage}, " +
            $"{fleet.BoatCount} boats, cost {cost}; waiting for 14102 actions and 14101 result.");
    }
}
