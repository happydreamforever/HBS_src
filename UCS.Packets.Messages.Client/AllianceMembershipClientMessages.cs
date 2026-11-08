using UCS.Core;
using UCS.Core.Network;
using UCS.Helpers.Binary;
using UCS.Logic;
using UCS.Logic.Clan;
using UCS.Logic.Clan.StreamEntry.Entries;
using UCS.Packets.Commands.Server;
using UCS.Packets.Messages.Server;

namespace UCS.Packets.Messages.Client;

// 14305 JoinAlliance: sent when the player taps the "Join" button on a force's
// profile from the Joinable list (after 14302 AskForAllianceData). Payload is a
// LogicLong allianceId followed by the discovery method (Int). We read the id and
// drain the rest, then defer to AllianceJoinHelper which performs the actual join.
internal class JoinAllianceMessage : Message
{
	internal long AllianceId;

	public JoinAllianceMessage(Device device, Reader reader)
		: base(device, reader)
	{
	}

	internal override void Decode()
	{
		// The id is a LogicLong on the wire (8 bytes: HIGH then LOW) — the client's
		// JoinAllianceMessage::encode (libg 0x318b14) calls writeLogicLong for it and then
		// writeInt for the discovery method. Reading 4 bytes gave us the HIGH half, which
		// is 0 for every real alliance id, so AllianceManager.Get always returned null and
		// the join silently did nothing. Same bug class as the AllianceMemberStats crash.
		AllianceId = AllianceCodec.ReadLogicLong(Reader);
		// Drain remaining payload bytes so the Reader ends at the message tail.
		while (Reader.BaseStream.Position < Reader.BaseStream.Length)
		{
			Reader.ReadByte();
		}
	}

	internal override void Process()
	{
		ClientAvatar av = Device.Player.Avatar;
		Alliance a = AllianceManager.Get(AllianceId);
		Logger.Write($"[Alliance] JoinAlliance player={av.UserID} allianceId={AllianceId} found={a != null} type={(a != null ? a.AllianceType : -1)}");
		if (a == null)
		{
			return;
		}
		AllianceJoinHelper.Join(Device, a);
	}
}

// 14317 RequestJoinAlliance: LogicLong allianceId, String (message), Int.
// Open (AllianceType 1) joins immediately; invite-only (2) and closed (3) queue a join
// request. The client's own numbering is proven by AllianceScreen::allianceTypeToText
// (libg 0x1b3914): 1 -> TID_ALLIANCE_TYPE_OPEN, 2 -> TID_ALLIANCE_TYPE_INVITE_ONLY,
// 3 -> TID_ALLIANCE_TYPE_CLOSED — so 1, not 0, is the open type this server stores.
internal class RequestJoinAllianceMessage : Message
{
	internal long AllianceId;

	public RequestJoinAllianceMessage(Device device, Reader reader)
		: base(device, reader)
	{
	}

	internal override void Decode()
	{
		// LogicLong allianceId + String message + Int — see RequestJoinAllianceMessage::encode
		// (libg 0x319520): writeLogicLong, writeString, writeInt. The leading id was being read
		// as a 4-byte int, i.e. as its own high half (0), so no join request was ever queued.
		AllianceId = AllianceCodec.ReadLogicLong(Reader);
		Reader.ReadString();
		Reader.ReadInt32();
	}

	internal override void Process()
	{
		ClientAvatar av = Device.Player.Avatar;
		Alliance a = AllianceManager.Get(AllianceId);
		Logger.Write($"[Alliance] RequestJoin player={av.UserID} allianceId={AllianceId} found={a != null} type={(a != null ? a.AllianceType : -1)}");
		if (a == null)
		{
			return;
		}
		if (a.AllianceType == 1)
		{
			// open: join immediately
			AllianceJoinHelper.Join(Device, a);
			return;
		}
		// invite-only / closed: queue a request and notify the force's members
		AllianceManager.AddRequest(a, av.UserID);
		JoinRequestAllianceStreamEntry entry = new JoinRequestAllianceStreamEntry();
		entry.SenderID = av.UserID;
		entry.SenderName = av.AvatarName;
		entry.SenderLevel = av.AvatarLevel;
		entry.SenderRole = 1;
		entry.TargetName = av.AvatarName;
		entry.RequestState = 0;
		ResourcesManager.SendAllianceStreamEntryToAllianceMembers(a.AllianceId, entry);
		new AllianceJoinRequestOkMessage(Device).Send();
	}
}

