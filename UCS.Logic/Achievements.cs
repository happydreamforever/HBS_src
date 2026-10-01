using System;
using System.Collections.Generic;
using System.IO;
using System.Text.RegularExpressions;
using UCS.Core;
using UCS.Helpers.List;
using UCS.Logic.Manager;

namespace UCS.Logic;

// Server-side achievements.csv model + the progress mirror sent in 24101.
//
// WIRE (verified vs libg 30.125, LogicClientAvatar::decode @0x2a7515):
//   - achievement CLAIMED  = count + one DataReference (gid) per entry,
//   - achievement PROGRESS = count + (DataReference gid, int value) pairs
//     (LogicDataSlot::decodeSpecial @0x2faa99: data = readDataReference,
//     value = readInt) — the exact shape DataSlot encoding produces.
//   - gid = 23,000,000 + 0-based csv row: readDataReference(stream, 0x16)
//     requires GlobalID::getClassID(gid) == 0x16 + 1 and resolves through
//     tables[getClassID-1]; refreshStatus reads the same table via
//     getTable(0x16) — achievements are table index 22 (0-based), classID 23.
//     Entries the client cannot resolve are silently dropped, so a wrong
//     base would make every value invisible.
//
// The client NEVER reports progress back (LogicAvatarChangeListener is fully
// stubbed in this binary), and it recomputes only the stat-based actions
// (upgrade / explorer / ...) itself via refreshStatus, max-merged with what
// we send. The event-counted actions (destroy / loot / win_pvp_defense /
// victory_points / ...) exist ONLY in the server-sent list — until now that
// list was always empty, so the achievements screen was stuck at 0/5 and any
// client-side increment was wiped by the next 24101 decode.
//
// MODEL: slots store the RAW cumulative counter per row; EncodeProgress
// clamps it to the tier target (min at write — the same clamp the client's
// own refreshAchievementProgress @0x2a3b24 applies). All tiers of one action
// group share the same cumulative count.
internal static class Achievements
{
	internal const long GidBase = 23000000L;

	internal sealed class Row
	{
		internal int Index;      // 0-based csv row = gid % 1,000,000
		internal long Gid;       // GidBase + Index
		internal string Name;    // csv col 0, the bundle-style id
		internal string Tid;     // csv col 2, title TID
		internal string Action;  // csv col 4 (destroy / loot / ...)
		internal int Count;      // csv col 5, tier target ("/5")
		internal string Data;    // csv col 6, ActionData (HQ / Resource1..4 / ...)
		internal int Diamonds;   // csv col 7

		internal string Title => Titles.TryGetValue(Tid, out string t) ? t : Name;
	}

	private static List<Row> rows;

	private static Dictionary<string, string> titles;

	internal static List<Row> Rows
	{
		get
		{
			if (rows == null)
			{
				rows = new List<Row>();
				try
				{
					string[] lines = File.ReadAllLines("Gamefiles/csv/achievements.csv");
					for (int i = 2; i < lines.Length; i++)
					{
						// Skip the two header rows. Only rows with a nonempty
						// first cell start a name-group and consume a gid —
						// comma-only separator rows carry none (same rule as
						// every other csv table).
						string line = lines[i].Trim();
						if (line.Length == 0 || line[0] == ',')
						{
							continue;
						}
						string[] cells = line.Split(',');
						int index = rows.Count;
						rows.Add(new Row
						{
							Index = index,
							Gid = GidBase + index,
							Name = cells.Length > 0 ? cells[0].Trim('"') : "",
							Tid = cells.Length > 2 ? cells[2].Trim('"') : "",
							Action = cells.Length > 4 ? cells[4].Trim('"') : "",
							Count = cells.Length > 5 && int.TryParse(cells[5], out int c) ? c : 0,
							Data = cells.Length > 6 ? cells[6].Trim('"') : "",
							Diamonds = cells.Length > 7 && int.TryParse(cells[7], out int d) ? d : 0,
						});
					}
				}
				catch (Exception ex)
				{
					Logger.Write($"[Achievement] cannot read Gamefiles/csv/achievements.csv: {ex.Message}");
				}
			}
			return rows;
		}
	}

	// TID -> English title, for logs only (client texts.csv mirrors this file).
	private static Dictionary<string, string> Titles
	{
		get
		{
			if (titles == null)
			{
				titles = new Dictionary<string, string>();
				try
				{
					Regex pattern = new Regex("^\"(TID_ACHIEVEMENT[^\"]*)\",\"([^\"]*)\"", RegexOptions.Compiled);
					string[] lines = File.ReadAllLines("Gamefiles/csv/texts.csv");
					for (int i = 0; i < lines.Length; i++)
					{
						Match m = pattern.Match(lines[i]);
						if (m.Success)
						{
							titles[m.Groups[1].Value] = m.Groups[2].Value;
						}
					}
				}
				catch (Exception)
				{
					// Titles are cosmetic; unnamed rows fall back to the bundle id.
				}
			}
			return titles;
		}
	}

