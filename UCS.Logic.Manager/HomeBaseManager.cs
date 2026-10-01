using System;
using System.IO;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using UCS.Core;
using UCS.Files.CSV_Logic;
using UCS.Logic.DataSlots;

namespace UCS.Logic.Manager;

public class HomeBaseManager
{
	internal JObject jsonObject;

	internal string HomeBaseFilePath;

	internal long UserID;

	internal ClientAvatar Avatar;

	public HomeBaseManager(long id, string token)
	{
		UserID = id;
		HomeBaseFilePath = $"Saves/level/{id}.json";
		// Auto-create the saves directory on first run so File.Copy below
		// doesn't throw DirectoryNotFoundException on a fresh checkout.
		Directory.CreateDirectory("Saves/level");
		try
		{
			string json = File.ReadAllText(HomeBaseFilePath);
			jsonObject = JObject.Parse(json);
		}
		catch (JsonReaderException)
		{
			File.Delete(HomeBaseFilePath);
			File.Copy("Gamefiles/level/starting_home.json", HomeBaseFilePath);
		}
		catch (FileNotFoundException)
		{
			File.Copy("Gamefiles/level/starting_home.json", HomeBaseFilePath);
		}
			catch (DirectoryNotFoundException)
			{
				File.Copy("Gamefiles/level/starting_home.json", HomeBaseFilePath);
			}
			finally
			{
				string json = File.ReadAllText(HomeBaseFilePath);
				jsonObject = JObject.Parse(json);
				PlayerSaveMysqlMirror.SaveJsonFile(HomeBaseFilePath, json);
				PlayerSaveMysqlMirror.SaveHome(UserID, json);
			}
		}

	[Obsolete("请直接修改jsonObject对象。")]
	public JObject GetJsonObject()
	{
		return jsonObject.DeepClone() as JObject;
	}

	[Obsolete("请直接修改jsonObject对象。")]
	public void UpdateJsonObject(JObject updatedObject)
	{
		jsonObject = updatedObject;
	}

	public void ProcessAndSave()
	{
		SaveHomeBase();
		ProcessHomeBase();
	}

	public void SaveHomeBase()
	{
		string contents = jsonObject.ToString();
		File.WriteAllText(HomeBaseFilePath, contents);
		PlayerSaveMysqlMirror.SaveJsonFile(HomeBaseFilePath, contents);
		PlayerSaveMysqlMirror.SaveHome(UserID, contents);
	}

	public void ProcessHomeBase()
	{
		JArray jArray = (JArray)jsonObject["buildings"];
		JArray jArray2 = (JArray)jsonObject["obstacles"];
		JArray jArray3 = new JArray();
		JArray jArray4 = new JArray();
		for (int i = 0; i < jArray2.Count; i++)
		{
			if (!jArray2[i].Value<bool>("hb_del"))
			{
				jArray4.Add(jArray2[i]);
			}
		}
		for (int j = 0; j < jArray.Count; j++)
		{
			int num = jArray[j].Value<int>("data");
			if (num > 1000220 && num < 1000230)
			{
				int num2 = num - 1000221 + 8000000;
				jArray4.Add(new JObject
				{
					{ "data", num2 },
					{
						"x",
						jArray[j].Value<int>("x")
					},
					{
						"y",
						jArray[j].Value<int>("y")
					}
				});
			}
			if (num != 1000150 && !jArray[j].Value<bool>("hb_del") && (num <= 1000170 || num >= 1000180))
			{
				jArray3.Add(jArray[j]);
			}
		}
		jsonObject["buildings"] = jArray3;
		jsonObject["obstacles"] = jArray4;

		// Tick all countdown timers by wall-clock time elapsed since the last save.
		// All timer fields are stored as seconds remaining (countdown). Without this,
		// a player who logs off mid-production and reconnects hours later would still
		// see the original remaining time instead of the decremented value.
		long nowTs = TimeManager.getLocalTimeStamp();
		long prevSave = jsonObject.Value<long>("hbLastSave");
		if (prevSave > 0 && nowTs > prevSave)
			TickTimers((int)Math.Min(nowTs - prevSave, int.MaxValue));

		jsonObject["hbLastSave"] = nowTs;
	}