// 14308 LeaveAlliance: no payload.
internal class LeaveAllianceMessage : Message
{
	public LeaveAllianceMessage(Device device, Reader reader)
		: base(device, reader)
	{
	}

	internal override void Process()
	{
		ClientAvatar av = Device.Player.Avatar;
		long allianceId = av.AllianceId;
		Alliance a = AllianceManager.Get(allianceId);
		Logger.Write($"[Alliance] Leave player={av.UserID} allianceId={allianceId}");
		if (a != null)
		{
			AllianceManager.RemoveMember(a, av.UserID);
		}
		av.AllianceId = 0L;
		av.AllianceName = null;
		av.AllianceRole = 0;
		av.EnableAlliance = false;
		new AllianceLeaveOkMessage(Device) { AllianceId = allianceId }.Send();
		// Make the leaver's client actually drop the alliance (clears LogicClientAvatar so
		// it stops reporting "already in a force" and lets the player join another).
		new AvailableServerCommandMessage(Device)
		{
			server_command = new LeaveAllianceCommand(Device) { AllianceId = allianceId }
		}.Send();
		if (a != null)
		{
			// 24309 AllianceMemberRemoved is dropped by the client just like 24306
			// (same default case in AllianceManager::receiveMessage) — see
			// ChangeAllianceMemberRoleMessage.Process for why the refresh is
			// 24313 (live repaint) + 24301 (menu cache). The leaver no longer matches
			// AllianceId (cleared above), so this reaches the remaining members only.
			foreach (Level lvl in ResourcesManager.GetOnlineAllianceMembers(allianceId))
			{
				new ChangeAllianceSettingsOkMessage(lvl.Client) { Alliance = a }.Send();
				new AllianceDataMessage(lvl.Client) { Alliance = a }.Send();
			}
		}
	}
}

// 14307 KickAllianceMember: LogicLong targetId, String.
internal class KickAllianceMemberMessage : Message
{
	internal long TargetId;

	public KickAllianceMemberMessage(Device device, Reader reader)
		: base(device, reader)
	{
	}

	internal override void Decode()
	{
		// KickAllianceMemberMessage::encode (libg 0x318f40) = writeLogicLong(memberAvatarId)
		// + writeString(message). The 4-byte read picked up the high half of the id (0), so
		// the kick removed nobody.
		TargetId = AllianceCodec.ReadLogicLong(Reader);
		Reader.ReadString();
	}

	internal override void Process()
	{
		ClientAvatar av = Device.Player.Avatar;
		Alliance a = AllianceManager.Get(av.AllianceId);
		Logger.Write($"[Alliance] Kick by={av.UserID} target={TargetId} allianceId={av.AllianceId}");
		if (a == null || a.GetMember(av.UserID) == null)
		{
			return;
		}
		long allianceId = a.AllianceId;
		AllianceManager.RemoveMember(a, TargetId);
		new KickAllianceMemberOkMessage(Device) { MemberId = TargetId }.Send();
		// clear + notify the kicked player if online
        bool ownerEffectQueued = false;
#if HBS_NATIVE
        ownerEffectQueued = UCS.Core.Distribution.Native.NativePlayerEffects.RouteMembership(TargetId, a.AllianceId);
#endif
		if (!ownerEffectQueued && ResourcesManager.m_vInMemoryLevels.TryGetValue(TargetId, out Level target))
		{
			target.Avatar.AllianceId = 0L;
			target.Avatar.AllianceName = null;
			target.Avatar.AllianceRole = 0;
			target.Avatar.EnableAlliance = false;
			new AllianceLeaveOkMessage(target.Client) { AllianceId = allianceId }.Send();
			// Drop the alliance on the kicked player's client as well.
			new AvailableServerCommandMessage(target.Client)
			{
				server_command = new LeaveAllianceCommand(target.Client) { AllianceId = allianceId }
			}.Send();
		}
		// 24309 AllianceMemberRemoved is a client-side no-op (default case in
		// AllianceManager::receiveMessage, like 24306) — see
		// ChangeAllianceMemberRoleMessage.Process for why the refresh is
		// 24313 (live repaint) + 24301 (menu cache). This must run after the kicked
		// player's avatar was cleared so GetOnlineAllianceMembers excludes them.
		foreach (Level lvl in ResourcesManager.GetOnlineAllianceMembers(allianceId))
		{
			new ChangeAllianceSettingsOkMessage(lvl.Client) { Alliance = a }.Send();
			new AllianceDataMessage(lvl.Client) { Alliance = a }.Send();
		}
	}
}

