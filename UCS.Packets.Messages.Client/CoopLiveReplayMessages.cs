using UCS.Core;
using UCS.Core.Network;
using UCS.Helpers.Binary;
using UCS.Logic.Clan;

namespace UCS.Packets.Messages.Client;

// libg CoopRequestLiveReplayMessage (getType 0x3a9c = 15004, one int at +0x30,
// encode @0x31e240). The client fires this when tapping Spectate on a coop base.
// The real server answers with CoopBattleReplayMessage (0x381e = 14366, LogicLong
// replayId, decode @0x31dc9c).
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
		CoopLiveReplayService.HandleRequestLiveReplay(Device, CoopBaseIndex);
	}
}

// libg CoopBattleLogReadMessage (getType 0x3a9e = 15006): LogicLong replayId at +0x30.
// The client sends this after CoopBattleReplayMessage to pull the live-replay stream.
internal class CoopBattleLogReadMessage : Message
{
	internal long ReplayId;

	public CoopBattleLogReadMessage(Device device, Reader reader)
		: base(device, reader)
	{
	}

	internal override void Decode()
	{
		ReplayId = AllianceCodec.ReadLogicLong(Reader);
	}

	internal override void Process()
	{
		CoopLiveReplayService.HandleBattleLogRead(Device, ReplayId);
	}
}

// libg CoopStopLiveReplayMessage (getType 0x3a9d = 15005, empty body).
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
