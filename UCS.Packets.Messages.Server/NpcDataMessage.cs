using System;
using System.Collections.Generic;
using System.IO;
using System.Text.RegularExpressions;
using Newtonsoft.Json.Linq;
using UCS.Core;
using UCS.Files;
using UCS.Files.CSV_Logic;
using UCS.Helpers.List;
using UCS.Logic.Enums;
using UCS.Logic.Manager;

namespace UCS.Packets.Messages.Server;

internal class NpcDataMessage : Message
{
	internal int LevelID;

	internal bool doGenerateBase = false;

	internal bool doNewGenerateBase = false;

	internal bool doLoadEditorBase = false;

	internal string EditorXlsxName;

	internal double NewGenerator_Difficulty = double.NaN;

	internal string LayoutOverride = "";

	internal string LevelOverride = "";

	internal int RandomBaseDefenseValue = 1;

	internal int SingleTypeBuildingGlobalID = 0;

	internal long AttackPlayerID = -1L;

	internal int CoopBaseTileIndex = -1;

	internal bool ScoutMode = false;

	internal string LevelFileOverride = "";

	// Coop: the LIVE level content (sabotage deletes buildings from the stored
	// JSON). Wins over every file resolution — the client must load exactly the
	// JSON the server's mirrored sabotage pick ran over, or later sabotages
	// would pick by stale indices.
	internal string LevelJsonOverride = "";

	internal int NpcGlobalIdOverride = 0;

	internal int BaseGeneratorSeed = -1;

	internal int WarFactoryArtifactType = 999;

	private static string ResolveSafeLevelPath(string levelPath)
	{
		if (string.IsNullOrWhiteSpace(levelPath))
		{
			return "level/generate/harbor_empty.json";
		}
		string normalized = levelPath.Replace("\\", "/").Trim();
		if (File.Exists(Path.Combine("Gamefiles", normalized)))
		{
			return normalized;
		}
		string lower = normalized.ToLowerInvariant();
		if (lower.StartsWith("layout/") && lower.EndsWith(".level"))
		{
			string fallbackFile = Path.GetFileNameWithoutExtension(normalized) + ".json";
			if (File.Exists(Path.Combine("Gamefiles", fallbackFile)))
			{
				Logger.WriteDebug($"[NpcData] layout level fallback -> {fallbackFile}");
				return fallbackFile;
			}
			string levelRoot = Path.Combine("level", fallbackFile).Replace("\\", "/");
			if (File.Exists(Path.Combine("Gamefiles", levelRoot)))
			{
				Logger.WriteDebug($"[NpcData] layout level fallback -> {levelRoot}");
				return levelRoot;
			}
		}
		Match megaMatch = Regex.Match(lower, @"^level/megabase/stage(\d+)\.json$");
		if (megaMatch.Success && int.TryParse(megaMatch.Groups[1].Value, out int requestedStage))
		{
			string selected = ResolveClosestMegabaseStage(requestedStage);
			if (!string.IsNullOrEmpty(selected))
			{
				Logger.WriteDebug($"[NpcData] megabase stage fallback -> {selected}");
				return $"level/megabase/{selected}";
			}
		}
		Logger.WriteDebug($"[NpcData] missing level file '{levelPath}', using fallback harbor_empty");
		return "level/generate/harbor_empty.json";
	}

	private static string ResolveClosestMegabaseStage(int requestedStage)
	{
		for (int stage = requestedStage; stage >= 1; stage--)
		{
			string candidate = $"stage{stage}.json";
			if (File.Exists(Path.Combine("Gamefiles", "level/megabase", candidate)))
			{
				return candidate;
			}
		}
		return File.Exists(Path.Combine("Gamefiles", "level/megabase/dummy.json")) ? "dummy.json" : null;
	}

	private static string ReadSafeLevel(string levelPath)
	{
		string safePath = ResolveSafeLevelPath(levelPath);
		string fullPath = Path.Combine("Gamefiles", safePath);
		return File.ReadAllText(fullPath);
	}

	public NpcDataMessage(Device client)
		: base(client)
	{
		Identifier = 24133;
	}

