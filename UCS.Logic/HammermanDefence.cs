using System.IO;
using UCS.Core;
using UCS.Files;
using UCS.Files.CSV_Logic;

namespace UCS.Logic;

// Hammerman Strikes Back live defence. The 30.125 client's Defend button sends
// an EMPTY 14185 and expects a 24133 NpcData whose level content is the
// player's OWN base (a player-defence event installs no level) with the
// hammerman event node's tile (region 0, node 5). loadNpcAttackState then takes
// the event path (map-node subtype <= -3), keeps the installed home level and
// builds the attack wave itself from events.csv row "Hammerman" + commodity
// 17000005 (the stage). The battle is live — 14102 command batches during it,
// 14101 GoHome at exit — and the client decides the outcome locally without
// reporting it (14116 is dead in 30.125), so the server settles
// outcome-agnostically when the armed player next comes home.
internal static class HammermanDefence
{
	internal const int MaxStage = 7;

	// (region 0 << 8) | node 5 — the tile the client sends and the one
	// loadNpcAttackState uses to find the event node in the player map.
	internal const int EventNodeTile = 5;

	// events.csv row "Hammerman": DummyNpc = persistent_enemybase — the
	// LogicNpcAvatar the event's battles carry.
	private const string EventNpcName = "persistent_enemybase";

	internal static void Arm(ClientAvatar avatar)
	{
		avatar.HammermanAttackArmed = true;
		Logger.Write($"[Hammerman] armed live defence for player {avatar.UserID}: stage {avatar.HammermanStage}");
		Save(avatar);
	}

	internal static void SettleIfArmed(ClientAvatar avatar)
	{
		if (avatar == null || !avatar.HammermanAttackArmed)
		{
			return;
		}
		avatar.HammermanAttackArmed = false;
		int previousStage = avatar.HammermanStage;
		if (previousStage < MaxStage)
		{
			avatar.HammermanStage = previousStage + 1;
		}
		Logger.Write($"[Hammerman] settled defence for player {avatar.UserID}: stage {previousStage} -> {avatar.HammermanStage}");
		Save(avatar);
	}

	// Resolve the event DummyNpc's gid by table name so the wire value always
	// matches this server's csv tables (npcs.csv has no hammerman row; the
	// DummyNpc row is the event's fleet avatar).
	internal static int ResolveEventNpcGlobalId()
	{
		for (int i = 0; i < CSVManager.Tables.DataTables[17].Datas.Count; i++)
		{
			if (CSVManager.Tables.DataTables[17].Datas[i] is Npcs npcs && npcs.Name == EventNpcName)
			{
				return npcs.GetGlobalID();
			}
		}
		return 0;
	}

	private static void Save(ClientAvatar avatar)
	{
		File.WriteAllText(avatar.PPFilePath, avatar.SaveTOJSONHBVer);
	}
}
