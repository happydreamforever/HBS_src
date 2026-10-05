using Newtonsoft.Json.Linq;
using UCS.Core;
using UCS.Files.CSV_Logic;
using UCS.Helpers.Binary;
using UCS.Logic;
using UCS.Logic.DataSlots;
using UCS.Logic.Manager;

namespace UCS.Packets.Commands.Client;

internal class UpgradeUnitCommand : Command
{
	internal int BuildingIndex;

	internal int GlobalTableID;

	internal int UpgradeGlobalID;

	internal bool IsInstant;

	internal int CommandEndValue;

	public UpgradeUnitCommand(Reader Reader, Device Device, int ID)
		: base(Reader, Device, ID)
	{
	}

	internal override void Decode()
	{
		BuildingIndex = Reader.ReadInt32();
		GlobalTableID = Reader.ReadInt32();
		UpgradeGlobalID = Reader.ReadInt32();
		IsInstant = Reader.ReadBoolean();
		CommandEndValue = Reader.ReadInt32();
	}

	internal override void Process()
	{
		int globalType = UpgradeGlobalID / 1000000;
		JObject homeJson = Device.Player.homeBaseManager.jsonObject;
		JArray buildings = (JArray)homeJson["buildings"];

		if (BuildingIndex >= 0 && BuildingIndex < buildings.Count)
		{
			JObject armory = (JObject)buildings[BuildingIndex];
			int armoryData = armory.Value<int>("data");
			if (armoryData != 1000018)
			{
				Logger.WriteWarning($"UpgradeUnitCommand: BuildingIndex={BuildingIndex} is data={armoryData}, expected Armory(1000018). Falling back to direct upgrade.");
				ApplyDirectUpgrade(globalType);
				return;
			}

			if (armory["unit_upg"] != null)
			{
				Logger.WriteWarning($"UpgradeUnitCommand: Armory already has an upgrade in progress. Falling back to direct upgrade.");
				ApplyDirectUpgrade(globalType);
				return;
			}
		}
		else
		{
			Logger.WriteWarning($"UpgradeUnitCommand: BuildingIndex={BuildingIndex} out of range ({buildings.Count} buildings). Falling back to direct upgrade.");
			ApplyDirectUpgrade(globalType);
			return;
		}

		if (IsInstant)
		{
			ApplyDirectUpgrade(globalType);
			Device.Player.homeBaseManager.ProcessAndSave();
			return;
		}

		int currentLevel = 0;
		int[] xpGain = null;
		int upgradeSeconds = 0;

		switch (globalType)
		{
		case 4:
		case 3:
		{
			var charData = (Characters)CSVManager.Tables.GetWithGlobalID(UpgradeGlobalID);
			currentLevel = Device.Player.Avatar.CharacterLevel.GetValueByGlobalID(UpgradeGlobalID);
			xpGain = charData.XpGain;
			if (charData.UpgradeTimeH != null && currentLevel >= 0 && currentLevel < charData.UpgradeTimeH.Length)
				upgradeSeconds = charData.UpgradeTimeH[currentLevel] * 3600;
			break;
		}
		case 26:
		case 25:
		{
			var spellData = (Spells)CSVManager.Tables.GetWithGlobalID(UpgradeGlobalID);
			currentLevel = Device.Player.Avatar.SpellLevel.GetValueByGlobalID(UpgradeGlobalID);
			xpGain = spellData.XpGain;
			if (spellData.UpgradeTimeH != null && currentLevel >= 0 && currentLevel < spellData.UpgradeTimeH.Length)
				upgradeSeconds = spellData.UpgradeTimeH[currentLevel] * 3600;
			break;
		}
		case 12:
		case 11:
		{
			var trapData = (Traps)CSVManager.Tables.GetWithGlobalID(UpgradeGlobalID);
			currentLevel = Device.Player.Avatar.TrapLevel.GetValueByGlobalID(UpgradeGlobalID);
			xpGain = trapData.XpGain;
			if (trapData.UpgradeTimeH != null && currentLevel >= 0 && currentLevel < trapData.UpgradeTimeH.Length)
				upgradeSeconds = trapData.UpgradeTimeH[currentLevel] * 3600;
			break;
		}
		default:
			Logger.WriteWarning($"Unsupported upgrade GlobalTableID={GlobalTableID}, UpgradeGlobalID={UpgradeGlobalID}, GlobalType={globalType}");
			Device.Player.homeBaseManager.ProcessAndSave();
			return;
		}

		if (upgradeSeconds <= 0)
		{
			ApplyDirectUpgrade(globalType);
			Device.Player.homeBaseManager.ProcessAndSave();
			return;
		}

		int unitType = globalType - 1;
		JObject unitUpg = new JObject
		{
			{ "unit_type", unitType },
			{ "t", upgradeSeconds },
			{ "id", UpgradeGlobalID }
		};
		buildings[BuildingIndex]["unit_upg"] = unitUpg;

		Logger.WriteDebug($"Armory upgrade started: unit_type={unitType}, t={upgradeSeconds}, id={UpgradeGlobalID}, buildingIdx={BuildingIndex}");
		Logger.WriteDebug($"GlobalTableID -> {GlobalTableID}");
		Logger.WriteDebug($"IsInstant -> {IsInstant}");
		Logger.WriteDebug($"CommandEndValue -> {CommandEndValue}");

		// armourer ("Do <n> armory upgrades"): the client tracks it as an avatar
		// stat (refreshStatus @0x2a3a38 reads vtable+0xdc) — count every upgrade
		// the armory starts (timed or instant) server-side.
		Achievements.Bump(Device.Player.Avatar, "armourer", null, 1, "armory upgrade started");
		VictoryPointManager.PersistAvatar(Device.Player.Avatar);

		Device.Player.homeBaseManager.ProcessAndSave();
	}

