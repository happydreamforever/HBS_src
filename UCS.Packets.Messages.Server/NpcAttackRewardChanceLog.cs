using System;
using System.Collections.Generic;
using System.Text;
using Newtonsoft.Json.Linq;
using UCS.Core;
using UCS.Files;
using UCS.Files.CSV_Logic;
using UCS.Logic.DataSlots;

namespace UCS.Packets.Messages.Server;

// Replica of the reward-chance math the 30.125 client (libg.so) uses for an attack
// on an npc_base. Every constant/formula below was reversed from the client binary:
//
//   PlayerActionMenu::addLootAndResourceInfo        0x25330c  panel "chance to get" rows
//   LogicHitpointComponent::loot                    0x3081a8  roll per destroyed building
//   LogicHitpointComponent::getRandomArtifactPiece  0x3085e4  artifact piece roll
//   LogicHitpointComponent::getRandomProtoPiece     0x3087e8  prototype part roll
//   LogicHitpointComponent::shouldDropIntel         0x3089f0  intel roll
//
// Chance sources are globals.csv fields of LogicGlobals:
//   ARTIFACT_DROP_CHANCE_BUILDING   +0x1ac   ARTIFACT_DROP_CHANCE_TOWNHALL   +0x1b0
//   PROTO_PART_DROP_CHANCE_BUILDING +0x1b4   PROTO_PART_DROP_CHANCE_TOWNHALL +0x1b8
//   INTEL_CHANCE_PVP                +0x3e8   INTEL_CHANCE_NPC                +0x3ec
internal static class NpcAttackRewardChanceLog
{
	// artifact_bonuses.csv row index 10 ("BoostArtifactDrop") -> avatar boost slot global id.
	// Client looks the statue category up by name: getArtifactBonusByName("BoostArtifactDrop").
	private const int BoostArtifactDropSlotId = 30000010;

