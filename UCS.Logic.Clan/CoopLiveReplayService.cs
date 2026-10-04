using System;
using System.Collections.Generic;
using System.IO;
using System.Text.RegularExpressions;
using Newtonsoft.Json.Linq;
using UCS.Core;
using UCS.Core.Network;
using UCS.Packets;
using UCS.Packets.Messages.Server;

namespace UCS.Logic.Clan;

internal static class CoopLiveReplayService
{
	private const string ConfigPath = "Config/coop_replay.json";

	private static readonly Dictionary<long, CoopReplaySession> Sessions = new();

	private static JObject _config;

	private static long _nextReplayId = 1000001L;

	public static long AllocateReplayId()
	{
		return _nextReplayId++;
	}

	public static void HandleRequestLiveReplay(Device device, int coopBaseIndex)
	{
		long playerId = device.Player.Avatar.UserID;
		long allianceId = device.Player.Avatar.AllianceId;
		if (allianceId == 0L || !AllianceManager.TryGetCoopBase(allianceId, coopBaseIndex, out Alliance alliance, out CoopBase coopBase))
		{
			Logger.Write($"[Alliance] CoopRequestLiveReplay player={playerId} index={coopBaseIndex} -> failed (base not found)");
			new LiveReplayFailedMessage(device) { Reason = 1 }.Send();
			return;
		}

		long replayId = AllocateReplayId();
		Sessions[replayId] = new CoopReplaySession
		{
			AllianceId = alliance.AllianceId,
			BaseIndex = coopBaseIndex,
			TileIndex = coopBase.TileIndex
		};
		Logger.Write($"[Alliance] CoopRequestLiveReplay player={playerId} index={coopBaseIndex} tile={coopBase.TileIndex} -> replayId={replayId}");
		new CoopBattleReplayMessage(device) { ReplayId = replayId }.Send();
	}

	public static void HandleBattleLogRead(Device device, long replayId)
	{
		long playerId = device.Player.Avatar.UserID;
		if (!Sessions.TryGetValue(replayId, out CoopReplaySession session))
		{
			Logger.Write($"[Alliance] CoopBattleLogRead player={playerId} replayId={replayId} -> unknown replay");
			new LiveReplayFailedMessage(device) { Reason = 1 }.Send();
			return;
		}

		if (!AllianceManager.TryGetCoopBase(session.AllianceId, session.BaseIndex, out _, out CoopBase coopBase))
		{
			Logger.Write($"[Alliance] CoopBattleLogRead player={playerId} replayId={replayId} -> base missing");
			Sessions.Remove(replayId);
			new LiveReplayFailedMessage(device) { Reason = 1 }.Send();
			return;
		}

		JObject config = LoadConfig();
		string headerJson = BuildHeaderJson(coopBase, config);
		int initialEndSubtick = config.Value<int?>("initial_stream_end_subtick") ?? 0;
		int streamEndSubtick = config.Value<int?>("stream_end_subtick") ?? 0;
		int field2 = config.Value<int?>("field2") ?? coopBase.TileIndex;
		Logger.Write($"[Alliance] CoopBattleLogRead player={playerId} replayId={replayId} tile={coopBase.TileIndex} headerBytes={headerJson.Length} initialEnd={initialEndSubtick} streamEnd={streamEndSubtick}");
		new LiveReplayHeaderMessage(device)
		{
			HeaderJson = headerJson,
			Field2 = field2,
			InitialStreamEndSubtick = initialEndSubtick,
			InitialCommands = config["initial_commands"]
		}.Send();
		new LiveReplayDataMessage(device)
		{
			StreamEndSubtick = streamEndSubtick,
			DataCommands = config["data_commands"]
		}.Send();
	}

	private static string BuildHeaderJson(CoopBase coopBase, JObject config)
	{
		string levelJson = CoopMissionCatalog.GetLevelJson(coopBase);
		if (string.IsNullOrWhiteSpace(levelJson))
		{
			string fallbackPath = config.Value<string>("fallback_level") ?? "level/generate/harbor_empty.json";
			try
			{
				string path = Path.Combine("Gamefiles", fallbackPath.Replace("\\", "/"));
				if (File.Exists(path))
				{
					levelJson = File.ReadAllText(path);
				}
			}
			catch (Exception ex)
			{
				Logger.WriteDebug("[Alliance] coop replay fallback level read failed: " + ex.Message);
			}
		}

		if (string.IsNullOrWhiteSpace(levelJson))
		{
			levelJson = "{\"buildings\":[],\"obstacles\":[],\"traps\":[],\"decos\":[]}";
		}

		Regex whitespace = new Regex("\\s");
		return whitespace.Replace(levelJson, "");
	}

	private static JObject LoadConfig()
	{
		if (_config != null)
		{
			return _config;
		}
		try
		{
			if (File.Exists(ConfigPath))
			{
				_config = JObject.Parse(File.ReadAllText(ConfigPath));
				return _config;
			}
		}
		catch (Exception ex)
		{
			Logger.WriteDebug("[Alliance] failed to read " + ConfigPath + ": " + ex.Message);
		}
		_config = new JObject
		{
			["fallback_level"] = "level/generate/harbor_empty.json",
			["initial_stream_end_subtick"] = 0,
			["stream_end_subtick"] = 0,
			["initial_commands"] = new JArray(),
			["data_commands"] = new JArray()
		};
		return _config;
	}

	private sealed class CoopReplaySession
	{
		internal long AllianceId;

		internal int BaseIndex;

		internal int TileIndex;
	}
}
