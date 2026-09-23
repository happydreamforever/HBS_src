using System;
using UCS.Core;
using UCS.Core.Network;
using UCS.Helpers.Binary;
using UCS.Logic;
using UCS.Logic.Clan;
using UCS.Packets.Messages.Server;

namespace UCS.Packets.Messages.Client;

internal class StartCoopMissionMessage : Message
{
	internal int MissionId;

	public StartCoopMissionMessage(Device device, Reader reader)
		: base(device, reader)
	{
	}

	internal override void Decode()
	{
		int length = (int)Reader.BaseStream.Length;
		MissionId = Reader.ReadInt32();
		// 14171 diagnostic: log everything the client actually sent. If the
		// mission id is 0 or garbage, the trailing hex shows whether the real
		// field sits after an extra leading int (e.g. a base tick).
		int rest = length - (int)Reader.BaseStream.Position;
		byte[] tail = rest > 0 ? Reader.ReadBytes(rest) : new byte[0];
		Logger.Write($"[Alliance] StartCoopMission(14171) payload: length={length}, missionId={MissionId}"
			+ (rest > 0 ? ", trailingBytes=" + rest + ", trailing=" + BitConverter.ToString(tail) : ", no trailing bytes"));
	}

	internal override void Process()
	{
		ClientAvatar avatar = Device.Player.Avatar;
		Alliance alliance = AllianceManager.Get(avatar.AllianceId);
		if (alliance == null || !avatar.EnableAlliance || avatar.AllianceId == 0L)
		{
			new CoopMissionStartFailedMessage(Device) { Reason = 1 }.Send();
			return;
		}
		if (avatar.AllianceRole < 2)
		{
			new CoopMissionStartFailedMessage(Device) { Reason = 2 }.Send();
			return;
		}
		if (!AllianceManager.TryStartCoopMission(alliance.AllianceId, MissionId, out Alliance updated, out string failure))
		{
			Logger.Write($"[Alliance] StartCoopMission failed alliance={alliance.AllianceId} mission={MissionId} reason={failure}");
			new CoopMissionStartFailedMessage(Device)
			{
				Reason = failure switch
				{
					"mission_not_found" => 3,
					"mission_active" => 4,
					_ => 5
				}
			}.Send();
			return;
		}
		Logger.Write($"[Alliance] StartCoopMission alliance={updated.AllianceId} mission={MissionId}");
		foreach (Level member in ResourcesManager.GetOnlineAllianceMembers(updated.AllianceId))
		{
			new CoopMissionDataMessage(member.Client).Send();
			new AllianceDataMessage(member.Client)
			{
				Alliance = updated
			}.Send();
		}
	}
}

internal class WriteCoopBaseNoteMessage : Message
{
	internal string Note;

	internal int CoopBaseIndex;

	public WriteCoopBaseNoteMessage(Device device, Reader reader)
		: base(device, reader)
	{
	}

	internal override void Decode()
	{
		Note = Reader.ReadString();
		CoopBaseIndex = Reader.ReadInt32();
	}

	internal override void Process()
	{
		ClientAvatar avatar = Device.Player.Avatar;
		if (!AllianceManager.TryUpdateCoopBaseNote(avatar.AllianceId, CoopBaseIndex, Note, avatar.AvatarName, out Alliance alliance, out CoopBase coopBase))
		{
			new ScoutCoopBaseFailedMessage(Device) { Reason = 1 }.Send();
			return;
		}
		Logger.Write($"[Alliance] WriteCoopBaseNote alliance={alliance.AllianceId} base={CoopBaseIndex} note='{Note}'");
		CoopBaseNote note = new CoopBaseNote(Note, avatar.AvatarName, 0);
		foreach (Level member in ResourcesManager.GetOnlineAllianceMembers(alliance.AllianceId))
		{
			new NoteEditedMessage(member.Client)
			{
				CoopBaseNote = note
			}.Send();
			new CoopBaseStatusMessage(member.Client)
			{
				CoopBase = coopBase
			}.Send();
		}
	}
}
