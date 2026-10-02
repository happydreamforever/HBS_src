using UCS.Core;
using UCS.Core.Network;
using UCS.Helpers.Binary;
using UCS.Logic.Clan;

namespace UCS.Packets.Messages.Client;

// libg CoopBattleReplayMessage (getType 0x381e = 14366): LogicLong replayId at
// +0x30. CLIENT -> SERVER, despite the "replay data" ring of the name:
// BattleLogPopover::buttonClicked (@0x229a65) constructs it with
// setReplayId(entry->getAttackReplayId()) and hands it to
// MessageManager::sendMessage when the Watch Replay button on a type-30 coop
// battle-log entry is tapped (button gated by isReplayEnabled @0x229ea9).
// The server answers with the live-replay stream — 24118 CoopReplayHeader +
// 24119 CoopReplayData — or 24127 on an unknown id.
internal class CoopBattleReplayRequestMessage : Message
{
	internal long ReplayId;

	public CoopBattleReplayRequestMessage(Device device, Reader reader)
		: base(device, reader)
	{
	}

	internal override void Decode()
	{
		ReplayId = AllianceCodec.ReadLogicLong(Reader);
	}

	internal override void Process()
	{
		CoopRaidReplayStore.TryServe(Device, ReplayId);
	}
}