	private void ApplyDirectUpgrade(int globalType)
	{
		switch (globalType)
		{
		case 4:
		case 3:
		{
			int valueByGlobalID3 = Device.Player.Avatar.CharacterLevel.GetValueByGlobalID(UpgradeGlobalID);
			Device.Player.Avatar.CharacterLevel.SetValueByGlobalID(UpgradeGlobalID, valueByGlobalID3 + 1);
			int num3 = GetXpGain(((Characters)CSVManager.Tables.GetWithGlobalID(UpgradeGlobalID)).XpGain, valueByGlobalID3);
			Device.Player.Avatar.AvatarExp += num3;
			break;
		}
		case 26:
		case 25:
		{
			int valueByGlobalID2 = Device.Player.Avatar.SpellLevel.GetValueByGlobalID(UpgradeGlobalID);
			Device.Player.Avatar.SpellLevel.SetValueByGlobalID(UpgradeGlobalID, valueByGlobalID2 + 1);
			int num2 = GetXpGain(((Spells)CSVManager.Tables.GetWithGlobalID(UpgradeGlobalID)).XpGain, valueByGlobalID2);
			Device.Player.Avatar.AvatarExp += num2;
			break;
		}
		case 12:
		case 11:
		{
			int valueByGlobalID = Device.Player.Avatar.TrapLevel.GetValueByGlobalID(UpgradeGlobalID);
			Device.Player.Avatar.TrapLevel.SetValueByGlobalID(UpgradeGlobalID, valueByGlobalID + 1);
			int num = GetXpGain(((Traps)CSVManager.Tables.GetWithGlobalID(UpgradeGlobalID)).XpGain, valueByGlobalID);
			Device.Player.Avatar.AvatarExp += num;
			break;
		}
		}
		Logger.WriteDebug($"Direct upgrade applied: UpgradeGlobalID={UpgradeGlobalID}");
		// armourer — the instant/fallback armory path is one upgrade too.
		Achievements.Bump(Device.Player.Avatar, "armourer", null, 1, "armory upgrade (direct)");
		VictoryPointManager.PersistAvatar(Device.Player.Avatar);
	}

	private static int GetXpGain(int[] xpGain, int currentLevel)
	{
		if (xpGain == null || xpGain.Length == 0 || currentLevel < 0)
		{
			return 0;
		}
		if (currentLevel >= xpGain.Length)
		{
			return xpGain[xpGain.Length - 1];
		}
		return xpGain[currentLevel];
	}
}
