using UCS.Helpers.List;
using UCS.Logic.Clan;

namespace UCS.Packets.Messages.Server;

// libg CoopBattleReplayMessage (getType 0x381e = 14366, service node 11): LogicLong
// replayId at +0x30. Sent in reply to CoopRequestLiveReplayMessage (15004).
internal class CoopBattleReplayMessage : Message
{
	internal long ReplayId;

	public CoopBattleReplayMessage(Device client)
		: base(client)
	{
		Identifier = 14366;
	}

	internal override void Encode()
	{
		AllianceCodec.AddInt32(Data, (int)(ReplayId >> 32));
		AllianceCodec.AddInt32(Data, (int)ReplayId);
	}
}
