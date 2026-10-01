using UCS.Core;
using UCS.Core.Network;
using UCS.Helpers.Binary;
using UCS.Logic;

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

        // Native Defend flow (GameMode::update 0x2897d0-0x28984c): the client
        // calls setTransition(5) BEFORE it sends this EMPTY 14185, remembers
        // its home tile, and reloads home from its own cached level — the
        // battle is started and fought entirely client-side
        // (LogicGameMode::startHammermanAttack -> new LogicNpcAttack(level,
        // isHammerman=true), waves from events.csv row 7 + commodity
        // 17000005). No reply is expected — and any NpcData we send would
        // install an npc-ATTACK game mode and turn the defence into the
        // player attacking an island. So: no reply, ever.
        Logger.Write($"StartHammerManAttack: live defence for player {avatar.UserID}, stage {avatar.HammermanStage}");
        HammermanDefence.Arm(avatar);
    }
}
