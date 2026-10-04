using System;
using Newtonsoft.Json.Linq;
using UCS.Core;
using UCS.Core.Network;
using UCS.Files.CSV_Logic;
using UCS.Helpers.Binary;
using UCS.Logic;
using UCS.Packets.Messages.Server;

namespace UCS.Packets.Commands.Client;

internal class UpgradeBuildingCommand : Command
{
	internal int ObjectIndex;

	internal bool IsInstant;

	internal int CommandEndValue;

	public UpgradeBuildingCommand(Reader Reader, Device Device, int ID)
		: base(Reader, Device, ID)
	{
	}

	internal override void Decode()
	{
		ObjectIndex = Reader.ReadInt32();
		IsInstant = Reader.ReadBoolean();
		CommandEndValue = Reader.ReadInt32();
	}

	internal override void Process()
	{
		Console.WriteLine($"ObjectIndex -> {ObjectIndex}");
		Console.WriteLine($"IsInstant -> {IsInstant}");
		Console.WriteLine($"CommandEndValue -> {CommandEndValue}");
		JObject jsonObject = Device.Player.homeBaseManager.jsonObject;
		int num = ObjectIndex - 500000000;
		JObject buildingObj = (JObject)jsonObject["buildings"][num];
		int globalID = buildingObj.Value<int>("data");
		int currentLevel = buildingObj.Value<int>("lvl");
		int targetLevel = currentLevel + 1;

		// Total build time for the next level, in seconds.
		// Buildings without a CSV entry default to 1 second so they still tick.
		int totalTime = GamePlayUtil.BuildTimeToSeconds(globalID, currentLevel);
		if (totalTime < 1) totalTime = 1;

		// Instant upgrade (Gem speed-up of an already-finishing timer, OR dev cheat).
		// The lvl bump happens immediately and no const_t is written.
		if (IsInstant)
		{
			// 客户端 LogicUpgradeBuildingCommand::execute (libg 0x2b6ffa) 的秒升收费：
			//   resD  = calculateResourceDiamondCost(cost, cost)   0x2b7066 —— 按下一级
			//           完整造价买断(needed=have=cost, 比例恒为 1, 与钱包无关)
			//   spdD  = getSpeedUpCostUpgradeBuildings(T, T)       0x2b708a —— 全程加速费
			//   total = resD + spdD;  useDiamonds(total)           0x2b7090/0x2b70aa
			// 旧代码这里一分钱钻石都不收 —— 客户端弹窗有价、服务器免费, 就是两边对不上的原因。
			int[] cost = GamePlayUtil.BuildCostToArray(globalID, currentLevel);
			MapCost(cost, out int goldCost, out int woodCost, out int stoneCost, out int ironCost);
			int resourcePart = GamePlayUtil.getResourceBundlePrice(goldCost, woodCost, stoneCost, ironCost);
			int speedUpPart = GamePlayUtil.getSpeedUpCostUpgradeBuildings(totalTime, totalTime);
			int diamondCost = resourcePart + speedUpPart;
			Console.WriteLine($"BuildCost -> gold:{goldCost} wood:{woodCost} stone:{stoneCost} iron:{ironCost} time:{totalTime}s");
			Console.WriteLine($"DiamondCost -> {diamondCost} (resources {resourcePart} + speedup {speedUpPart})");
			if (Device.Player.Avatar.Resource_Diamonds < diamondCost)
			{
				Console.WriteLine("UpgradeBuildingCommand: not enough diamonds");
				return;
			}
			Device.Player.Avatar.Resource_Diamonds -= diamondCost;

			buildingObj["lvl"] = targetLevel;
			if (buildingObj["const_t"] != null) buildingObj.Remove("const_t");
			var buildingData = (Buildings)CSVManager.Tables.GetWithGlobalID(globalID);
			if (buildingData.XpGain != null && targetLevel < buildingData.XpGain.Length)
				Device.Player.Avatar.AvatarExp += buildingData.XpGain[targetLevel];
			PlayerSaveMysqlMirror.Save(Device.Player);
		}
		else
		{
			// Normal upgrade: write the countdown timer. The building is
			// already at the displayed Level (currentLevel + 1). We remove
			// "prot_t" so the client distinguishes this as an upgrade rather
			// than a fresh construction (which carries prot_t = 99999).
			buildingObj["lvl"] = targetLevel;
			buildingObj["const_t"] = totalTime;
			// Upgrades don't carry the prot_t flag.
			if (buildingObj["prot_t"] != null) buildingObj.Remove("prot_t");
		}

		Device.Player.homeBaseManager.ProcessAndSave();
	}

	private static void MapCost(int[] cost, out int gold, out int wood, out int stone, out int iron)
	{
		gold = 0;
		wood = 0;
		stone = 0;
		iron = 0;
		if (cost == null || cost.Length == 0)
		{
			return;
		}

		if (cost.Length >= 4)
		{
			gold = cost[0];
			wood = cost[1];
			stone = cost[2];
			iron = cost[3];
			return;
		}

		if (cost.Length == 3)
		{
			wood = cost[0];
			stone = cost[1];
			iron = cost[2];
			return;
		}

		if (cost.Length == 2)
		{
			wood = cost[0];
			stone = cost[1];
			return;
		}

		wood = cost[0];
	}
}
