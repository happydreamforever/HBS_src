using System;
using Newtonsoft.Json.Linq;
using UCS.Core;
using UCS.Core.Network;
using UCS.Files.CSV_Logic;
using UCS.Helpers.Binary;
using UCS.Logic;
using UCS.Packets.Messages.Server;

namespace UCS.Packets.Commands.Client;

internal class BuyBuildingCommand : Command
{
	internal int BuildingID;

	internal int X;

	internal int Y;

	internal byte UnknownByte;

	internal int StorageIndex;

	internal int CommandEndValue;

	internal bool is_statue = false;

	internal bool is_prototype = false;

	public BuyBuildingCommand(Reader Reader, Device Device, int ID)
		: base(Reader, Device, ID)
	{
	}

	internal override void Decode()
	{
		X = Reader.ReadInt32();
		Y = Reader.ReadInt32();
		BuildingID = Reader.ReadInt32();
		UnknownByte = Reader.ReadByte();
		StorageIndex = Reader.ReadInt32();
		CommandEndValue = Reader.ReadInt32();
	}

	internal override void Process()
	{
		is_statue = ((Buildings)CSVManager.Tables.GetWithGlobalID(BuildingID)).BuildingClass.Equals("Artifact");
		is_prototype = ((Buildings)CSVManager.Tables.GetWithGlobalID(BuildingID)).BuildingClass.Equals("Prototype");
		JObject jsonObject = Device.Player.homeBaseManager.jsonObject;
		JObject jObject = new JObject
		{
			{ "data", BuildingID },
			{ "lvl", 0 },
			{ "x", X },
			{ "y", Y }
		};

		// Fresh placement: per libg.so's LogicBuilding::save() / ::load(),
		// the construction marker is "lvl": -1, but the user's APK clamps
		// it back to 0 in load() (clamp(value, 0, maxLevel-1)) before the
		// flag is read, so the building ends up rendered as "currently
		// Level 1 upgrading to Level 2" instead of as a construction site.
		// Without patching the APK we have to use lvl: 0 and accept the
		// visual quirk during construction. TickTimers handles the
		// transition to "built at Level 1" when the const_t timer hits 0.
		int buildTime = GamePlayUtil.BuildTimeToSeconds(BuildingID, 0);
		if (buildTime < 1) buildTime = 1;
		jObject["const_t"] = buildTime;
		Logger.Write($"BuyBuildingCommand: placed building id={BuildingID} at ({X},{Y}) buildTime={buildTime}s");
		int[] array = new int[4] { 1000001, 1000002, 1000003, 1000004 };
		if (BuildingID == 1000011)
		{
			// Pre-seed the LogicRandoms the artifact production component keeps: one per
			// PHYSICAL artifacts.csv row (72 in the stock csv — the client's array spans the
			// whole table; createRandomAttribute indexes randoms[getInstanceID] = the
			// artifact's physical row, e.g. Epic=8, Epic Dark=62). The client's save/load
			// reads r0, r1, ... until the first missing key, so ALL 72 keys must exist or
			// the tail falls back to the client's own clock. Seeds = serverSeconds + 8*i,
			// matching initializeRandomIfNeeded's append law (@0x3016ac).
			long seedTs = UCS.Logic.Manager.TimeManager.getLocalTimeStamp();
			var prodSeed = new JObject();
			for (int seedIdx = 0; seedIdx < 72; seedIdx++) prodSeed[$"r{seedIdx}"] = (int)(seedTs + 8 * seedIdx);
			for (int seedIdx = 0; seedIdx < 36; seedIdx++) prodSeed[$"c{seedIdx}"] = 0;
			jObject.Add("artifact_prod", prodSeed);
		}
		if (BuildingID == 1000066)
		{
			jObject.Add("proto_prod", new JObject());
		}
		if (BuildingID == 1000075)
		{
			jObject.Add("artifact_storage", new JObject());
		}
		if (BuildingID == 1000017)
		{
			JArray jArray = (JArray)jsonObject["buildings"];
			int num = 0;
			foreach (JObject item in jArray)
			{
				if (item.Value<int>("data") == 1000017)
				{
					num++;
				}
			}
			jObject.Add("boat_index", num);
		}
		int[] array2 = array;
		foreach (int num2 in array2)
		{
			if (num2 == BuildingID)
			{
				jObject.Add("res_time", 0);
				break;
			}
		}
		JArray jArray2 = (JArray)jsonObject["buildings"];
		if (is_statue && StorageIndex == -1)
		{
			for (int j = 0; j < jArray2.Count; j++)
			{
				if (jArray2[j].Value<int>("data") == 1000011)
				{
					jObject.Add("artifact", new JObject
					{
						{
							"a",
							jArray2[j]["artifact_prod"].Value<int>("a")
						},
						{
							"b",
							jArray2[j]["artifact_prod"].Value<int>("b")
						},
						{ "s", -1 }
					});
					jArray2[j]["artifact_prod"]["a"] = 0;
					jArray2[j]["artifact_prod"]["b"] = 0;
					((JObject)jArray2[j]["artifact_prod"]).Remove("t");
					((JObject)jArray2[j]["artifact_prod"]).Remove("id");
				}
			}
		}
		else if (is_statue && StorageIndex >= 0)
		{
			for (int k = 0; k < jArray2.Count; k++)
			{
				if (jArray2[k].Value<int>("data") == 1000075)
				{
					jObject.Add("artifact", new JObject
					{
						{
							"a",
							jArray2[k]["artifact_storage"].Value<int>($"a{StorageIndex}")
						},
						{
							"b",
							jArray2[k]["artifact_storage"].Value<int>($"b{StorageIndex}")
						},
						{ "s", -1 }
					});
					((JObject)jArray2[k]["artifact_storage"]).Remove($"a{StorageIndex}");
					((JObject)jArray2[k]["artifact_storage"]).Remove($"b{StorageIndex}");
					((JObject)jArray2[k]["artifact_storage"]).Remove($"id{StorageIndex}");
				}
			}
		}
		jArray2.Add(jObject);
		int num3 = ((Buildings)CSVManager.Tables.GetWithGlobalID(BuildingID)).XpGain[0];
		Device.Player.Avatar.AvatarExp += num3;
		Console.WriteLine($"X  -> {X}");
		Console.WriteLine($"Y  -> {Y}");
		Console.WriteLine($"ID -> {BuildingID}");

		// Persist + tick now so the new building's const_t starts ticking immediately.
		Device.Player.homeBaseManager.ProcessAndSave();
	}
}
