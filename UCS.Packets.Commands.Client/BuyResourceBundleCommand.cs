using System;
using Newtonsoft.Json.Linq;
using UCS.Core;
using UCS.Core.Network;
using UCS.Files.CSV_Logic;
using UCS.Helpers.Binary;
using UCS.Logic;
using UCS.Packets.Messages.Server;

namespace UCS.Packets.Commands.Client;

internal class BuyResourceBundleCommand : Command
{
	internal byte AlwaysOne;

	internal int Always502;

	internal int BuildingIndex;

	internal bool IsInstant;

	internal int value1;

	internal int value2;

	public BuyResourceBundleCommand(Reader Reader, Device Device, int ID)
		: base(Reader, Device, ID)
	{
	}

	internal override void Decode()
	{
		AlwaysOne = Reader.ReadByte();
		Always502 = Reader.ReadInt32();
		BuildingIndex = Reader.ReadInt32();
		IsInstant = Reader.ReadBoolean();
		value1 = Reader.ReadInt32();
		value2 = Reader.ReadInt32();
	}

	internal override void Process()
	{
		Console.WriteLine($"AlwaysOne -> {AlwaysOne}");
		Console.WriteLine($"Always502 -> {Always502}");
		Console.WriteLine($"BuildingIndex -> {BuildingIndex}");
		Console.WriteLine($"IsInstant -> {IsInstant}");
		Console.WriteLine($"value1 -> {value1}");
		Console.WriteLine($"value2 -> {value2}");

		if (AlwaysOne != 1 || Always502 != 502)
		{
			Console.WriteLine("BuyResourceBundleCommand: unexpected wrapper header, skipping");
			return;
		}

		JObject jsonObject = Device.Player.homeBaseManager.jsonObject;
		JArray buildings = (JArray)jsonObject["buildings"];
		int index = BuildingIndex - 500000000;
		if (index < 0 || index >= buildings.Count)
		{
			Console.WriteLine($"BuyResourceBundleCommand: invalid BuildingIndex {BuildingIndex}");
			return;
		}

		JObject building = (JObject)buildings[index];
		int globalId = building.Value<int>("data");
		int level = building.Value<int>("lvl");
		Buildings buildingDef = (Buildings)CSVManager.Tables.GetWithGlobalID(globalId);
		if (buildingDef == null)
		{
			Console.WriteLine($"BuyResourceBundleCommand: unknown building data {globalId}");
			return;
		}

		if (level < 0 || level >= buildingDef.BuildCost.Length)
		{
			Console.WriteLine($"BuyResourceBundleCommand: no upgrade cost for {globalId} at level {level}");
			return;
		}

		int[] cost = GamePlayUtil.BuildCostToArray(globalId, level);
		MapCost(cost, out int goldCost, out int woodCost, out int stoneCost, out int ironCost);

		int goldHave = Device.Player.Avatar.Resource_Resource1;
		int woodHave = Device.Player.Avatar.Resource_Resource2;
		int stoneHave = Device.Player.Avatar.Resource_Resource3;
		int ironHave = Device.Player.Avatar.Resource_Resource4;
		int missingGold = Math.Max(0, goldCost - goldHave);
		int missingWood = Math.Max(0, woodCost - woodHave);
		int missingStone = Math.Max(0, stoneCost - stoneHave);
		int missingIron = Math.Max(0, ironCost - ironHave);
		// 客户端口径（LogicBuyResourceBundleCommand::execute 0x2ad232）：按完整造价取基准价，
		// 再乘 缺口/造价 的比例 —— have 参数传 cost，不是 missing。
		int diamondCost = GamePlayUtil.getResourceBundlePrice(goldCost, woodCost, stoneCost, ironCost,
			goldHave, woodHave, stoneHave, ironHave);

		Console.WriteLine($"Required -> gold:{goldCost} wood:{woodCost} stone:{stoneCost} iron:{ironCost}");
		Console.WriteLine($"Wallet   -> gold:{goldHave} wood:{woodHave} stone:{stoneHave} iron:{ironHave}");
		Console.WriteLine($"Missing  -> gold:{missingGold} wood:{missingWood} stone:{missingStone} iron:{missingIron}");
		Console.WriteLine($"DiamondCost -> {diamondCost}");

		if (diamondCost > 0)
		{
			if (Device.Player.Avatar.Resource_Diamonds < diamondCost)
			{
				Console.WriteLine("BuyResourceBundleCommand: not enough diamonds");
				return;
			}

			Device.Player.Avatar.Resource_Diamonds -= diamondCost;
			Device.Player.Avatar.Resource_Resource1 += missingGold;
			Device.Player.Avatar.Resource_Resource2 += missingWood;
			Device.Player.Avatar.Resource_Resource3 += missingStone;
			Device.Player.Avatar.Resource_Resource4 += missingIron;
		}

		if (level + 1 < buildingDef.LevelCount)
		{
			building["lvl"] = level + 1;
		}
		else
		{
			Console.WriteLine($"BuyResourceBundleCommand: building {globalId} already at max level");
		}

		Device.Player.homeBaseManager.ProcessAndSave();
		PlayerSaveMysqlMirror.Save(Device.Player);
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