	internal static Row RowAt(int index)
	{
		return index >= 0 && index < Rows.Count ? Rows[index] : null;
	}

	// Row index from a full gid (validates the class digits, so a stray gid in
	// a save file reports as unknown instead of aliasing another table).
	internal static int RowOfGid(int gid)
	{
		return gid / 1000000 == 23 ? gid % 1000000 : -1;
	}

	internal static int RawProgress(List<DataSlot> slots, Row row)
	{
		for (int i = 0; slots != null && i < slots.Count; i++)
		{
			if (slots[i].Data == row.Gid)
			{
				return slots[i].Value;
			}
		}
		return 0;
	}

	// 24101 avatar payload entry: count + (gid, min(raw, target)) pairs. Raw
	// values above a tier's target are clamped so the screen never shows
	// "7/5" — the client clamps its own writes the same way.
	internal static List<byte> EncodeProgress(List<DataSlot> slots)
	{
		List<byte> list = new List<byte>();
		if (slots == null || slots.Count == 0)
		{
			list.AddInt(0);
			return list;
		}
		list.AddInt(slots.Count);
		for (int i = 0; i < slots.Count; i++)
		{
			Row row = RowAt(RowOfGid(slots[i].Data));
			int value = row != null ? Math.Min(Math.Max(slots[i].Value, 0), row.Count) : slots[i].Value;
			list.AddInt(slots[i].Data);
			list.AddInt(value);
		}
		return list;
	}

	// Upsert the raw cumulative counter of one tier.
	internal static void SetRaw(ClientAvatar avatar, Row row, int raw, string reason)
	{
		if (avatar == null || row == null)
		{
			return;
		}
		int old = 0;
		bool found = false;
		for (int i = 0; i < avatar.AchievementProgresses.Count; i++)
		{
			if (avatar.AchievementProgresses[i].Data == row.Gid)
			{
				old = avatar.AchievementProgresses[i].Value;
				avatar.AchievementProgresses[i].Value = raw;
				found = true;
				break;
			}
		}
		if (!found)
		{
			avatar.AchievementProgresses.Add(new DataSlot((int)row.Gid, raw));
		}
		Logger.Write($"[Achievement] uid={avatar.UserID} set #{row.Index} '{row.Title}' ({row.Action} {row.Count}) raw {old} -> {raw} ({reason})");
	}

	// Set every tier of one action group to the same cumulative raw counter.
	internal static int SetGroup(ClientAvatar avatar, string action, int raw, string reason)
	{
		int changed = 0;
		for (int i = 0; i < Rows.Count; i++)
		{
			if (Rows[i].Action == action)
			{
				SetRaw(avatar, Rows[i], raw, reason);
				changed++;
			}
		}
		return changed;
	}

	// Advance the cumulative counter of every tier of an action (optionally
	// filtered by ActionData, e.g. loot/Resource1). Used by the natural
	// battle hooks; the caller persists the avatar.
	internal static void Bump(ClientAvatar avatar, string action, string data, int amount, string reason)
	{
		if (avatar == null || amount == 0)
		{
			return;
		}
		for (int i = 0; i < Rows.Count; i++)
		{
			Row row = Rows[i];
			if (row.Action != action || (data != null && row.Data != data))
			{
				continue;
			}
			int raw = RawProgress(avatar.AchievementProgresses, row);
			// Completed tiers keep their (clamped) value — no point growing
			// the counter past a target the client already shows as done.
			if (raw < row.Count)
			{
				SetRaw(avatar, row, Math.Min(raw + amount, row.Count), reason);
			}
		}
	}

	// Same as Bump for a player who may be OFFLINE (a defender): loads their
	// pp, bumps, persists. Mirrors VictoryPointManager.ApplyDefenderScoreChange.
	internal static void BumpOffline(long userId, string action, int amount, string reason)
	{
		if (amount == 0 || userId <= 0)
		{
			return;
		}
		if (ResourcesManager.m_vInMemoryLevels.TryGetValue(userId, out Level level) && level?.Avatar != null)
		{
			Bump(level.Avatar, action, null, amount, reason);
			VictoryPointManager.PersistAvatar(level.Avatar);
			return;
		}
		if (!File.Exists($"Saves/pp/{userId}.json"))
		{
			return;
		}
		ClientAvatar avatar = new ClientAvatar();
		avatar.LoadFromJSONHBSimple(userId, "testtesttoken");
		Bump(avatar, action, null, amount, reason);
		VictoryPointManager.PersistAvatar(avatar);
	}

