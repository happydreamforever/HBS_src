using System;
using System.Collections.Generic;
using System.Linq;
using Newtonsoft.Json.Linq;
using UCS.Core;
using UCS.Core.Network;
using UCS.Helpers.List;
using UCS.Logic;
using UCS.Logic.Clan;
using UCS.Packets;
using UCS.Packets.Messages.Server;

namespace UCS.Logic.Manager;

// 15004 joins, 15005 leaves. 24118 carries the replay header plus the first
// raw command batch; 24119 carries subsequent batches, including empty clock
// updates. Commands are [int type][payload], with no length prefix. JSON cmd[]
// stays empty so the client does not execute the same backlog twice.
internal static class CoopSpectateManager
{
	internal const int MaxSpectators = 49; // every other member of a 50-player Task Force
	internal const int MaxCommandsPerMessage = 512;
	internal const int LiveEndTickSlack = 36000;
	internal const int BattleEndPlaybackSubticks = 600; // 10s for troops to retreat before replay completion

	// Registry mutations and enqueueing headers/data share this lock. Taking
	// a recipient snapshot and sending later lets an old stream batch arrive
	// after Leave or after a different session's header.
	private static readonly object Lock = new object();
	private static readonly List<LiveSession> Sessions = new List<LiveSession>();

	internal sealed class RawCommand
	{
		public int SubTick;
		public int Type;
		public byte[] Payload;
	}

	internal sealed class LiveSession
	{
		public long AllianceId;
		public int BaseIndex;
		public CoopBase CoopBase;
		public Device Attacker;
		public CoopReplayManager.Recording Recording;
		public readonly List<RawCommand> Commands = new List<RawCommand>();
		public int StreamEndSubtick;
		public bool EndingSent;
		public readonly List<Device> Spectators = new List<Device>();
	}

	// Admission, battlefield loading and publication share the session lock:
	// two simultaneous attackers cannot both acquire the same operation base.
	internal static bool TryStartAttack(Device attacker, int baseIndex, out Alliance alliance, out CoopBase coopBase)
	{
		alliance = null;
		coopBase = null;
		if (attacker?.Player?.Avatar == null) return false;
		lock (Lock)
		{
			ClientAvatar avatar = attacker.Player.Avatar;
			PruneSessions(avatar.AllianceId);
			if (!AllianceManager.TryGetCoopBase(avatar.AllianceId, baseIndex, out alliance, out coopBase) ||
				!IsMember(attacker, alliance.AllianceId) || coopBase.State == 2 ||
				attacker.PlayerState == UCS.Logic.Enums.State.IN_BATTLE || FindByAttacker(attacker) != null)
				return false;
			CoopBase target = coopBase;
			long allianceId = alliance.AllianceId;
			LiveSession busy = Sessions.FirstOrDefault(s => s.AllianceId == allianceId && s.CoopBase == target);
			if (busy?.Attacker != null) return false;
			UCS.Logic.Enums.State previousState = attacker.PlayerState;
			try
			{
				var battlefield = new NpcDataMessage(attacker)
				{
					LevelID = Math.Max(1, target.TileIndex), CoopBaseTileIndex = target.TileIndex,
					ScoutMode = false, NpcGlobalIdOverride = target.NpcGlobalId,
					LevelFileOverride = string.IsNullOrEmpty(target.LevelFile) ? "level/generate/harbor_empty.json" : target.LevelFile
				};
				if (!battlefield.TrySend()) return false;
				// Encode clears/re-arms the plain NPC state. Capture the actual
				// pre-battle army only after that encode has finished.
				attacker.PendingBattleIsCoop = true;
				CoopReplayManager.Begin(attacker, alliance, target);
				attacker.PendingCoopRecording.LevelJson = battlefield.EncodedLevelJson;
				CreateSession(allianceId, baseIndex, target, attacker.PendingCoopRecording, attacker, avatar.AvatarName);
				Logger.Write($"[CoopSpectate] real attack started: player={avatar.UserID} alliance={allianceId} base={target.BaseId}");
				return true;
			}
			catch (Exception ex)
			{
				Logger.Write($"[CoopSpectate] failed to start attack: player={avatar.UserID} base={target.BaseId}: {ex.Message}");
				return false;
			}
			finally
			{
				if (FindByAttacker(attacker) == null)
				{
					attacker.ClearPendingBattle();
					attacker.PlayerState = previousState;
				}
			}
		}
	}

