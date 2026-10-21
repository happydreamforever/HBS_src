using System;
using Newtonsoft.Json.Linq;
using UCS.Core;
using UCS.Files.CSV_Logic;
using UCS.Helpers.Binary;
using UCS.Logic;
using UCS.Logic.DataSlots;

namespace UCS.Packets.Commands.Client;

internal class TrainUnitCommand : Command
{
	internal int ObjectIndex;

	internal int AlwaysZero;

	internal int TroopID;

	internal int CommandEndValue;

	public TrainUnitCommand(Reader Reader, Device Device, int ID)
		: base(Reader, Device, ID)
	{
	}

	internal override void Decode()
	{
		ObjectIndex = Reader.ReadInt32();
		AlwaysZero = Reader.ReadInt32();
		TroopID = Reader.ReadInt32();
		CommandEndValue = Reader.ReadInt32();
	}

	internal override void Process()
	{
		JObject jsonObject = Device.Player.homeBaseManager.jsonObject;
		int num = ObjectIndex - 500000000;
		int index = jsonObject["buildings"][num].Value<int>("boat_index");
		int num2 = jsonObject["buildings"][num].Value<int>("lvl");
		JArray jArray = Device.Player.Avatar.BoatsInfo.SaveDataSlotList();
		JArray jArray2 = Device.Player.Avatar.BoatLevel.SaveDataSlotList();
		int housingSpace = ((Characters)CSVManager.Tables.GetWithGlobalID(TroopID)).HousingSpace;
		int num3 = ((Buildings)CSVManager.Tables.GetWithGlobalID(1000017)).HousingSpace[num2];
		Console.WriteLine($"troop_space -> {housingSpace}");
		Console.WriteLine($"housing_space -> {num3}");
		jArray[index]["global_id"] = TroopID;
		jArray[index]["value"] = num3 / housingSpace;
		jArray2[index]["value"] = num2;
		Device.Player.Avatar.BoatsInfo = DataSlotList.LoadDataSlotList(jArray);
		Device.Player.Avatar.BoatLevel = DataSlotList.LoadDataSlotList(jArray2);
		Console.WriteLine($"ObjectIndex -> {ObjectIndex}");
		Console.WriteLine($"AlwaysZero -> {AlwaysZero}");
		Console.WriteLine($"TroopID -> {TroopID}");
		Console.WriteLine($"CommandEndValue -> {CommandEndValue}");
		LogCost(num3 / housingSpace);
	}

	// The client charges the load locally — TrainingCost of the troop at the
	// avatar's armory level for every unit the boat takes on (the same math
	// LoadoutCost mirrors for preset loads) — so mirror the numbers into the
	// server log: gold total plus the diamonds instantly training them would
	// price (getSpeedUpCost over TrainingTime x count).
	private void LogCost(int count)
	{
		Characters troop = (Characters)CSVManager.Tables.GetWithGlobalID(TroopID);
		if (troop == null || count < 1)
		{
			return;
		}
		int level = 0;
		if (Device.Player.Avatar.CharacterLevel != null)
		{
			foreach (DataSlot slot in Device.Player.Avatar.CharacterLevel)
			{
				if (slot != null && slot.Data == TroopID)
				{
					level = slot.Value;
					break;
				}
			}
		}
		string[] costs = troop.TrainingCost;
		int unitCost = 0;
		if (costs != null && costs.Length > 0)
		{
			int li = level < 0 ? 0 : level >= costs.Length ? costs.Length - 1 : level;
			int.TryParse(costs[li], out unitCost);
		}
		int trainSeconds = troop.TrainingTime * count;
		Logger.Write($"[Cost] TrainUnit player {Device.Player.Avatar.UserID} {troop.Name} x{count} " +
			$"(level {level}) on boat {ObjectIndex}: {count} * {unitCost} = {count * unitCost} gold" +
			(trainSeconds > 0
				? $"; instant-train {trainSeconds} s -> {GamePlayUtil.getSpeedUpCost(trainSeconds)} diamonds"
				: ""));
	}
}
