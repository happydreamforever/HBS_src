using UCS.Helpers.List;

namespace UCS.Packets.Messages.Server;

// 24377 — one int32, decoded to msg+0x30 and stored straight into
// MessageManager+0x90 (handler @0x282570): the sabotage intel cost the HUD
// button displays and gates against the intel pool (HUDButton case 0x13
// @0x24af98 reads MM+0x84 vs MM+0x90; HUD::update @0x217dd2-0x217df4 renders
// the same MM+0x90 value on the button). The slot is SHARED with 24166's int6
// — send here whenever the price changes (after a sabotage), and keep 24166
// int6 consistent for login. Empty/garbage bodies here are why the button used
// to display random huge numbers and refuse every press with "Not enough
// Intel!".
internal class SabotageCostMessage : Message
{
	internal int Cost;

	public SabotageCostMessage(Device client)
		: base(client)
	{
		Identifier = 24377;
	}

	internal override void Encode()
	{
		Data.AddInt(Cost);
	}
}