	// TryStartAttack admits real attackers; this factory also serves opt-in
	// mocks, which use replaceExisting=false and never supersede real combat.
	internal static LiveSession CreateSession(long allianceId, int baseIndex, CoopBase coopBase,
		CoopReplayManager.Recording recording, Device attacker, string attackerName, bool replaceExisting = true)
	{
		if (allianceId == 0L || coopBase == null || recording == null) return null;
		lock (Lock)
		{
			List<LiveSession> previous = Sessions.Where(s =>
				(attacker != null && s.Attacker == attacker) ||
				(s.AllianceId == allianceId && s.CoopBase == coopBase)).ToList();
			if (!replaceExisting && previous.Count > 0) return null;
			foreach (LiveSession old in previous) CloseSession(old, "superseded");
			if (attacker != null) Leave(attacker);
			LiveSession session = new LiveSession
			{
				AllianceId = allianceId,
				BaseIndex = baseIndex,
				CoopBase = coopBase,
				Attacker = attacker,
				Recording = recording
			};
			Sessions.Add(session);
			// Null, rather than an empty string, clears the client's button gate.
			coopBase.AttackerName = string.IsNullOrEmpty(attackerName) ? "Attacker" : attackerName;
			BroadcastBaseStatus(allianceId, coopBase);
			Logger.Write($"[CoopSpectate] session opened: alliance={allianceId} base={coopBase.BaseId} " +
				$"tile={coopBase.TileIndex} attacker={coopBase.AttackerName}{(attacker == null ? " (mock)" : "")}");
			return session;
		}
	}

	internal static bool HasSpectators(LiveSession session)
	{
		lock (Lock) return session != null && Sessions.Contains(session) && session.Spectators.Count > 0;
	}

	internal static bool IsActive(LiveSession session)
	{
		lock (Lock) return session != null && Sessions.Contains(session);
	}

	internal static void Forward(Device attacker, int subTick, int commandType, byte[] payload)
	{
		lock (Lock) StreamCommand(FindByAttacker(attacker), subTick, commandType, payload);
	}

	// Publish a complete attacker turn before advancing its playable clock.
	internal static void ForwardTurn(Device attacker, int subTick, List<RawCommand> commands, bool battleEnded = false)
	{
		lock (Lock)
		{
			LiveSession session = FindByAttacker(attacker);
			if (session == null) return;
			if (!IsCurrent(session)) { FinishSession(session, session.StreamEndSubtick, "operation or membership changed"); return; }
			PublishTurn(session, subTick, commands, battleEnded || commands.Any(c => c.Type == 603), "battle ended");
		}
	}

	private static void PublishTurn(LiveSession session, int subTick, List<RawCommand> commands, bool finished, string why)
	{
		int commandTick = Math.Max(session.StreamEndSubtick, subTick);
		if (!finished && commands.Count == 0 && commandTick == session.StreamEndSubtick) return;
		List<RawCommand> outgoing = new List<RawCommand>(commands);
		if (finished && session.Commands.Count + outgoing.Count > 0)
		{
			if (!session.Commands.Any(c => c.Type == 603) && !outgoing.Any(c => c.Type == 603))
			{
				List<byte> payload = new List<byte>(); payload.AddInt(commandTick);
				outgoing.Add(new RawCommand { Type = 603, SubTick = commandTick, Payload = payload.ToArray() });
			}
			session.EndingSent = true;
		}
		session.Commands.AddRange(outgoing);
		session.Recording.LastSubTick = Math.Max(session.Recording.LastSubTick, commandTick);
		// Put the terminal command and the playable retreat tail in the SAME
		// update, so a fast GoHome cannot pause the replay at the retreat tick.
		session.StreamEndSubtick = finished && session.EndingSent ?
			(int)Math.Min(int.MaxValue, (long)commandTick + BattleEndPlaybackSubticks) : commandTick;
		if (!finished || session.EndingSent)
		{
			if (outgoing.Count == 0) PushData(session, outgoing);
			for (int i = 0; i < outgoing.Count; i += MaxCommandsPerMessage)
				PushData(session, outgoing.Skip(i).Take(MaxCommandsPerMessage).ToList());
		}
		if (finished)
		{
			session.Recording.BattleEnded = true;
			CloseSession(session, why);
		}
	}

