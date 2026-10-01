using UCS.Core.Network;
using UCS.Helpers.List;
using UCS.Logic.Clan;

namespace UCS.Packets.Messages.Server;

// 24301 (0x5eed) AllianceData -> one AllianceFullEntry (header + members).
internal class AllianceDataMessage : Message
{
	internal Alliance Alliance;

	public AllianceDataMessage(Device client)
		: base(client)
	{
		Identifier = 24301;
	}

	internal override void Encode()
	{
		Alliance a = Alliance ?? new Alliance { AllianceId = Device.Player.Avatar.AllianceId, AllianceName = Device.Player.Avatar.AllianceName };
		AllianceManager.PrepareCoopMissionForWire(a.AllianceId);
		a.RefreshMemberStats();
		// AllianceMemberEntry+0x44: 1 = attack left this operation. The client's
		// member list and its own Attack-button gate read this slot.
		a.RefreshCoopAttackStatus();
		AllianceCodec.EncodeFullEntry(Data, a);
	}
}

// 24328 (0x5f08) AllianceDataFailed -> Int reason. Sent when AskForAllianceData
// references an alliance id that no longer exists.
internal class AllianceDataFailedMessage : Message
{
	internal int Reason;

	public AllianceDataFailedMessage(Device client)
		: base(client)
	{
		Identifier = 24328;
	}

	internal override void Encode()
	{
		Data.AddInt(Reason);
	}
}
