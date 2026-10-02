using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;
using UCS.Core;
using UCS.Core.Network;
using UCS.Packets;
using UCS.Packets.Messages.Server;

namespace UCS.Logic.Clan;

// Watch-able coop operation raid replays.
//
// The client's replay surface is the BATTLE LOG: a type-30 CoopAttackStreamEntry
// whose attackReplayId (entry+0x14) is non-zero, majorVersion (+0x18) is 30 and
// contentVersion (+0x20) equals the login-echoed ContentVersion (GameMain+0xc8)
// gets a Watch Replay button in its popover (BattleLogPopover::isReplayEnabled
// @0x229ea9). Tapping it makes the client send 14366 CoopBattleReplay{replayId}
// (client -> server; BattleLogPopover::buttonClicked @0x229a65), and the answer
// is the live-replay stream: 24118 header (compressible level JSON + ints +
// initial commands) then 24119 data (streamEndSubtick + command blobs, each
// decoded client-side by LogicCommandManager::decodeCommand — the SAME wire the
// client sent them on, in 14102 batches).
//
// Recording mirrors that: the raw per-command byte slices captured during the
// raid are replayed byte-for-byte. Deliberately NOT the uncommitted WIP
// (CoopLiveReplayService/CoopLiveReplayServerMessages/LiveReplayWire) — those
// files stay dirty/untracked by rule, so this store and the
// CoopReplay{Header,Data,Failed}Message senders use their own names.
internal static class CoopRaidReplayStore
{
	internal sealed class CoopRaidReplay
	{
		internal long ReplayId;

		internal long AllianceId;

		internal int BaseId;

		internal int TileIndex;

		internal long PlayerId;

		internal string LevelJson = "{}";

		internal List<byte[]> Commands = new List<byte[]>();

		internal int EndSubtick;
	}

	private const int MaxReplays = 64;

	private static readonly object Lock = new();

	private static readonly Dictionary<long, CoopRaidReplay> Replays = new();

	private static long _nextReplayId;

	// Raid launch (AttackCoopBaseMessage): create the entry the 14366 lookup
	// resolves, and arm the device-side recording buffers. Commands captured
	// before Finish stay on the Device; the store entry starts empty so a
	// Watch tap mid-raid serves the header alone instead of failing.
	public static long Begin(Device device, long allianceId, int baseId, int tileIndex, long playerId, string levelJson)
	{
		lock (Lock)
		{
			CoopRaidReplay replay = new CoopRaidReplay
			{
				ReplayId = ++_nextReplayId,
				AllianceId = allianceId,
				BaseId = baseId,
				TileIndex = tileIndex,
				PlayerId = playerId,
				LevelJson = string.IsNullOrEmpty(levelJson) ? "{}" : levelJson
			};
			Replays[replay.ReplayId] = replay;
			while (Replays.Count > MaxReplays)
			{
				long oldest = long.MaxValue;
				foreach (long id in Replays.Keys)
				{
					if (id < oldest)
					{
						oldest = id;
					}
				}
				Replays.Remove(oldest);
			}
			if (device != null)
			{
				device.PendingCoopReplayId = replay.ReplayId;
				device.PendingReplayCommands = new List<byte[]>();
				device.PendingReplayEndSubtick = 0;
			}
			return replay.ReplayId;
		}
	}

	// ExecuteCommandsMessage: one raw 14102 command blob (id int + payload,
	// exactly as the client wrote it) plus the batch's subtick.
	public static void Capture(Device device, int subtick, byte[] raw)
	{
		if (device?.PendingReplayCommands == null || raw == null || raw.Length == 0)
		{
			return;
		}
		device.PendingReplayCommands.Add(raw);
		if (subtick > device.PendingReplayEndSubtick)
		{
			device.PendingReplayEndSubtick = subtick;
		}
	}

	// GoHomeMessage settle: move the device buffers into the store entry.
	// Idempotent — a second GoHome finds PendingCoopReplayId 0 and returns.
	public static void Finish(Device device)
	{
		if (device == null)
		{
			return;
		}
		long id = device.PendingCoopReplayId;
		if (id == 0)
		{
			return;
		}
		device.PendingCoopReplayId = 0;
		List<byte[]> commands = device.PendingReplayCommands;
		int endSubtick = device.PendingReplayEndSubtick;
		device.PendingReplayCommands = null;
		device.PendingReplayEndSubtick = 0;
		if (commands == null || commands.Count == 0)
		{
			return;
		}
		lock (Lock)
		{
			if (Replays.TryGetValue(id, out CoopRaidReplay replay))
			{
				replay.Commands.AddRange(commands);
				replay.EndSubtick = Math.Max(replay.EndSubtick, endSubtick);
				Logger.Write($"[Alliance] coop replay {id}: player={replay.PlayerId} tile={replay.TileIndex} commands={replay.Commands.Count} endSubtick={replay.EndSubtick}");
			}
		}
	}

	// 14366 handler: serve the recorded raid as 24118 + 24119, or 24127.
	public static bool TryServe(Device device, long replayId)
	{
		CoopRaidReplay replay;
		lock (Lock)
		{
			Replays.TryGetValue(replayId, out replay);
		}
		if (replay == null)
		{
			Logger.Write($"[Alliance] CoopBattleReplay player={device?.Player?.Avatar?.UserID} replayId={replayId} -> unknown replay");
			new CoopReplayFailedMessage(device)
			{
				Reason = 1
			}.Send();
			return false;
		}
		// The client parses the header as JSON; whitespace-free keeps the
		// compressible string small. Snapshot the list — a concurrent raid on
		// the same base could still be appending elsewhere.
		string headerJson = string.IsNullOrWhiteSpace(replay.LevelJson)
			? "{}"
			: new Regex("\\s").Replace(replay.LevelJson, "");
		byte[][] commands = replay.Commands.ToArray();
		new CoopReplayHeaderMessage(device)
		{
			HeaderJson = headerJson,
			Field2 = replay.TileIndex,
			InitialStreamEndSubtick = 0
		}.Send();
		new CoopReplayDataMessage(device)
		{
			StreamEndSubtick = replay.EndSubtick,
			Commands = commands
		}.Send();
		Logger.Write($"[Alliance] CoopBattleReplay player={device?.Player?.Avatar?.UserID} replayId={replayId} tile={replay.TileIndex} -> {commands.Length} command(s), endSubtick={replay.EndSubtick}");
		return true;
	}
}
