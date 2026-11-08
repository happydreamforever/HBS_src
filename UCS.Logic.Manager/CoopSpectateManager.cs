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
	internal const int MaxSpectators = 10;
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
		public readonly List<Device> Spectators = new List<Device>();
	}

	internal static void Register(Device attacker, Alliance alliance, CoopBase coopBase, int baseIndex)
	{
#if HBS_NATIVE
        if (UCS.Core.Distribution.Native.NativeSharedRpc.IsRemote)
        {
            if (attacker?.Player?.Avatar == null || attacker.PendingCoopRecording == null || alliance == null || coopBase == null) return;
            UCS.Core.Distribution.Native.NativeSpectateSubscription.Close(attacker);
            UCS.Core.Distribution.Native.NativeSharedRpc.Invoke("SpectateStore", "Open", new object[]
            { attacker.Player.Avatar.UserID, alliance.AllianceId, baseIndex, coopBase, attacker.PendingCoopRecording, attacker.Player.Avatar.AvatarName });
            return;
        }
#endif

		CoopReplayManager.Recording recording = attacker?.PendingCoopRecording;
		if (recording == null || alliance == null || coopBase == null) return;
		CreateSession(alliance.AllianceId, baseIndex, coopBase, recording, attacker,
			attacker.Player?.Avatar?.AvatarName);
	}

	// A real attack replaces any previous session on the base. Mock creation
	// uses replaceExisting=false so a login can never supersede a real battle.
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
#if HBS_NATIVE
        if (UCS.Core.Distribution.Native.NativeSharedRpc.IsRemote)
        {
            if (attacker?.Player?.Avatar == null) return;
            UCS.Core.Distribution.Native.NativeSharedRpc.Invoke("SpectateStore", "Append", new object[]
            { attacker.Player.Avatar.UserID, subTick, new List<RawCommand> { new RawCommand { SubTick = subTick, Type = commandType, Payload = payload } } });
            return;
        }