	internal static void StreamCommand(LiveSession session, int subTick, int commandType, byte[] payload)
	{
		lock (Lock)
		{
			if (session == null || !Sessions.Contains(session)) return;
			RawCommand command = new RawCommand { SubTick = subTick, Type = commandType, Payload = payload };
			session.Commands.Add(command);
			session.StreamEndSubtick = Math.Max(session.StreamEndSubtick, subTick);
			session.Recording.LastSubTick = Math.Max(session.Recording.LastSubTick, subTick);
			PushData(session, new List<RawCommand> { command });
		}
	}

	// ExecuteCommands turns with no player actions still advance battle time.
	internal static void Advance(Device attacker, int subTick)
	{
		lock (Lock) AdvanceSession(FindByAttacker(attacker), subTick);
	}

	internal static void AdvanceSession(LiveSession session, int subTick)
	{
		lock (Lock)
		{
			if (session == null || !Sessions.Contains(session) || subTick <= session.StreamEndSubtick) return;
			session.StreamEndSubtick = subTick;
			session.Recording.LastSubTick = Math.Max(session.Recording.LastSubTick, subTick);
			PushData(session, new List<RawCommand>());
		}
	}

	private static void PushData(LiveSession session, List<RawCommand> commands)
	{
		foreach (Device spectator in session.Spectators.ToList())
		{
			// Alliance changes must not keep an old subscription alive.
			if (!IsMember(spectator, session.AllianceId))
			{
				session.Spectators.Remove(spectator);
				new LiveReplayFailedMessage(spectator) { Reason = LiveReplayFailedMessage.ReasonNoData }.Send();
				continue;
			}
			new LiveReplayDataMessage(spectator)
			{
				StreamEndSubtick = session.StreamEndSubtick,
				Commands = commands
			}.Send();
		}
	}

	internal static void Join(Device spectator, int baseIndex)
	{
		if (spectator?.Player?.Avatar == null) return;
		long allianceId = spectator.Player.Avatar.AllianceId;
		if (!IsMember(spectator, allianceId) || !AllianceManager.TryGetCoopBase(allianceId, baseIndex, out Alliance _, out CoopBase tapped))
		{
			new LiveReplayFailedMessage(spectator) { Reason = LiveReplayFailedMessage.ReasonNoData }.Send();
			return;
		}
		lock (Lock)
		{
			PruneSessions(allianceId);
			LiveSession session = Sessions.FirstOrDefault(s => s.AllianceId == allianceId && s.CoopBase == tapped);
			if (session == null)
			{
				new LiveReplayFailedMessage(spectator) { Reason = LiveReplayFailedMessage.ReasonNoData }.Send();
				return;
			}
			if (spectator.PlayerState == Enums.State.IN_BATTLE || spectator == session.Attacker)
			{
				new LiveReplayFailedMessage(spectator) { Reason = LiveReplayFailedMessage.ReasonGeneric }.Send();
				return;
			}
			bool alreadyJoined = session.Spectators.Contains(spectator);
			if (!alreadyJoined && session.Spectators.Count >= MaxSpectators)
			{
				new LiveReplayFailedMessage(spectator) { Reason = LiveReplayFailedMessage.ReasonNoSlots }.Send();
				return;
			}
			// Each device watches at most one battle; a rejected join keeps its
			// existing subscription. Rejoining a full session costs no new slot.
			Leave(spectator);
			session.Spectators.Add(spectator);
			SendHeader(session, spectator);
			Logger.Write($"[CoopSpectate] spectator {spectator.Player.Avatar.UserID} joined base={tapped.BaseId} " +
				$"at command {session.Commands.Count} (streamEnd {session.StreamEndSubtick})");
		}
	}

	// Caller holds Lock until the header and every backlog batch are queued.
	private static void SendHeader(LiveSession session, Device spectator)
	{
		JObject header = CoopReplayManager.BuildLiveReplayJson(session.Recording);
		header["cmd"] = new JArray();
		header["end_tick"] = (int)Math.Min(int.MaxValue, (long)session.StreamEndSubtick + LiveEndTickSlack);
		new LiveReplayHeaderMessage(spectator)
		{
			HeaderJson = header.ToString(Newtonsoft.Json.Formatting.None),
			InitialStreamEndSubtick = session.StreamEndSubtick,
			ModeStartSubtick = session.StreamEndSubtick,
			Commands = session.Commands.Take(MaxCommandsPerMessage).ToList()
		}.Send();
		for (int i = MaxCommandsPerMessage; i < session.Commands.Count; i += MaxCommandsPerMessage)
		{
			new LiveReplayDataMessage(spectator)
			{
				StreamEndSubtick = session.StreamEndSubtick,
				Commands = session.Commands.Skip(i).Take(MaxCommandsPerMessage).ToList()
			}.Send();
		}
	}

