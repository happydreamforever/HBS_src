using UCS.Core;
using UCS.Core.Network;
using UCS.Helpers.Binary;
using UCS.Logic;
using UCS.Packets.Messages.Server;

namespace UCS.Packets.Messages.Client;

// libg CoopRequestLiveReplayMessage (getType 0x3a9c = 15004, one int at +0x30,
// encode @0x31e240). The client fires this right after a mission starts and
// when tapping a base, asking to spectate a live attack. Spectating is not
// built server-side, so we log the request and stay silent — the real server
// answers with CoopBattleReplayMessage (0x381e = 14366, LogicLong replayId,
// decode @0x31dc9c) when a live replay exists.
internal class CoopRequestLiveReplayMessage : Message
{
	internal int CoopBaseIndex;

	public CoopRequestLiveReplayMessage(Device device, Reader reader)
		: base(device, reader)
	{
	}

	internal override void Decode()
	{
		CoopBaseIndex = Reader.ReadInt32();
	}

	internal override void Process()
	{
		Logger.Write($"[Alliance] CoopRequestLiveReplay player={Device.Player.Avatar.UserID} index={CoopBaseIndex} (no live replay — ignored)");
	}
}

// libg CoopStopLiveReplayMessage (getType 0x3a9d = 15005, empty body —
// encode/decode @0x31e2c8/0x31e2cc are tail calls only).
internal class CoopStopLiveReplayMessage : Message
{
	public CoopStopLiveReplayMessage(Device device, Reader reader)
		: base(device, reader)
	{
	}

	internal override void Process()
	{
		Logger.Write($"[Alliance] CoopStopLiveReplay player={Device.Player.Avatar.UserID}");
	}
}
