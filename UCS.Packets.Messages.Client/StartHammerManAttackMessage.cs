using UCS.Core;
using UCS.Core.Network;
using UCS.Helpers.Binary;
using UCS.Logic;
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

        // Native Defend flow: answer 14185 with a live 24133 NpcData — the
        // level content is the player's OWN base (a player-defence event
        // installs no level) and the tile is the hammerman event node
        // (region 0, node 5), whose map subtype -(stage+3) makes the client's
        // loadNpcAttackState take the event path and build the wave itself
        // from events.csv + commodity 17000005. ScoutMode=false => live
        // battle (14102 commands during it, 14101 GoHome at exit), not a
        // replay: 30.125 decides the outcome locally and never reports it.
        Device.Player.homeBaseManager.ProcessHomeBase();
        int eventNpcGlobalId = HammermanDefence.ResolveEventNpcGlobalId();
        new NpcDataMessage(Device)
        {
            LevelID = HammermanDefence.EventNodeTile,
            LevelJsonOverride = Device.Player.homeBaseManager.jsonObject.ToString(),
            NpcGlobalIdOverride = eventNpcGlobalId,
            ScoutMode = false
        }.Send();
        Logger.Write($"StartHammerManAttack: live defence for player {avatar.UserID}, stage {avatar.HammermanStage}, eventNpc {eventNpcGlobalId}");
        HammermanDefence.Arm(avatar);
    }
}