	// Decrement all production/construction countdown timer fields in jsonObject["buildings"]
	// by elapsedSeconds. Timer values are seconds-remaining (never negative).
	// Fields ticked: const_t, res_time, prot_t, artifact_prod.t, proto_prod.t, artifact.s,
	// unit_prod[].t, unit_upg.t
	private void TickTimers(int elapsedSeconds)
	{
		if (elapsedSeconds <= 0) return;
		JArray buildings = (JArray)jsonObject["buildings"];
		for (int i = 0; i < buildings.Count; i++)
		{
			JObject b = (JObject)buildings[i];

			// Construction timer (building upgrade in progress).
			// When the countdown reaches 0, simply drop the field. The level is
			// already at the target value (BuyBuildingCommand for fresh
			// placement stores lvl=0=Level 1, UpgradeBuildingCommand stores
			// lvl=currentLevel+1). libg's LogicBuilding::tick() does the same:
			// calls finishConstruction() without changing the level.
			if (b["const_t"] != null)
			{
				int v = b.Value<int>("const_t");
				if (v > 0) v = Math.Max(0, v - elapsedSeconds);
				if (v == 0)
				{
					int dataId = b.Value<int>("data");
					int finalLvl = b.Value<int>("lvl");
					b.Remove("const_t");
					if (Avatar != null)
					{
						var bd = CSVManager.Tables.GetWithGlobalID(dataId) as Buildings;
						if (bd?.XpGain != null && finalLvl >= 0 && finalLvl < bd.XpGain.Length)
						{
							Avatar.AvatarExp += bd.XpGain[finalLvl];
						}
					}
					Logger.WriteDebug($"TickTimers: Completed construction id={dataId}, level={finalLvl}");
				}
				else
				{
					b["const_t"] = v;
				}
			}

			// Resource production countdown (mines/quarries/residences).
			// res_time is seconds REMAINING until the building's storage is FULL
			// (0 = full). The client seeds its production timer from this field on
			// every home load (libg LogicResourceProductionComponent::load:
			// remaining = min(res_time, maxTime)) and every battle return rebuilds
			// the home level from a fresh 24101 — so a frozen res_time made the
			// displayed amount/time snap back to the snapshot on every battle.
			// Ticking it here keeps the JSON current, matching the other fields.
			if (b["res_time"] != null)
			{
				int v = b.Value<int>("res_time");
				if (v > 0)
				{
					int decremented = Math.Max(0, v - elapsedSeconds);
					b["res_time"] = decremented;
					// res_stamp_ms pins the wall-clock instant res_time was exactly
					// true; the sub-second remainder the integer field cannot store
					// lives in (now - stamp). Advance it by exactly the seconds
					// removed so the pair stays consistent (see try_16).
					long stamp = b.Value<long?>("res_stamp_ms") ?? 0L;
					if (stamp > 0L)
					{
						b["res_stamp_ms"] = stamp + (long)(v - decremented) * 1000L;
					}
					// res_pin/res_pin_sub (the client-subtick mirror, try_17) are
					// deliberately NOT adjusted here: their elapsed term is the
					// client's own ExecuteSubTick, which measures the same real
					// time this tick just applied — adjusting the pin too would
					// double-count. The pair is re-based at every 24101 send and
					// every collect; the cross-check in CollectResourcesCommand
					// tolerates only the small drift between the two clocks.
				}
			}

			// Protection / placed-prototype duration timer
			if (b["prot_t"] != null)
			{
				int v = b.Value<int>("prot_t");
				if (v > 0) b["prot_t"] = Math.Max(0, v - elapsedSeconds);
			}

			// Sculptor: artifact production countdown
			JToken artProd = b["artifact_prod"];
			if (artProd != null && artProd["t"] != null)
			{
				int v = artProd.Value<int>("t");
				if (v > 0) artProd["t"] = Math.Max(0, v - elapsedSeconds);
			}

			// Weapon Lab: prototype production countdown
			JToken protoProd = b["proto_prod"];
			if (protoProd != null && protoProd["t"] != null)
			{
				int v = protoProd.Value<int>("t");
				if (v > 0) protoProd["t"] = Math.Max(0, v - elapsedSeconds);
			}

			// Placed statue: power-stone boost timer (s > 0 means boost active)
			JToken art = b["artifact"];
			if (art != null && art["s"] != null)
			{
				int v = art.Value<int>("s");
				if (v > 0) art["s"] = Math.Max(0, v - elapsedSeconds);
			}

			// Unit production slots (array of {id, t, ...})
			JToken unitProd = b["unit_prod"];
			if (unitProd is JArray unitSlots)
			{
				foreach (JToken slot in unitSlots)
				{
					if (slot["t"] != null)
					{
						int v = slot.Value<int>("t");
						if (v > 0) slot["t"] = Math.Max(0, v - elapsedSeconds);
					}
				}
			}

			// Armory unit upgrade timer (unit_upg: {unit_type, t, id})
			JToken unitUpg = b["unit_upg"];
			if (unitUpg != null && unitUpg["t"] != null)
			{
				int v = unitUpg.Value<int>("t");
				if (v > 0)
				{
					v = Math.Max(0, v - elapsedSeconds);
					unitUpg["t"] = v;
				}
				if (v == 0 && Avatar != null)
				{
					int upgradeGlobalID = unitUpg.Value<int>("id");
					int globalType = upgradeGlobalID / 1000000;
					b.Remove("unit_upg");
					switch (globalType)
					{
					case 4:
					case 3:
					{
						int currentLevel = Avatar.CharacterLevel.GetValueByGlobalID(upgradeGlobalID);
						Avatar.CharacterLevel.SetValueByGlobalID(upgradeGlobalID, currentLevel + 1);
						int xp = GetXpGain(((Characters)CSVManager.Tables.GetWithGlobalID(upgradeGlobalID)).XpGain, currentLevel);
						Avatar.AvatarExp += xp;
						Logger.WriteDebug($"TickTimers: Completed armory upgrade id={upgradeGlobalID}, new level={currentLevel + 1}");
						break;
					}
					case 26:
					case 25:
					{
						int currentLevel = Avatar.SpellLevel.GetValueByGlobalID(upgradeGlobalID);
						Avatar.SpellLevel.SetValueByGlobalID(upgradeGlobalID, currentLevel + 1);
						int xp = GetXpGain(((Spells)CSVManager.Tables.GetWithGlobalID(upgradeGlobalID)).XpGain, currentLevel);
						Avatar.AvatarExp += xp;
						break;
					}
					case 12:
					case 11:
					{
						int currentLevel = Avatar.TrapLevel.GetValueByGlobalID(upgradeGlobalID);
						Avatar.TrapLevel.SetValueByGlobalID(upgradeGlobalID, currentLevel + 1);
						int xp = GetXpGain(((Traps)CSVManager.Tables.GetWithGlobalID(upgradeGlobalID)).XpGain, currentLevel);
						Avatar.AvatarExp += xp;
						break;
					}
					}
				}
			}
		}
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

	public int[] getResourceCapacity()
	{
		int[] array = new int[5];
		JArray jArray = (JArray)jsonObject["buildings"];
		for (int i = 0; i < jArray.Count; i++)
		{
			int globalID = jArray[i].Value<int>("data");
			int level = jArray[i].Value<int>("lvl");
			int[] array2 = GamePlayUtil.MaxStoredResourceToArray(globalID, level);
			for (int j = 0; j < array.Length; j++)
			{
				array[j] += array2[j];
			}
		}
		return array;
	}

	public void UpgradeToMax()
	{
		JArray jArray = (JArray)jsonObject["buildings"];
		for (int i = 0; i < jArray.Count; i++)
		{
			try
			{
				int globalID = jArray[i].Value<int>("data");
				int levelCount = CSVManager.Tables.GetWithGlobalID(globalID).LevelCount;
				jArray[i]["lvl"] = levelCount - 1;
			}
			catch (Exception)
			{
			}
		}
	}
}
