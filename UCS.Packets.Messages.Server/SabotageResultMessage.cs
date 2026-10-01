using UCS.Helpers.List;

namespace UCS.Packets.Messages.Server;

// 24314 — one int32 result code (decode @0x3197b7 -> msg+0x30). Handler
// @0x282890: codes 0..5 localize a failure TID, print it on the HUD and clear
// the pending-sabotage lock (HUD+0x20c); anything >5 UNSIGNED — send -1 — is
// the silent success that only clears the lock. Code table (TBH at 0x2828ae):
//   0 TID_REASON_NOT_ENOUGH_INTEL          (literal @0x57f248)
//   1 TID_REASON_COOP_BASE_UNDER_ATTACK
//   2 TID_REASON_COOP_BASE_TIME_OVER
//   3 TID_SABOTAGE_FAILED_REASON_NO_PERMISSION_ANYMORE
//   4 TID_REASON_COOP_BASE_NO_LONGER_IN_ALLIANCE
//   5 TID_SABOTAGE_FAILED_REASON_NOTHING_LEFT
internal class SabotageResultMessage : Message
{
	internal int Result;

	public SabotageResultMessage(Device client)
		: base(client)
	{
		Identifier = 24314;
	}

	internal override void Encode()
	{
		Data.AddInt(Result);
	}
}