	// Console entry point, wired to ParserThread's "/ach" case (try_17):
	//   /ach <userId> list
	//   /ach <userId> set <row> <raw>       row = 0-based csv row (gid % 1e6)
	//   /ach <userId> set <action> <raw>    sets every tier of that action
	// e.g. `/ach 100026 set destroy 3` -> Conqueror I shows 3/5 after the next
	// 24101 (relogin or any battle return). Values persist to Saves/pp
	// immediately; what actually ships is logged by OwnHomeDataMessage.
	internal static void HandleConsole(string[] args)
	{
		// ParserThread splits on single spaces (empty entries for doubles);
		// normalize before parsing.
		string[] parts = string.Join(" ", args ?? new string[0]).Split(new char[]
		{
			' '
		}, StringSplitOptions.RemoveEmptyEntries);
		string usage = "usage: /ach <userId> list | /ach <userId> set <row|action> <raw>";
		if (parts.Length < 2 || !long.TryParse(parts[1], out long userId))
		{
			Logger.Say(usage);
			return;
		}

		ClientAvatar avatar;
		bool online = ResourcesManager.m_vInMemoryLevels.TryGetValue(userId, out Level level) && level?.Avatar != null;
		if (online)
		{
			avatar = level.Avatar;
		}
		else
		{
			if (!File.Exists($"Saves/pp/{userId}.json"))
			{
				Logger.Say($"[Achievement][console] player {userId} is not online and has no save file");
				return;
			}
			avatar = new ClientAvatar();
			avatar.LoadFromJSONHBSimple(userId, "testtesttoken");
		}

		if (parts.Length == 2 || parts[2].Equals("list", StringComparison.OrdinalIgnoreCase))
		{
			for (int i = 0; i < Rows.Count; i++)
			{
				Row row = Rows[i];
				int raw = RawProgress(avatar.AchievementProgresses, row);
				Logger.Say($"[Achievement][console] uid={userId} #{row.Index,2} '{row.Title}' action={row.Action} data={row.Data} count={row.Count} raw={raw} gems={row.Diamonds}");
			}
			return;
		}

		if (parts.Length == 5 && parts[2].Equals("set", StringComparison.OrdinalIgnoreCase))
		{
			if (!int.TryParse(parts[4], out int raw))
			{
				Logger.Say(usage);
				return;
			}
			string reason = online ? "console (online)" : "console (offline save)";
			if (int.TryParse(parts[3], out int rowOrAction) && rowOrAction >= 0 && rowOrAction < Rows.Count)
			{
				SetRaw(avatar, Rows[rowOrAction], raw, reason);
			}
			else
			{
				int changed = SetGroup(avatar, parts[3], raw, reason);
				if (changed == 0)
				{
					Logger.Say($"[Achievement][console] unknown row/action '{parts[3]}' (actions: {string.Join(", ", DistinctActions())})");
					return;
				}
			}
			File.WriteAllText(avatar.PPFilePath, avatar.SaveTOJSONHBVer);
			Logger.Write($"[Achievement][console] uid={userId} saved; relogin or battle return ships: {Describe(avatar.AchievementProgresses)}");
			return;
		}

		Logger.Say(usage);
	}

	private static List<string> DistinctActions()
	{
		List<string> result = new List<string>();
		for (int i = 0; i < Rows.Count; i++)
		{
			if (!result.Contains(Rows[i].Action))
			{
				result.Add(Rows[i].Action);
			}
		}
		return result;
	}

	// One-line summary of what a 24101 just shipped (used by the login log
	// and the console 'list' command).
	internal static string Describe(List<DataSlot> slots)
	{
		if (slots == null || slots.Count == 0)
		{
			return "none";
		}
		List<string> parts = new List<string>();
		for (int i = 0; i < slots.Count; i++)
		{
			Row row = RowAt(RowOfGid(slots[i].Data));
			if (row == null)
			{
				parts.Add($"gid {slots[i].Data}=? ({slots[i].Value})");
			}
			else
			{
				parts.Add($"#{row.Index} '{row.Title}' {Math.Min(Math.Max(slots[i].Value, 0), row.Count)}/{row.Count} (raw {slots[i].Value})");
			}
		}
		return string.Join("; ", parts);
	}
}