	internal static void Leave(Device spectator)
	{
		lock (Lock)
		{
			foreach (LiveSession session in Sessions)
				if (session.Spectators.Remove(spectator))
					Logger.Write($"[CoopSpectate] spectator {spectator?.Player?.Avatar?.UserID} left base={session.CoopBase.BaseId}");
		}
	}

	internal static void Finish(Device attacker)
	{
		lock (Lock)
		{
			LiveSession session = FindByAttacker(attacker);
			FinishSession(session, session?.StreamEndSubtick ?? 0, "battle ended");
		}
	}

	// Native appendLiveReplayCommands marks the stream finished only when it
	// receives command 603. Queue it before removing recipients/clearing the
	// map marker; a 24127 failure or registry cleanup is not a battle ending.
	internal static void FinishSession(LiveSession session, int subTick, string why)
	{
		lock (Lock)
		{
			if (session == null || !Sessions.Contains(session)) return;
			PublishTurn(session, subTick, new List<RawCommand>(), true, why);
		}
	}

	internal static void OnDeviceGone(Device device)
	{
		if (device == null) return;
		lock (Lock)
		{
			Leave(device);
			LiveSession session = FindByAttacker(device);
			FinishSession(session, session?.StreamEndSubtick ?? 0, "attacker disconnected");
		}
	}

	// Removal, marker clearing and notification are atomic with replacement.
	// Repeated shutdown of an old mock cannot clear its replacement's marker.
	internal static void CloseSession(LiveSession session, string why)
	{
		lock (Lock)
		{
			if (session == null || !Sessions.Remove(session)) return;
			// Cancelling preparation/replacing a stream has no playable battle
			// to end. Explicitly release its viewers instead of leaving them frozen.
			if (!session.EndingSent)
				foreach (Device spectator in session.Spectators)
					new LiveReplayFailedMessage(spectator) { Reason = LiveReplayFailedMessage.ReasonNoData }.Send();
			session.CoopBase.AttackerName = null;
			BroadcastBaseStatus(session.AllianceId, session.CoopBase);
			Logger.Write($"[CoopSpectate] session closed ({why}): alliance={session.AllianceId} " +
				$"base={session.CoopBase.BaseId} commands={session.Commands.Count} spectators={session.Spectators.Count}");
			session.Spectators.Clear();
			session.Commands.Clear();
		}
	}

	private static void BroadcastBaseStatus(long allianceId, CoopBase coopBase)
	{
		// 24165 updates the tapped base. Retain the full 24166 refresh used by
		// the tested client so reopening the operation map also refreshes it.
		foreach (Level member in ResourcesManager.GetOnlineAllianceMembers(allianceId))
		{
			if (!IsMember(member.Client, allianceId)) continue;
			new CoopBaseStatusMessage(member.Client) { CoopBase = coopBase }.Send();
			new CoopMissionDataMessage(member.Client).Send();
		}
	}

	private static bool IsMember(Device device, long allianceId) => allianceId != 0 &&
		device?.Player?.Avatar?.AllianceId == allianceId &&
		AllianceManager.IsMember(allianceId, device.Player.Avatar.UserID);

	private static bool IsCurrent(LiveSession session) =>
		AllianceManager.Get(session.AllianceId)?.CoopMission?.Bases?.Contains(session.CoopBase) == true &&
		(session.Attacker == null || (IsMember(session.Attacker, session.AllianceId) &&
			session.Attacker.PendingBattleIsCoop && session.Attacker.PendingCoopRecording == session.Recording));

	// Scouting another island or replacing an operation can clear pending
	// battle state without a GoHome. Retire these sessions before admission.
	private static void PruneSessions(long allianceId)
	{
		foreach (LiveSession session in Sessions.Where(s => s.AllianceId == allianceId && !IsCurrent(s)).ToList())
			FinishSession(session, session.StreamEndSubtick, "operation or battle state changed");
	}

	private static LiveSession FindByAttacker(Device attacker)
	{
		// Null identifies a mock owner, never a real device to finish/forward.
		return attacker == null ? null : Sessions.FirstOrDefault(s => s.Attacker == attacker);
	}
}
