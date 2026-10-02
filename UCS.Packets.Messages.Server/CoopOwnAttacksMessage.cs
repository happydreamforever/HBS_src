using UCS.Helpers.List;

namespace UCS.Packets.Messages.Server;

// libg CoopOwnAttacksMessage (getType 0x5e6c = 24172, service node 9): one int32 at
// +0x30. Its handler (@0x2822b0) is a single copy: msg+0x30 -> MessageManager+0x74 —
// the CoopState int1 slot, the SAME one 24166 header int1 writes.
//
// This int is the coop ATTACK button's gate (round-2 RE, try_20): CoopMapScreen::
// openContextMenu (@0x23c692-0x23c6aa) computes attackBtn = !destroyed(CoopBase
// int3==int4) && CoopState::getSecondsLeft() >= 1 && CoopState[+0x74] > 0 and passes
// it as the 3rd bool of the 5-arg PlayerActionMenu ctor (@0x25372c via PLT
// 0x18b598), whose body (@0x25383c) adds the +0xe0 ATTACK button — type 5, gold
// price tag from LogicGlobals::getAttackCost(hq) — ONLY when that bool != 0. The
// click handler records menu+0x104 = (int1 < 1), the "no attacks left" state.
// So: 1 (or any >0) = the ATTACK button shows; 0 after the player's one attack was
// launched = it goes away. The old "constant 0 keeps the marker down" note rested
// on a misdiagnosis — the "Base is under attack!" blocker was the CoopBase
// attacker-name STRING (fixed by encoding NULL), never this int.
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