#endif

		lock (Lock) StreamCommand(FindByAttacker(attacker), subTick, commandType, payload);
	}

	// Publish a complete attacker turn before advancing its playable clock.
	internal static void ForwardTurn(Device attacker, int subTick, List<RawCommand> commands)
	{
#if HBS_NATIVE
        if (UCS.Core.Distribution.Native.NativeSharedRpc.IsRemote)
        {
            if (attacker?.Player?.Avatar == null) return;
            UCS.Core.Distribution.Native.NativeSharedRpc.Invoke("SpectateStore", "Append", new object[] { attacker.Player.Avatar.UserID, subTick, commands });
            return;
        }
#endif

		lock (Lock)
		{
			LiveSession session = FindByAttacker(attacker);
			if (session == null) return;
			if (commands.Count == 0 && subTick <= session.StreamEndSubtick) return;
			session.Commands.AddRange(commands);
			session.StreamEndSubtick = Math.Max(session.StreamEndSubtick, subTick);
			session.Recording.LastSubTick = Math.Max(session.Recording.LastSubTick, subTick);
			if (commands.Count == 0) PushData(session, commands);
			for (int i = 0; i < commands.Count; i += MaxCommandsPerMessage)
				PushData(session, commands.Skip(i).Take(MaxCommandsPerMessage).ToList());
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
#if HBS_NATIVE
        if (UCS.Core.Distribution.Native.NativeSharedRpc.IsRemote)
        {
            if (attacker?.Player?.Avatar == null) return;
            UCS.Core.Distribution.Native.NativeSharedRpc.Invoke("SpectateStore", "Append", new object[] { attacker.Player.Avatar.UserID, subTick, new List<RawCommand>() });
            return;
        }
#endif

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
			if (spectator.Player?.Avatar?.AllianceId != session.AllianceId)
			{
				session.Spectators.Remove(spectator);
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
#if HBS_NATIVE
        if (UCS.Core.Distribution.Native.NativeSharedRpc.IsRemote)
        {
            if (spectator?.Player?.Avatar == null) return;
            string subscription = UCS.Core.Distribution.Native.NativeSpectateSubscription.Open(spectator);
            UCS.Core.Distribution.Native.NativeSharedRpc.Invoke("SpectateStore", "Join", new object[]
            { spectator.Player.Avatar.AllianceId, baseIndex, spectator.Player.Avatar.UserID, subscription, spectator.PlayerState == Enums.State.IN_BATTLE });
            return;
        }
#endif

		if (spectator?.Player?.Avatar == null) return;
		long allianceId = spectator.Player.Avatar.AllianceId;
		if (!AllianceManager.TryGetCoopBase(allianceId, baseIndex, out Alliance _, out CoopBase tapped))
		{
			new LiveReplayFailedMessage(spectator) { Reason = LiveReplayFailedMessage.ReasonNoData }.Send();
			return;
		}
		lock (Lock)
		{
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
#if HBS_NATIVE
        if (UCS.Core.Distribution.Native.NativeSharedRpc.IsRemote)
        {
            if (spectator?.Player?.Avatar == null) return;
            UCS.Core.Distribution.Native.NativeSpectateSubscription.Close(spectator);
            if (UCS.Core.Distribution.Native.NativeFrameContext.Current != null)
                UCS.Core.Distribution.Native.NativeSharedRpc.Invoke("SpectateStore", "Leave", new object[] { spectator.Player.Avatar.UserID });
            return;
        }
#endif

		lock (Lock)
		{
			foreach (LiveSession session in Sessions) session.Spectators.Remove(spectator);
		}
	}

	internal static void Finish(Device attacker)
	{
#if HBS_NATIVE
        if (UCS.Core.Distribution.Native.NativeSharedRpc.IsRemote)
        {
            if (attacker?.Player?.Avatar == null) return;
            UCS.Core.Distribution.Native.NativeSharedRpc.Invoke("SpectateStore", "Finish", new object[] { attacker.Player.Avatar.UserID });
            return;
        }
#endif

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
			int commandTick = Math.Max(session.StreamEndSubtick, subTick);
			// GameMode::isPaused stops simulation at streamEnd. Finishing at
			// the same tick as 603 prevents the troop retreat from being shown.
			int endTick = session.Commands.Count == 0 ? commandTick :
				(int)Math.Min(int.MaxValue, (long)commandTick + BattleEndPlaybackSubticks);
			// An empty session is a cancelled scout/preparation, where native
			// EndCombat would be rejected. Preserve cleanup for that path.
			if (session.Commands.Count > 0 && !session.Commands.Any(command => command.Type == 603))
			{
				List<byte> payload = new List<byte>();
				payload.AddInt(commandTick);
				StreamCommand(session, endTick, 603, payload.ToArray());
			}
			else
			{
				AdvanceSession(session, endTick);
			}
			CloseSession(session, why);
		}
	}

	internal static void OnDeviceGone(Device device)
	{
#if HBS_NATIVE
        if (UCS.Core.Distribution.Native.NativeSharedRpc.IsRemote)
        {
            if (device?.Player?.Avatar == null) return;
            UCS.Core.Distribution.Native.NativeSpectateSubscription.Close(device);
            if (UCS.Core.Distribution.Native.NativeFrameContext.Current != null)
                UCS.Core.Distribution.Native.NativeSharedRpc.Invoke("SpectateStore", "Gone", new object[] { device.Player.Avatar.UserID });
            return;
        }
#endif

		if (device == null) return;
		lock (Lock)
		{
			Leave(device);
			CloseSession(FindByAttacker(device), "attacker disconnected");
		}
	}

	// Removal, marker clearing and notification are atomic with replacement.
	// Repeated shutdown of an old mock cannot clear its replacement's marker.
	internal static void CloseSession(LiveSession session, string why)
	{
		lock (Lock)
		{
			if (session == null || !Sessions.Remove(session)) return;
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
			new CoopBaseStatusMessage(member.Client) { CoopBase = coopBase }.Send();
			new CoopMissionDataMessage(member.Client).Send();
		}
	}

	private static LiveSession FindByAttacker(Device attacker)
	{
		// Null identifies a mock owner, never a real device to finish/forward.
		return attacker == null ? null : Sessions.FirstOrDefault(s => s.Attacker == attacker);
	}
}
