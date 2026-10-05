using Newtonsoft.Json.Linq;
using UCS.Core;
using UCS.Helpers.Binary;
using UCS.Logic;
using UCS.Logic.Manager;

namespace UCS.Packets.Commands.Client;

// 524 LogicScrapArtifactCommand (@0x2b49e0). StorageIndex -1 scraps the
// finished statue waiting in the Sculptor: artifactRemoved(true) steps the
// sculptor RNG (SculptorRandom.IterateOnRemoval). StorageIndex >= 0 scraps a
// stored statue and leaves the RNG alone. Both credit the artifacts.csv
// SellResource x SellResourceAmount (Common -> 1 rare piece, Rare -> 1 epic
// piece, Epic -> 7 Power Stones) and bump scrappedArtifact.
internal class ScrapArtifactCommand : Command
{
	internal int StorageIndex;

	internal int CommandEndValue;

	public ScrapArtifactCommand(Reader Reader, Device Device, int ID)
		: base(Reader, Device, ID)
	{
	}

	internal override void Decode()
	{
		StorageIndex = Reader.ReadInt32();
		CommandEndValue = Reader.ReadInt32();
	}

	internal override void Process()
	{
		Logger.WriteDebug($"StorageIndex -> {StorageIndex}");
		Logger.WriteDebug($"CommandEndValue -> {CommandEndValue}");
		JObject jsonObject = Device.Player.homeBaseManager.jsonObject;
		JArray jArray = (JArray)jsonObject["buildings"];
		int scrappedBuildingId = 0;
		if (StorageIndex == -1)
		{
			JObject prod = SculptorRandom.FindProduction(jsonObject);
			if (prod?["id"] == null)
			{
				Logger.Write("[Sculptor] 524: no statue waiting in the sculptor — refused like the client");
				return;
			}
			scrappedBuildingId = prod.Value<int>("id");
			string stepped = SculptorRandom.IterateOnRemoval(prod);
			if (stepped != null)
			{
				Logger.Write($"[Sculptor] statue scrapped from sculptor: {stepped}");
			}
			prod.Remove("a");
			prod.Remove("b");
			prod.Remove("t");
			prod.Remove("id");
			Device.SculptorTimerEndSubtick = -1;
		}
		if (StorageIndex >= 0)
		{
			for (int j = 0; j < jArray.Count; j++)
			{
				if (jArray[j].Value<int>("data") == 1000075)
				{
					JObject storage = (JObject)jArray[j]["artifact_storage"];
					if (storage.Property($"id{StorageIndex}") == null)
					{
						continue;
					}
					scrappedBuildingId = storage.Value<int>($"id{StorageIndex}");
					int k;
					for (k = StorageIndex; storage.Property($"id{k + 1}") != null; k++)
					{
						storage[$"a{k}"] = storage.Value<int>($"a{k + 1}");
						storage[$"b{k}"] = storage.Value<int>($"b{k + 1}");
						storage[$"id{k}"] = storage.Value<int>($"id{k + 1}");
					}
					storage.Remove($"a{k}");
					storage.Remove($"b{k}");
					storage.Remove($"id{k}");
				}
			}
			if (scrappedBuildingId == 0)
			{
				Logger.Write($"[Sculptor] 524: storage slot {StorageIndex} is empty — refused like the client");
				return;
			}
		}
		if (scrappedBuildingId == 0)
		{
			return;
		}

		var avatar = Device.Player.Avatar;
		SculptorRandom.ArtifactRow art = SculptorRandom.FindByBuilding(scrappedBuildingId);
		if (art != null)
		{
			SculptorRandom.AddResource(avatar, art.SellResource, art.SellResourceAmount);
			Logger.Write($"[Sculptor] player {avatar.UserID} scrapped {art.Name}: +{art.SellResourceAmount} {art.SellResource}");
		}
		Device.Player.homeBaseManager.SaveHomeBase();

		// artisan ("Salvage <n> statues"): both scrap paths (the sculptor's
		// fresh output, StorageIndex -1, and a statue from storage) are one
		// salvage each. The client bumps scrappedArtifact (@0x2a4010, +1) from
		// exactly this command's execute (@0x2b49e0).
		Achievements.Bump(avatar, "artisan", null, 1, "statue salvaged");
		VictoryPointManager.PersistAvatar(avatar);
	}
}
