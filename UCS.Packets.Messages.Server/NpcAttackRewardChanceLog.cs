using System;
using System.Collections.Generic;
using System.Text;
using Newtonsoft.Json.Linq;
using UCS.Core;
using UCS.Files;
using UCS.Files.CSV_Logic;
using UCS.Logic.DataSlots;

namespace UCS.Packets.Messages.Server;

// Replica of the reward-chance math the 30.125 client (libg.so) applies when an npc_base
// battle starts. Constants/formulas reversed from the client binary:
//
//   LogicHitpointComponent::loot                    0x3081a8  roll per destroyed building
//   LogicHitpointComponent::getRandomArtifactPiece  0x3085e4  artifact piece roll
//   LogicHitpointComponent::getRandomProtoPiece     0x3087e8  prototype part roll
//   LogicHitpointComponent::shouldDropIntel         0x3089f0  intel roll (townhall path only)
//   LogicHitpointComponent::shouldDropExtraVp       0x308924  vp roll (townhall path only)
//   PlayerActionMenu::addLootAndResourceInfo        0x25330c  panel "chance to get" rows
//
// loot() forks on the townhall: regular buildings roll ARTIFACT_DROP_CHANCE_BUILDING (+0x1ac)
// and PROTO_PART_DROP_CHANCE_BUILDING (+0x1b4); the TH/CC of levels with level[+0x132]==0
// (plain npc_base levels) rolls ARTIFACT_DROP_CHANCE_TOWNHALL (+0x1b0) and
// PROTO_PART_DROP_CHANCE_TOWNHALL (+0x1b8) instead and is the ONLY place intel (+0x3ec)
// and extra VP are rolled, plus the guaranteed npc-row TH piece counts.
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
			//     writes zeros in PlayerMapState.EncodeNode, so rows show 0/hidden. The
			//     generator formula (try_11) is what the bundle would carry:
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

			// --- statue boost shared by every artifact roll ---
			int baseRegular = GetGlobalInt("ARTIFACT_DROP_CHANCE_BUILDING");
			int baseTownhall = GetGlobalInt("ARTIFACT_DROP_CHANCE_TOWNHALL");
			int boost = device.Player.Avatar.ArtifactBoosts?.GetValueByGlobalID(BoostArtifactDropSlotId) ?? 0;
			int chanceRegular = baseRegular + boost * baseRegular / 100;         // smmul /100, truncate
			int chanceTownhall = baseTownhall + boost * baseTownhall / 100;
			sb.AppendLine($"[AttackReward] artifact regular building: {chanceRegular} permille (base {baseRegular} + boost {boost}%), roll rand(1000) per building");
			sb.AppendLine($"[AttackReward] artifact townhall: {chanceTownhall} permille (base {baseTownhall} + boost {boost}%), roll rand(1000) once");

			// rarity split: artifacts.csv rows of this level's artifact type, weights = PieceDropChance
			int type = 1; // plain npc_base level = ArtifactType 1 (event stages remap the tile instead)
			int totalWeight = 0;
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
				sb.AppendLine($"[AttackReward] artifact rarity: {piece} {weight}/{totalWeight} (pick rand({totalWeight}))");
			}

			// town hall destroyed: guaranteed piece counts straight from npcs.csv (NPC path)
			sb.AppendLine($"[AttackReward] artifact TH guarantee: common={npc?.CommonArtifactPiecesFromTownHall ?? 0} rare={npc?.RareArtifactPiecesFromTownHall ?? 0} epic={npc?.EpicArtifactPiecesFromTownHall ?? 0}");

			// --- prototype parts: regular buildings never roll (0 permille); the TH rolls
			//     PROTO_PART_DROP_CHANCE_TOWNHALL, then rand(4) over ProtoPart1..4 ---
			sb.AppendLine($"[AttackReward] prototype part: regular={GetGlobalInt("PROTO_PART_DROP_CHANCE_BUILDING")} permille, townhall={GetGlobalInt("PROTO_PART_DROP_CHANCE_TOWNHALL")} permille (roll rand(1000) once at the TH)");

			// --- intel: townhall path only, rand(100) < INTEL_CHANCE_NPC + 10*held ---
			int heldIntel = 0; // server does not persist intel (IntelMessage 24352 is a stub)
			int intelChance = GetGlobalInt("INTEL_CHANCE_NPC") + heldIntel * 10;
			sb.AppendLine($"[AttackReward] intel: {intelChance}% (base {GetGlobalInt("INTEL_CHANCE_NPC")} +10%/held, held={heldIntel}), roll rand(100) once at the TH; pvp would be {GetGlobalInt("INTEL_CHANCE_PVP")}%");

			// --- aggregate over the level's buildings (loot() rolls once per destroyed building;
			//     exactly one of them is the TH) ---
			int buildings = 0;
			try
			{
				if (JObject.Parse(levelJson)["buildings"] is JArray arr)
				{
					buildings = arr.Count;
				}
			}
			catch
			{
				// keep 0 on malformed json; Encode() already fell back to a safe level
			}
			int regularBuildings = Math.Max(0, buildings - 1);
			sb.AppendLine($"[AttackReward] buildings={buildings} (regular={regularBuildings}, townhall=1)");
			sb.AppendLine($"[AttackReward] expected: artifacts={(regularBuildings * chanceRegular + chanceTownhall) / 1000.0:0.##} proto={(regularBuildings * GetGlobalInt("PROTO_PART_DROP_CHANCE_BUILDING") + GetGlobalInt("PROTO_PART_DROP_CHANCE_TOWNHALL")) / 1000.0:0.##} intel={intelChance / 100.0:0.##}");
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
