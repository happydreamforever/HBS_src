using UCS.Core;
using UCS.Core.Network;
using UCS.Helpers.Binary;
using UCS.Logic;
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
		new OwnHomeDataMessage(Device).Send();
	}
}
