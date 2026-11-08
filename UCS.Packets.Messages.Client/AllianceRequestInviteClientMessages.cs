using UCS.Core;
using UCS.Core.Network;
using UCS.Helpers.Binary;
using UCS.Logic;
using UCS.Logic.Clan;
using UCS.Logic.Clan.StreamEntry.Entries;
using UCS.Packets.Commands.Server;
using UCS.Packets.Messages.Server;

namespace UCS.Packets.Messages.Client;

// Shared "join now" used by open-join, accepted requests, and invitation joins.
internal static class AllianceJoinHelper
{
	public static void Join(Device dev, Alliance a)
	{
		ClientAvatar av = dev.Player.Avatar;
		AllianceMember m = new AllianceMember
		{
			AvatarId = av.UserID,
			Name = av.AvatarName ?? "",
			Level = av.AvatarLevel < 1 ? 1 : av.AvatarLevel,
			Score = av.m_vScore,
			Role = 1
		};
		AllianceManager.Join(a, m);
		av.AllianceId = a.AllianceId;
		av.AllianceName = a.AllianceName;
		av.AllianceBadge = a.AllianceBadge;
		av.AllianceRole = 1;
		av.EnableAlliance = true;
		new AllianceJoinOkMessage(dev) { Alliance = a }.Send();
		// Set the joiner's client avatar alliance immediately (so it doesn't depend on the
		// next OwnHomeData / a relog, and Leave/Edit work right away).
		new AvailableServerCommandMessage(dev)
		{
			server_command = new JoinAllianceCommand(dev) { AllianceId = a.AllianceId, AllianceName = a.AllianceName, Badge = a.AllianceBadge, IsLeader = (m.Role == 2) }
		}.Send();
		foreach (Level lvl in ResourcesManager.GetOnlineAllianceMembers(a.AllianceId))
		{
			if (lvl.Client != dev)
			{
				new AllianceMemberMessage(lvl.Client) { Member = m }.Send();
			}
		}
	}
}

// 14321 RespondToAllianceJoinRequest: LogicLong requesterId, Bool accept.
internal class RespondToAllianceJoinRequestMessage : Message
{
	internal long RequesterId;

	internal bool Accept;

	public RespondToAllianceJoinRequestMessage(Device device, Reader reader)
		: base(device, reader)
	{
	}

	internal override void Decode()
	{
		// RespondToAllianceJoinRequestMessage::encode (libg 0x3241bc) = writeLogicLong(requester)
		// + writeBool(accept). A 4-byte read returns the id's high half (0), so the accept
		// looked up requester 0 and no request was ever taken from the queue.
		RequesterId = AllianceCodec.ReadLogicLong(Reader);
		Accept = Reader.ReadBoolean();
	}

	internal override void Process()
	{
		ClientAvatar av = Device.Player.Avatar;
		Alliance a = AllianceManager.Get(av.AllianceId);
		Logger.Write($"[Alliance] RespondJoinRequest by={av.UserID} requester={RequesterId} accept={Accept}");
		if (a == null || !AllianceManager.TakeRequest(a, RequesterId))
		{
			return;
		}
		if (!Accept)
		{
			return;
		}
#if HBS_NATIVE
        if (UCS.Core.Distribution.Native.NativeFrameContext.Current != null)
        {
            AllianceMember member = new AllianceMember { AvatarId = RequesterId, Name = "", Level = 1, Score = 0, Role = 1 };
            if (UCS.Database.GameStateStore.TryReadPlayer(RequesterId, out string savedAvatar, out _))
            {
                var saved = Newtonsoft.Json.Linq.JObject.Parse(savedAvatar);
                member.Name = saved.Value<string>("PlayerName") ?? "";
                member.Level = saved.Value<int?>("Level") ?? 1;
                member.Score = saved.Value<int?>("VictoryPoint") ?? 0;
            }
            AllianceManager.Join(a, member);
            UCS.Core.Distribution.Native.NativePlayerEffects.RouteMembership(RequesterId, a.AllianceId);
            return;
        }
#endif
		if (ResourcesManager.m_vInMemoryLevels.TryGetValue(RequesterId, out Level req))
		{
			AllianceJoinHelper.Join(req.Client, a);
		}
		else
		{
			AllianceManager.Join(a, new AllianceMember { AvatarId = RequesterId, Name = "", Level = 1, Score = 0, Role = 1 });
		}
	}
}

// 14320 AskForAllianceMemberStats: no payload in this client build; server should respond
// with current alliance member-stat list for the currently-open task-force screen.
internal class AskForAllianceMemberStatsMessage : Message
{
	public AskForAllianceMemberStatsMessage(Device device, Reader reader)
		: base(device, reader)
	{
	}

	internal override void Decode()
	{
	}

	internal override void Process()
	{
		Alliance alliance = AllianceManager.Get(Device.Player.Avatar.AllianceId);
		new AllianceMemberStatsMessage(Device)
		{
			Alliance = alliance
		}.Send();
	}
}

// 14322 SendAllianceInvitation: LogicLong target avatarId, Bool isInviteBack. Acknowledged
// (invitation delivery is still TODO — see the note in AllianceMemberStatsMessage's file
// header about where the client can send this from, which is the friends list only).
internal class SendAllianceInvitationMessage : Message
{
	internal long TargetId;

	internal bool IsInviteBack;

	public SendAllianceInvitationMessage(Device device, Reader reader)
		: base(device, reader)
	{
	}

	internal override void Decode()
	{
		// SendAllianceInvitationMessage::encode (libg 0x3198f4) = writeLogicLong(avatarId at
		// +0x30) + writeBool(isInviteBack at +0x34), matching the accessors setAvatarId and
		// setIsInviteBack. Reading the id as a 4-byte int gave the high half (0).
		TargetId = AllianceCodec.ReadLogicLong(Reader);
		IsInviteBack = Reader.ReadBoolean();
	}

	internal override void Process()
	{
		Logger.Write($"[Alliance] SendInvitation by={Device.Player.Avatar.UserID} target={TargetId} inviteBack={IsInviteBack}");
		new AllianceInvitationSentOkMessage(Device).Send();
	}
}

// 14323 JoinAllianceUsingInvitation: Int allianceId, Bool. Join it (invite trusted).
internal class JoinAllianceUsingInvitationMessage : Message
{
	internal long AllianceId;

	public JoinAllianceUsingInvitationMessage(Device device, Reader reader)
		: base(device, reader)
	{
	}

	internal override void Decode()
	{
		// JoinAllianceUsingInvitationMessage::encode (libg 0x318c2c) = writeLogicLong(id at
		// +0x30) + writeBool(+0x34), same shape as the two messages above. Read it as a
		// LogicLong so the id survives; note the client's accessor is named
		// setAvatarStreamEntryId, so this field is the invitation stream entry's id, not
		// necessarily an alliance id (the stream-entry join button builds this message).
		AllianceId = AllianceCodec.ReadLogicLong(Reader);
		Reader.ReadBoolean();
	}

	internal override void Process()
	{
		Alliance a = AllianceManager.Get(AllianceId);
		Logger.Write($"[Alliance] JoinUsingInvitation player={Device.Player.Avatar.UserID} allianceId={AllianceId} found={a != null}");
		if (a != null)
		{
			AllianceJoinHelper.Join(Device, a);
		}
	}
}