// 14306 ChangeAllianceMemberRole: LogicLong targetId, Int newRole.
internal class ChangeAllianceMemberRoleMessage : Message
{
	internal long TargetId;

	internal int Role;

	public ChangeAllianceMemberRoleMessage(Device device, Reader reader)
		: base(device, reader)
	{
	}

	internal override void Decode()
	{
		// ChangeAllianceMemberRoleMessage::encode (libg 0x318164) = writeLogicLong(memberAvatarId
		// at +0x30) + writeInt(newRole at +0x34); its accessors are setMemberAvatarId(LogicLong*)
		// and setNewRole(int). Read the id as a LogicLong or it arrives as 0.
		TargetId = AllianceCodec.ReadLogicLong(Reader);
		Role = Reader.ReadInt32();
	}

	internal override void Process()
	{
		ClientAvatar av = Device.Player.Avatar;
		Alliance a = AllianceManager.Get(av.AllianceId);
		Logger.Write($"[Alliance] ChangeRole by={av.UserID} target={TargetId} role={Role} allianceId={av.AllianceId}");
		if (a == null)
		{
			return;
		}
		AllianceManager.SetRole(a, TargetId, Role);
        bool ownerEffectQueued = false;
#if HBS_NATIVE
        ownerEffectQueued = UCS.Core.Distribution.Native.NativePlayerEffects.RouteMembership(TargetId, a.AllianceId);
#endif
		if (!ownerEffectQueued && ResourcesManager.m_vInMemoryLevels.TryGetValue(TargetId, out Level target))
		{
			target.Avatar.AllianceRole = Role;
			// Update the promoted/demoted member's own client avatar role.
			new AvailableServerCommandMessage(target.Client)
			{
				server_command = new ChangeAllianceRoleCommand(target.Client) { AllianceId = a.AllianceId, AllianceRole = Role }
			}.Send();
		}
		// The client decodes 24306 ChangeAllianceMemberRoleOk and then throws it away:
		// AllianceManager::receiveMessage (libg 0x1ad69c, tbh table at 0x1ad6e2) sends
		// type 0x5ef2 to its default case 0x1addde, which is a no-op. No encoding of
		// 24306 can ever update the member list — this client has no in-place role
		// update (AllianceMemberEntry::setRole at 0x3174eb has no callers either).
		// 24301 AllianceData (case 0x1ad726) does NOT repaint a screen that already
		// has data: AllianceMenu::setAllianceData only forwards when
		// AllianceScreen::listenerForAllianceData (0x1b4ce8) passes, and that requires
		// the screen's cached entry (+0xec) to be null — i.e. only the FIRST fill of a
		// freshly constructed screen (the reopen flow). The no-gate live-update path is
		// 24313 ChangeAllianceSettingsOk (case 0x1ada5a): same AllianceFullEntry body,
		// but it calls AllianceMenu::setAllianceChangedData -> screens[1]->
		// AllianceScreen::setAllianceChangedData (0x1b53ec), which swaps the cached
		// entry and calls addAllianceMembersToScrollArea — the rows rebuild in place.
		// Send 24313 for the open screen and 24301 to keep the menu's cache (+0x134)
		// fresh; with the task-force menu closed the client drops both harmlessly.
		foreach (Level lvl in ResourcesManager.GetOnlineAllianceMembers(a.AllianceId))
		{
			new ChangeAllianceSettingsOkMessage(lvl.Client) { Alliance = a }.Send();
			new AllianceDataMessage(lvl.Client) { Alliance = a }.Send();
		}
	}
}
