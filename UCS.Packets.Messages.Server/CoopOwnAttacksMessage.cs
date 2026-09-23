using UCS.Helpers.List;

namespace UCS.Packets.Messages.Server;

// libg CoopOwnAttacksMessage (getType 0x5e6c = 24172, service node 9): one int32 at
// +0x30 = how many operation attacks this player still has. CoopActionMenu only
// enables Attack when this is > 0 (and the base is attackable).
internal class CoopOwnAttacksMessage : Message
{
	internal int RemainingAttacks;

	public CoopOwnAttacksMessage(Device client)
		: base(client)
	{
		Identifier = 24172;
	}

	internal override void Encode()
	{
		Data.AddInt(RemainingAttacks);
	}
}
