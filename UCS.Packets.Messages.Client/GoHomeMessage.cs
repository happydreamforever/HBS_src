using UCS.Core;
using UCS.Core.Network;
using UCS.Helpers.Binary;
using UCS.Logic;
using UCS.Logic.Clan;
using UCS.Packets.Messages.Server;

namespace UCS.Packets.Messages.Client;

internal class GoHomeMessage : Message
{
	internal bool UnknownBool;

	public GoHomeMessage(Device device, Reader reader)
		: base(device, reader)
	{
	}

	internal override void Decode()
	{
		UnknownBool = Reader.ReadBoolean();
	}

	internal override void Process()
	{
		Logger.WriteDebug($"GoHomeMessage.UnknownBool -> {UnknownBool}");
		// Coming home is the live Hammerman defence's battle exit (30.125
		// reports no result message) — settle BEFORE the OwnHomeData reply so
		// the advanced stage rides the same 24101.
		HammermanDefence.SettleIfArmed(Device.Player.Avatar);
		// It is also the coop raid's battle exit (same missing 14116): apply the
		// raid to the base and push the fresh 24165 to the whole task force, so
		// every member's operation map shows the hp drop / destroyed tile.
		AllianceManager.SettlePendingCoopBattle(Device);
		new OwnHomeDataMessage(Device).Send();
	}
}