	internal override void Encode()
	{
		if (!ScoutMode)
		{
			Device.PlayerState = State.IN_BATTLE;
		}
		// P1: remember the NPC target so the next replay references it
		Device.PendingBattleTargetId = (long)LevelID;
		Device.PendingBattleIsNpc = true;
		Device.Player.Avatar.CalculateAvatarExp();
		Device.Player.Avatar.refreshHQLevel();
		Device.Player.Avatar.refreshArtifactBoosts();
		Logger.WriteDebug("refreshArtifactBoosts ing..");
		int num = Device.Player.Avatar.refreshBoatLevel();
		Logger.WriteDebug($"boat_count -> {num}");
		JObject jObject = JObject.Parse(File.ReadAllText("Config/test_values.json"));
		Random random = new Random();
		bool flag = false;
		int num2 = LevelID >> 8;
		int num3 = LevelID - (num2 << 8);
		int globalID = num2 + 38000000;
		Logger.WriteDebug($"RegionIndex: {num2}, RegionNodeIndex: {num3}");
		string text = "";
		if (NpcGlobalIdOverride > 0)
		{
			for (int gi = 0; gi < CSVManager.Tables.DataTables[17].Datas.Count; gi++)
			{
				Npcs npcsById = (Npcs)CSVManager.Tables.DataTables[17].Datas[gi];
				if (npcsById.GetGlobalID() == NpcGlobalIdOverride)
				{
					text = npcsById.LevelFile;
					Logger.WriteDebug("[NpcData] Resolved level from NPCGlobalID " + NpcGlobalIdOverride + " -> " + text);
					break;
				}
			}
		}
		if (string.IsNullOrEmpty(text))
		{
			if (!string.IsNullOrEmpty(LevelFileOverride))
			{
				text = LevelFileOverride;
				Logger.WriteDebug("[Coop] LevelFileOverride=" + text);
			}
			else
			{
				Regions regions = CSVManager.Tables.GetWithGlobalID(globalID) as Regions;
				if (regions != null && regions.LevelFile != null && num3 >= 0 && num3 < regions.LevelFile.Length && !string.IsNullOrEmpty(regions.LevelFile[num3]))
				{
					text = regions.LevelFile[num3];
				}
				else
				{
					Logger.WriteDebug($"[NpcData] Invalid region lookup for globalID={globalID}, tile={LevelID}, using fallback harbor_empty.json");
					text = "level/generate/harbor_empty.json";
				}
			}
		}
		if (string.IsNullOrEmpty(text))
		{
			Logger.WriteDebug("[NpcData] Level path empty, using fallback harbor_empty.json");
			text = "level/generate/harbor_empty.json";
		}
		if (string.IsNullOrEmpty(LevelFileOverride) && num2 == 23 && num3 == 0)
		{
			Logger.WriteDebug("恐怖博士的热带岛，启动！");
			text = "level/generate/small_b_dummy.json";
		}
		else if (num2 == 33 && num3 == 1)
		{
			Logger.WriteDebug("恐怖博士的火山岛，启动！");
			text = "level/generate/enemybase_dummy.json";
		}
		else if (string.Compare(text, "level/reference/hq1.json") == 0)
		{
			string[] array = new string[7] { "hq10-11", "hq12-13", "hq14-15", "hq16-17", "hq18-19", "hq20-21", "hq22" };
			int num4 = random.Next(0, array.Length);
			string[] files = Directory.GetFiles($"Gamefiles/level/mercenarybase/{array[num4]}", "*.json");
			if (files.Length == 0)
			{
				text = "level/generate/harbor_empty.json";
				Logger.WriteDebug("[NpcData] mercenarybase templates missing, using harbor_empty");
			}
			else
			{
				int num5 = random.Next(0, files.Length);
				text = files[num5].Replace("\\", "/").Replace("Gamefiles/", "");
			}
			Logger.WriteDebug("检测到NPC为帝国基地。");
			flag = true;
		}
		else if (string.Compare(text, "level/megabase/dummy.json") == 0)
		{
			int num6 = Device.Player.Avatar.MegabaseCompletedStageCount + 1;
			try
			{
				text = $"level/megabase/stage{num6}.json";
				Logger.WriteDebug($"玩家 {Device.Player.Avatar.UserID} 进入了 超级基地 第{num6}阶段");
			}
			catch (FileNotFoundException)
			{
				Logger.WriteDebug($"试图进入超级基地，但是level/megabase/stage{num6}.json 未找到。");
				text = "level/megabase/dummy.json";
			}
		}
		else if (num2 == 10 && num3 == 3)
		{
			Logger.WriteDebug("超级螃蟹，启动！");
			text = "level/generate/octobase.json";
		}
		else if (text == null)
		{
			string[] files2 = Directory.GetFiles("Gamefiles/level/base", "*.json");
			if (files2.Length == 0)
			{
				text = "level/generate/harbor_empty.json";
				Logger.WriteDebug("[NpcData] base templates missing, using harbor_empty");
			}
			else
			{
				int num7 = random.Next(0, files2.Length);
				text = files2[num7].Replace("\\", "/").Replace("Gamefiles/", "");
				Logger.WriteDebug("警告：现在基地会采用随机NPC基地。");
			}
		}
		// Detect outpost attacks: set pending fields on Device so EndCombatCommand can capture.
		Device.PendingOutpostLevelId   = 0;
		Device.PendingOutpostNpcName   = null;
		Device.PendingOutpostLevelFile = null;
		if (text != null && text.StartsWith("level/outpost/"))
		{
			for (int oi = 0; oi < CSVManager.Tables.DataTables[17].Datas.Count; oi++)
			{
				Npcs onpc = (Npcs)CSVManager.Tables.DataTables[17].Datas[oi];
				if (onpc.LevelFile == text)
				{
					Device.PendingOutpostLevelId    = LevelID;
					Device.PendingOutpostNpcName    = onpc.Name;
					Device.PendingOutpostLevelFile  = text;
					Device.PendingOutpostRes        = onpc.OutpostRes;
					Device.PendingOutpostProduction = onpc.OutpostProduction;
					Logger.WriteDebug($"[Outpost] Attacking outpost tile {LevelID} ({onpc.Name}) res={onpc.OutpostRes}");
					break;
				}
			}
		}

		Logger.WriteDebug("level_file_path: " + text);
		List<Data> datas = CSVManager.Tables.DataTables[17].Datas;
		int num8 = NpcGlobalIdOverride > 0 ? NpcGlobalIdOverride : 17000000;
		if (NpcGlobalIdOverride <= 0)
		{
			for (int i = 0; i < CSVManager.Tables.DataTables[17].Datas.Count; i++)
			{
				if (((Npcs)CSVManager.Tables.DataTables[17].Datas[i]).LevelFile == text)
				{
					num8 = i + 17000000;
					break;
				}
			}
		}
		// Achievement battle-kind marker, from the same npcs.csv row the level
		// resolved to. The client's buildingDestroyed (@0x2a3d24) dispatches on
		// the LogicNpcData flags of the defended base: boss (win_boss), event
		// (win_event) and gearheart ride different flags; our csv mirror of those
		// flags is IsEvent / IsGearheartEvent / the level/bossfight/ level files.
		Device.PendingBattleNpcKind = 0;
		Device.PendingBattleNpcName = null;
		int npcRowIndex = num8 - 17000000;
		Npcs npcRow = (npcRowIndex >= 0 && npcRowIndex < datas.Count) ? (Npcs)datas[npcRowIndex] : null;
		if (npcRow != null)
		{
			if (npcRow.IsGearheartEvent)
			{
				Device.PendingBattleNpcKind = 3;
			}
			else if (npcRow.IsEvent)
			{
				Device.PendingBattleNpcKind = 2;
			}
			else if (text != null && text.StartsWith("level/bossfight/boss", StringComparison.Ordinal))
			{
				Device.PendingBattleNpcKind = 1;
			}
			if (Device.PendingBattleNpcKind != 0)
			{
				Device.PendingBattleNpcName = npcRow.Name;
				Logger.Write($"[Achievement] npc battle kind {Device.PendingBattleNpcKind} ({npcRow.Name}) for tile {LevelID}");
			}
		}
		JObject jsonObject = Device.Player.homeBaseManager.jsonObject;
		JArray jArray = (JArray)jsonObject["buildings"];
		Data.AddInt(0);
		string text2;
		text = ResolveSafeLevelPath(text);
		text2 = ReadSafeLevel(text);
		if (!string.IsNullOrEmpty(LevelJsonOverride))
		{
			text2 = LevelJsonOverride;
		}
		try
		{
			JObject.Parse(text2);
		}
		catch (Exception exJson)
		{
			Logger.WriteDebug("[NpcData] Invalid level json: " + exJson.Message);
			text2 = ReadSafeLevel("level/generate/harbor_empty.json");
		}
		// If this outpost is owned by a player, use their customised defense layout.
		long outpostOwner = OutpostManager.GetOwner(Device.PendingOutpostLevelId);
		if (Device.PendingOutpostLevelId != 0 && outpostOwner > 0)
		{
			string ownerSave = OutpostManager.GetSavePath(outpostOwner, Device.PendingOutpostLevelId);
			if (File.Exists(ownerSave))
			{
				text2 = File.ReadAllText(ownerSave);
				Logger.WriteDebug($"[Outpost] Using owner {outpostOwner}'s defense layout for tile {Device.PendingOutpostLevelId}");
			}
		}
		Logger.WriteDebug("NPC_Data覆盖前测试通过");
		if (LevelID == 0)
		{
			Device.Player.homeBaseManager.ProcessHomeBase();
			text2 = Device.Player.homeBaseManager.jsonObject.ToString();
		}
		if (flag)
		{
			try
			{
				text2 = ((JObject)JObject.Parse(ReadSafeLevel(text))["home"]).ToString();
				num8 = 17000315;
			}
			catch (Exception exFlag)
			{
				Logger.WriteDebug("[NpcData] Failed parsing empire template home block: " + exFlag.Message);
				text2 = ReadSafeLevel("level/generate/harbor_empty.json");
				num8 = 17000315;
			}
		}
		if (flag && NpcBaseGenerationManager.IsEnabled())
		{
			try
			{
				int npcPlayerLevel = Math.Max(1, Device.Player.Avatar.AvatarLevel);
				int npcHqLevel = Math.Min(11, Math.Max(0, Device.Player.Avatar.HQLevel) + 2);
				text2 = NpcBaseGenerationManager.GenerateNpcBase(LevelID, npcPlayerLevel, npcHqLevel);
				Logger.WriteDebug($"已为帝国基地(RegionNodeIndex={LevelID})生成了程序化基地，难度={npcPlayerLevel}，HQ={npcHqLevel}。");
			}
			catch (Exception exGen)
			{
				Logger.WriteDebug("【异常类型】 " + exGen.ToString());
				Logger.WriteDebug("【异常来源】 " + exGen.Message);
				Logger.WriteDebug("【错误源】 " + exGen.Source);
				Logger.WriteDebug("【堆栈信息】 " + exGen.StackTrace);
			}
		}
		if (AttackPlayerID != -1)
		{
			try
			{
				text2 = File.ReadAllText($"Saves/level/{AttackPlayerID}.json");
			}
			catch (FileNotFoundException)
			{
				text2 = File.ReadAllText("Saves/level/0.json");
			}
		}
		if (SingleTypeBuildingGlobalID != 0)
		{
			text2 = ReadSafeLevel("level/harbor_all_3x3.json");
			Regex regex = new Regex("1000120");
			text2 = regex.Replace(text2, SingleTypeBuildingGlobalID.ToString());
		}
		if (doGenerateBase)
		{
			try
			{
				text2 = BaseGeneratorManager.Generate(File.ReadAllText("Config/base_generator_config.json"), RandomBaseDefenseValue, LayoutOverride, BaseGeneratorSeed);
				Logger.WriteDebug(text2);
			}
			catch (Exception ex3)
			{
				Logger.WriteDebug("【异常类型】 " + ex3.ToString());
				Logger.WriteDebug("【异常来源】 " + ex3.Message);
				Logger.WriteDebug("【错误源】 " + ex3.Source);
				Logger.WriteDebug("【堆栈信息】 " + ex3.StackTrace);
			}
		}
		if (doNewGenerateBase)
		{
			try
			{
				string text3 = File.Exists("Config/new_generator_config.json") ? File.ReadAllText("Config/new_generator_config.json") : null;
				NewBaseGenerator newBaseGenerator = new NewBaseGenerator(text3, NewGenerator_Difficulty);
				text2 = newBaseGenerator.Generate();
				LayoutOverride = (text3 == null) ? "" : JObject.Parse(text3).Value<string>("LevelLayout");
			}
			catch (Exception ex4)
			{
				Logger.WriteDebug("【异常类型】 " + ex4.ToString());
				Logger.WriteDebug("【异常来源】 " + ex4.Message);
				Logger.WriteDebug("【错误源】 " + ex4.Source);
				Logger.WriteDebug("【堆栈信息】 " + ex4.StackTrace);
			}
		}
		if (doLoadEditorBase)
		{
			try
			{
				BaseEditorManager baseEditorManager = new BaseEditorManager();
				text2 = baseEditorManager.Load("Config/xlsx/" + EditorXlsxName + ".xlsx");
				LayoutOverride = EditorXlsxName;
			}
			catch (Exception ex5)
			{
				Logger.WriteDebug("【异常类型】 " + ex5.ToString());
				Logger.WriteDebug("【异常来源】 " + ex5.Message);
				Logger.WriteDebug("【错误源】 " + ex5.Source);
				Logger.WriteDebug("【堆栈信息】 " + ex5.StackTrace);
			}
		}
		if (LevelOverride.Length > 0)
		{
			try
			{
				text2 = File.ReadAllText(LevelOverride);
			}
			catch (FileNotFoundException)
			{
				Logger.WriteDebug("试图覆盖level时，找不到文件 " + LevelOverride + "：！");
			}
			catch (DirectoryNotFoundException)
			{
				Logger.WriteDebug("试图覆盖level时，找不到文件目录 " + LevelOverride + "：！");
			}
		}
		Regex regex2 = new Regex("\\s");
		string value = regex2.Replace(text2, "");
		Data.AddString(value);
		Data.AddInt(-1);
		Data.AddRange(Device.Player.Avatar.Encode);
		if (LevelID == 5888)
		{
			num8 = 17000336;
		}
		else if (LevelID == 8449)
		{
			num8 = 17000387;
		}
		else if (LevelID == 14848)
		{
			num8 = 17000693;
		}
		else if (LevelID == 28416)
		{
			num8 = 17000594;
		}
		if (LayoutOverride != null && !LayoutOverride.Equals(""))
		{
			string layoutOverride = LayoutOverride;
			if (1 == 0)
			{
			}
			int num9 = layoutOverride switch
			{
				"factory" => 17000000, 
				"harbor" => 17000001, 
				"enemybase" => 17000002, 
				"med_a" => 17000004, 
				"small_a" => 17000005, 
				"small_b" => 17000006, 
				"mainland_a" => 17000007, 
				"mainland_b" => 17000008, 
				"octobase" => 17000010, 
				"warship" => 17000011, 
				"turtlebase" => 17000012, 
				"playerbase" => 17000315, 
				_ => 17000315, 
			};
			if (1 == 0)
			{
			}
			num8 = num9;
		}
		switch (WarFactoryArtifactType)
		{
		case 0:
			LevelID = 3;
			break;
		case 1:
			LevelID = 2305;
			break;
		case 2:
			LevelID = 11520;
			break;
		case 3:
			LevelID = 2560;
			break;
		}
		// npc-attack reward chances: replicate what libg computes/rolls for this battle.
		NpcAttackRewardChanceLog.Log(Device, LevelID, ScoutMode, num8, text2);
		// battle-rewards: remember the served layout's building count so the
		// GoHome settle rolls the per-building chance drops for the exact level
		// the player fought (scouts keep the previous value's zero — they
		// never raise IN_BATTLE, so the settle ignores them anyway).
		if (!ScoutMode)
		{
			try
			{
				Device.PendingNpcBuildingCount = JObject.Parse(text2).Value<JArray>("buildings")?.Count ?? 0;
			}
			catch
			{
				Device.PendingNpcBuildingCount = 0;
			}
			// The chance-roll seed input: the client computes getInstanceID of
			// THIS gid (num8 % 1e6) for its battle rolls — capture it after every
			// override above so the settle replays the exact level that shipped.
			Device.PendingBattleNpcGlobalId = num8;
		}
		else
		{
			Device.PendingBattleNpcGlobalId = 0;
		}
		Data.AddInt(num8);
		Logger.WriteDebug($"最终的npc_global_id数值：{num8}");
		Data.AddInt(LevelID);
		Data.AddInt(CoopBaseTileIndex);
		Data.AddBool(ScoutMode);
		// The client's decode reads three more ints after the scout flag
		// (NpcDataMessage::decode stores them at +0x50/+0x54/+0x58; none has an
		// accessor and the ctor zeroes them). +0x50 feeds MessageManager+0x1c,
		// +0x54 is threaded into the battle-entry call — stopping the buffer at
		// the bool makes those reads run off the end and the attack crash on
		// level load (garbage values; only heap luck made some battles survive).
		// Ported from fix/loadout-cost-log 6c55088, which never merged here.
		Data.AddInt(0);
		Data.AddInt(LevelID);
		Data.AddInt(0);
		Logger.WriteDebug($"[NpcData] 24133 wire: npc_gid={num8}, tile={LevelID}, coop={CoopBaseTileIndex}, " +
			$"scout={ScoutMode}, tail=0/{LevelID}/0, level='{text}' ({text2.Length} chars)");
		Data.AddRange(TestValueManager.ReadJToken(jObject["NpcDataMessage_end"]));
	}
}
