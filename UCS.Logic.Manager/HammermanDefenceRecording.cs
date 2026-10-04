using System;
using System.Collections.Generic;
using System.IO;
using Newtonsoft.Json.Linq;
using UCS.Core;
using UCS.Packets;
using UCS.Packets.Commands.Client.Battle;

namespace UCS.Logic.Manager;

// Hammerman Strikes Back LIVE defence recording (OPT-IN).
//
// The 30.125 client fights the native defence itself (LogicGameMode::
// startHammermanAttack -> LogicNpcAttack, game-mode state 2) and — because
// GameMode::sendEndTurn (0x28abe8) only suppresses the turn stream at state 5
// (replay) — would stream EVERY executed battle command back to the server in
// 14102 EndClientTurn batches, exactly as the tutorial's defence does
// (LogicNpcAttack::placeTutorialLandingBoat feeds the same LogicCommandManager
// pipeline). The AI's moves are ordinary commands:
//   LogicNpcAttack::placeHammermanLandingBoats -> addCommand(605)
//   LogicNpcAttack::shootArtillery              -> addCommand(604)
// each carrying its own execution sub-tick as the trailing wire int, so a
// recording replays with the client's own timing, byte-exact per command.
//
// On the test device this native path ABORTS during the battle load — round 3b
// and round 5 both crashed identically (SIGABRT in GLThread via libhoudini,
// two presses 27 s apart, zero 14102s streamed before death), so live capture
// is NOT the default: the Defend press is answered with the round-4 canned
// 24114 unless Config/hammerman_live_capture.flag exists. Everything below
// stays armed for the day the crash is solved: create the flag and every
// press records; the recordings then override the synthetic ladder in 24114
// (HomeBattleReplayDataMessage), so the machinery is useful even mixed —
// legacy presses serve whatever a live experiment managed to record.
internal static class HammermanDefenceRecording
{
	private const string RecordingDir = "Saves/hammerman";

	internal static bool LiveCaptureEnabled()
	{
		return File.Exists("Config/hammerman_live_capture.flag");
	}

	// StartHammerManAttackMessage: arm the device-side capture for this stage.
	public static void Begin(Device device, int stage)
	{
		if (device == null)
		{
			return;
		}
		device.PendingHammermanStage = stage;
		device.PendingHammermanCmds = new List<JObject>();
		device.PendingHammermanEndTick = 0;
	}

	// ExecuteCommandsMessage: one executed battle command, in the exact JSON
	// shape LogicCommandManager::saveCommandToJSON writes into replays
	// ({ct, c:{base:{t}, ...}}). Only the three battle command types the
	// defence AI issues are recorded; the 700 HackBits turn heartbeat and any
	// stray home command are left out — the captured defence replay carries
	// nothing else either (7x 605, 6x 604, 1x 606).
	public static void Capture(Device device, Command command)
	{
		if (device?.PendingHammermanCmds == null || command == null)
		{
			return;
		}

		JObject entry = null;
		if (command is DeployLandingShipCommand deploy)
		{
			// wire: x, y, d(dataReference), i, t — libg 0x2b1436
			entry = Cmd(605, deploy.ExecuteSubTick, deploy.Always28000000, new JProperty("i", deploy.BoatIndex));
			Fill(entry, deploy.value1, deploy.value2);
		}
		else if (command is CastSpellCommand spell)
		{
			// wire: x, y, d, t — LogicCastSpellCommand::encode 0x2ae7f4
			entry = Cmd(604, spell.ExecuteSubTick, spell.SpellID);
			Fill(entry, spell.value1, spell.value2);
		}
		else if (command is UseHeroAbilityCommand hero)
		{
			// the captured replay's end marker: {ct:606, c:{base:{t}}} only
			entry = Cmd(606, hero.ExecuteSubTick, 0);
			((JObject)entry["c"]).Remove("d");
		}

		if (entry == null)
		{
			return;
		}

		device.PendingHammermanCmds.Add(entry);
		if (entry["c"]?["base"]?["t"] is JToken bt && bt.Value<int>() > device.PendingHammermanEndTick)
		{
			device.PendingHammermanEndTick = bt.Value<int>();
		}
	}

	// GoHomeMessage / stale settle: write the recording for the stage that was
	// just fought. Idempotent per battle — the buffers are cleared either way.
	public static void Finish(Device device)
	{
		if (device == null)
		{
			return;
		}
		List<JObject> cmds = device.PendingHammermanCmds;
		int endTick = device.PendingHammermanEndTick;
		int stage = device.PendingHammermanStage;
		device.PendingHammermanCmds = null;
		device.PendingHammermanEndTick = 0;
		device.PendingHammermanStage = 0;

		if (cmds == null || cmds.Count == 0)
		{
			return;
		}

		try
		{
			Directory.CreateDirectory(RecordingDir);
			long uid = device.Player.Avatar.UserID;
			// end_tick margin as in the captured replay (last command 4836 ->
			// end_tick 5209, ~400 sub-ticks of tail for the mop-up).
			JObject file = new JObject
			{
				{ "stage", stage },
				{ "end_tick", Math.Max(endTick, 1) + 400 },
				{ "cmds", new JArray(cmds) }
			};
			string path = Path.Combine(RecordingDir, $"{uid}_stage{stage}.json");
			File.WriteAllText(path, file.ToString(Newtonsoft.Json.Formatting.None));
			Logger.Write($"[Hammerman] LIVE defence recorded: player {uid} stage {stage} " +
				$"{cmds.Count} command(s), end_tick {endTick} -> {path}");
		}
		catch (Exception ex)
		{
			Logger.Write($"[Hammerman] recording save failed: {ex.Message}");
		}
	}

	// HomeBattleReplayDataMessage: the recorded commands for this player+stage,
	// preferred over the synthetic ladder. end_tick = last command + the same
	// ~400 sub-tick tail the captured replay carries.
	public static bool TryLoad(long uid, int stage, out JArray cmds, out int endTick)
	{
		cmds = null;
		endTick = 0;
		try
		{
			string path = Path.Combine(RecordingDir, $"{uid}_stage{stage}.json");
			if (!File.Exists(path))
			{
				return false;
			}
			JObject file = JObject.Parse(File.ReadAllText(path));
			if (file["cmds"] is JArray arr && arr.Count > 0)
			{
				cmds = arr;
				endTick = file.Value<int?>("end_tick") ?? 0;
				return true;
			}
		}
		catch (Exception ex)
		{
			Logger.Write($"[Hammerman] recording load failed: {ex.Message}");
		}
		return false;
	}

	private static JObject Cmd(int ct, int t, int dataId, JProperty extra = null)
	{
		JObject c = new JObject
		{
			{ "base", new JObject { { "t", t } } }
		};
		if (ct != 606)
		{
			c.Add("d", dataId);
		}
		if (extra != null)
		{
			c.Add(extra);
		}
		return new JObject
		{
			{ "ct", ct },
			{ "c", c }
		};
	}

	private static void Fill(JObject entry, int x, int y)
	{
		entry["c"]["x"] = x;
		entry["c"]["y"] = y;
	}
}
