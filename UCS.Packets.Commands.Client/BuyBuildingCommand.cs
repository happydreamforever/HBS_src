using System;
using Newtonsoft.Json.Linq;
using UCS.Core;
using UCS.Core.Network;
using UCS.Files.CSV_Logic;
using UCS.Helpers.Binary;
using UCS.Logic;
using UCS.Packets.Messages.Server;
using UCS.Logic.Manager;

namespace UCS.Packets.Commands.Client;

internal class BuyBuildingCommand : Command
{
	internal int BuildingID;

	internal int X;

	internal int Y;

	internal byte UnknownByte;

	internal int StorageIndex;

	internal int CommandEndValue;

	internal bool BuyMissingResources;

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
		ExecuteSubTick = CommandEndValue = Reader.ReadInt32();
	}

	internal override void Process()
	{
		Buildings definition = BuildingConstruction.Definition(BuildingID);
		if (definition == null || UnknownByte > 1) return;
		is_statue = definition.BuildingClass == "Artifact";
		is_prototype = definition.BuildingClass == "Prototype";
		bool instant = UnknownByte != 0;
		// Produced statues and prototypes were paid for by their own commands.
		if (!is_statue && !is_prototype &&
			!BuildingConstruction.Purchase(Device, definition, X, Y, instant, BuyMissingResources, CommandEndValue)) return;
		JObject jsonObject = Device.Player.homeBaseManager.jsonObject;
		JObject jObject = new JObject
		{
			{ "data", BuildingID },
			{ "lvl", 0 },
			{ "x", X },
			{ "y", Y }
		};

		// JSON keeps the target level; the live clock is pinned to the actual
		// command subtick. A zero-time building completes without a fake timer.
		int buildTime = is_statue || is_prototype ? 0 : GamePlayUtil.BuildTimeToSeconds(BuildingID, 0);
		if (!instant && buildTime > 0) jObject["const_t"] = buildTime;
		Logger.Write($"BuyBuildingCommand: placed building id={BuildingID} at ({X},{Y}) buildTime={buildTime}s");
		int[] array = new int[4] { 1000001, 1000002, 1000003, 1000004 };
		if (BuildingID == 1000011)
		{
			// Empty on purpose: the client's fresh component has no seeds and
			// appends them at its first 522 (initializeRandomIfNeeded), which
			// CreateArtifactCommand mirrors with the same clock.
			jObject.Add("artifact_prod", new JObject());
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
					// executeBuild (@0x2ac4d2) -> artifactPlaced -> artifactRemoved(true)
					// -> iterateRandoms: placing the statue steps its type's seed and
					// bumps its anti-duplicate counter on the device.
					string stepped = SculptorRandom.IterateOnRemoval(jArray2[j]["artifact_prod"] as JObject);
					if (stepped != null)
					{
						Logger.Write($"[Sculptor] statue placed: {stepped}");
					}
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
					Device.SculptorTimerEndSubtick = -1;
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
		if (jObject["const_t"] != null)
			BuildingConstruction.Track(Device, 500000000 + jArray2.Count - 1, jObject, buildTime, CommandEndValue, definition);
		else if (definition.XpGain?.Length > 0)
			Device.Player.Avatar.AvatarExp += definition.XpGain[0];
		Console.WriteLine($"X  -> {X}");
		Console.WriteLine($"Y  -> {Y}");
		Console.WriteLine($"ID -> {BuildingID}");

		BuildingConstruction.Save(Device, CommandEndValue);

		// Live effect log — statue placements (from the sculptor: StorageIndex -1,
		// from the storage shelf: StorageIndex >= 0) change the applied boosts.
		if (is_statue)
		{
			ArtifactEffectLog.Log(Device.Player.homeBaseManager, Device.Player.Avatar,
				"after BuyBuildingCommand (500) StorageIndex=" + StorageIndex);
		}
	}
}
