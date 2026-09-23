using System;
using System.IO;
using Newtonsoft.Json.Linq;
using UCS.Core;
using UCS.Core.Network;
using UCS.Packets;
using UCS.Packets.Messages.Server;

namespace UCS.Logic.Clan;

internal static class CoopLiveReplayService
{
	private const string ConfigPath = "Config/coop_replay.json";

	private static JObject _config;

	private static long _nextReplayId = 1000001L;

	public static long AllocateReplayId()
	{
		return _nextReplayId++;
	}

	public static void HandleRequestLiveReplay(Device device, int coopBaseIndex)
	{
		long replayId = AllocateReplayId();
		Logger.Write($"[Alliance] CoopRequestLiveReplay player={device.Player.Avatar.UserID} index={coopBaseIndex} -> replayId={replayId}");
		new CoopBattleReplayMessage(device) { ReplayId = replayId }.Send();
	}

	public static void HandleBattleLogRead(Device device, long replayId)
	{
		JObject config = LoadConfig();
		string headerJson = config["header"]?.ToString(Newtonsoft.Json.Formatting.None) ?? "{}";
		int initialEndSubtick = config.Value<int?>("initial_stream_end_subtick") ?? 0;
		int streamEndSubtick = config.Value<int?>("stream_end_subtick") ?? 0;
		Logger.Write($"[Alliance] CoopBattleLogRead player={device.Player.Avatar.UserID} replayId={replayId}");
		new LiveReplayHeaderMessage(device)
		{
			HeaderJson = headerJson,
			Field2 = 0,
			InitialStreamEndSubtick = initialEndSubtick
		}.Send();
		new LiveReplayDataMessage(device)
		{
			StreamEndSubtick = streamEndSubtick
		}.Send();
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
			["header"] = "{}",
			["initial_stream_end_subtick"] = 0,
			["stream_end_subtick"] = 0
		};
		return _config;
	}
}
