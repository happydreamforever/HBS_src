using UCS.Helpers.List;

namespace UCS.Packets.Messages.Server;

// libg CoopOwnAttacksMessage (getType 0x5e6c = 24172, service node 9): one int32 at
// +0x30. Its handler (@0x2822b0) is a single copy: msg+0x30 -> MessageManager+0x74 —
// the CoopState live-attack marker slot, the SAME one 24166 int1 writes. Sending a
// real RemainingAttacks here armed "Base is under attack!" on every damaged base
// (benign so far only because the attack flow sends it AFTER consuming the quota,
// so it happened to carry 0). Constant 0 keeps the marker down; the client learns
// the player's remaining attacks from 24301's CoopAttackStatus, not from here.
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
		Data.AddInt(0);
	}
}