	internal static void Log(Device device, int tileId, bool scout, int npcGlobalId, string levelJson)
	{
		try
		{
			StringBuilder sb = new StringBuilder();
			sb.AppendLine($"[AttackReward] === {(scout ? "SCOUT" : "ATTACK")} START ===");
			sb.AppendLine($"[AttackReward] user={device.Player.Avatar.UserID} tile={tileId} npc_gid={npcGlobalId}");

			// --- target npcs.csv row (gid = 17000000 + row index, table 17) ---
			int rowIndex = npcGlobalId - 17000000;
			Npcs npc = null;
			if (rowIndex >= 0 && rowIndex < CSVManager.Tables.DataTables[17].Datas.Count)
			{
				npc = (Npcs)CSVManager.Tables.DataTables[17].Datas[rowIndex];
			}

			// --- panel resource rows (addLootAndResourceInfo): the node bundle; this branch
			//     sends none, so the shown amounts are the generator formula (try_11):
			//     ExpLevel * [400 gold / 250 wood / 120 stone / 60 iron], stone/iron gated ---
			int expLevel = npc?.ExpLevel ?? 0;
			sb.AppendLine($"[AttackReward] npc={npc?.Name ?? "?"} exp_level={expLevel}");
			sb.AppendLine($"[AttackReward] panel: gold={expLevel * 400}");
			sb.AppendLine($"[AttackReward] panel: wood={expLevel * 250}");
			if (expLevel >= 10)
			{
				sb.AppendLine($"[AttackReward] panel: stone={expLevel * 120}");
			}
			if (expLevel >= 20)
			{
				sb.AppendLine($"[AttackReward] panel: iron={expLevel * 60}");
			}

			// --- per destroyed building: artifact piece (rand(1000) < chance permille) ---
			int baseArtifact = GetGlobalInt("ARTIFACT_DROP_CHANCE_BUILDING");
			int boost = device.Player.Avatar.ArtifactBoosts?.GetValueByGlobalID(BoostArtifactDropSlotId) ?? 0;
			int artifactChance = baseArtifact + boost * baseArtifact / 100; // smmul /100, truncate
			sb.AppendLine($"[AttackReward] artifact: base={baseArtifact} permille, statue_boost={boost}% -> {artifactChance} permille per building (roll rand(1000))");

			// rarity split: artifacts.csv rows of this level's artifact type, weights = PieceDropChance
			int type = 1; // plain npc_base level = ArtifactType 1 (event stages remap the tile instead)
			int totalWeight = 0;
			List<string> rarityLines = new List<string>();
			foreach (Data d in CSVManager.Tables.DataTables[29].Datas)
			{
				if (string.IsNullOrEmpty(d.Row.Name) || d.Row.Table.Columns["ArtifactType"] == null)
				{
					continue;
				}
				string rawType = d.Row.Table.Columns["ArtifactType"]._data[d.Row._start];
				string rawDrop = d.Row.Table.Columns["PieceDropChance"]._data[d.Row._start];
				string piece = d.Row.Table.Columns["PieceResource"]._data[d.Row._start];
				if (!int.TryParse(rawType, out int rowType) || !int.TryParse(rawDrop, out int weight) || rowType != type)
				{
					continue;
				}
				totalWeight += weight;
				rarityLines.Add($"{piece} {weight}/{totalWeight}");
			}
			foreach (string line in rarityLines)
			{
				sb.AppendLine($"[AttackReward] artifact rarity: {line} of total {totalWeight} (pick rand({totalWeight}))");
			}

			// town hall destroyed: guaranteed piece counts straight from npcs.csv (NPC path)
			sb.AppendLine($"[AttackReward] artifact TH guarantee: common={npc?.CommonArtifactPiecesFromTownHall ?? 0} rare={npc?.RareArtifactPiecesFromTownHall ?? 0} epic={npc?.EpicArtifactPiecesFromTownHall ?? 0}");

			// --- per destroyed building: prototype part (rand(1000) < chance permille, then rand(4)) ---
			int protoChance = GetGlobalInt("PROTO_PART_DROP_CHANCE_BUILDING");
			sb.AppendLine($"[AttackReward] prototype part: {protoChance} permille per building (townhall-only constant {GetGlobalInt("PROTO_PART_DROP_CHANCE_TOWNHALL")} is not used on this path)");

			// --- per destroyed building: intel (rand(100) < chance percent) ---
			int heldIntel = 0; // server does not persist intel (IntelMessage 24352 is a stub)
			int intelChance = GetGlobalInt("INTEL_CHANCE_NPC") + heldIntel * 10;
			sb.AppendLine($"[AttackReward] intel: base={GetGlobalInt("INTEL_CHANCE_NPC")}% +10%/held(held={heldIntel}) -> {intelChance}% per building (roll rand(100); pvp would be {GetGlobalInt("INTEL_CHANCE_PVP")}%)");

			// --- aggregate over the level's buildings (loot() rolls once per destroyed building) ---
			int buildings = 0;
			try
			{
				if ((JObject.Parse(levelJson)["buildings"] as JArray) is JArray arr)
				{
					buildings = arr.Count;
				}
			}
			catch
			{
				// keep 0 on malformed json; Encode() already fell back to a safe level
			}
			sb.AppendLine($"[AttackReward] buildings={buildings}");
			sb.AppendLine($"[AttackReward] expected: artifacts={(buildings * artifactChance) / 1000.0:0.##} proto={(buildings * protoChance) / 1000.0:0.##} intel={(buildings * intelChance) / 100.0:0.##}");
			sb.AppendLine("[AttackReward] === END ===");
			Logger.WriteDebug(sb.ToString());
		}
		catch (Exception ex)
		{
			Logger.WriteDebug("[AttackReward] log failed: " + ex.Message);
		}
	}

	private static int GetGlobalInt(string name)
	{
		foreach (Data d in CSVManager.Tables.DataTables[14].Datas)
		{
			if (d is Globals g && g.Name == name)
			{
				return g.NumberValue;
			}
		}
		return 0;
	}
}
