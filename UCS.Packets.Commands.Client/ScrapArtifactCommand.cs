using Newtonsoft.Json.Linq;
using UCS.Core;
using UCS.Helpers.Binary;
using UCS.Logic;
using UCS.Logic.Manager;

namespace UCS.Packets.Commands.Client;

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
		JObject jsonObject = Device.Player.homeBaseManager.jsonObject;
		JArray jArray = (JArray)jsonObject["buildings"];
		if (StorageIndex == -1)
		{
			for (int i = 0; i < jArray.Count; i++)
			{
				if (jArray[i].Value<int>("data") == 1000011)
				{
					((JObject)jArray[i]["artifact_prod"]).Remove("a");
					((JObject)jArray[i]["artifact_prod"]).Remove("b");
					((JObject)jArray[i]["artifact_prod"]).Remove("t");
					((JObject)jArray[i]["artifact_prod"]).Remove("id");
				}
			}
		}
		if (StorageIndex >= 0)
		{
			for (int j = 0; j < jArray.Count; j++)
			{
				if (jArray[j].Value<int>("data") == 1000075)
				{
					int k;
					for (k = StorageIndex; ((JObject)jArray[j]["artifact_storage"]).Property($"id{k + 1}") != null; k++)
					{
						jArray[j]["artifact_storage"][$"a{k}"] = ((JObject)jArray[j]["artifact_storage"]).Value<int>($"a{k + 1}");
						jArray[j]["artifact_storage"][$"b{k}"] = ((JObject)jArray[j]["artifact_storage"]).Value<int>($"b{k + 1}");
						jArray[j]["artifact_storage"][$"id{k}"] = ((JObject)jArray[j]["artifact_storage"]).Value<int>($"id{k + 1}");
					}
					((JObject)jArray[j]["artifact_storage"]).Remove($"a{k}");
					((JObject)jArray[j]["artifact_storage"]).Remove($"b{k}");
					((JObject)jArray[j]["artifact_storage"]).Remove($"id{k}");
				}
			}
		}
		Logger.WriteDebug($"StorageIndex -> {StorageIndex}");
		Logger.WriteDebug($"CommandEndValue -> {CommandEndValue}");
		// artisan ("Salvage <n> statues"): both scrap paths (the sculptor's
		// fresh output, StorageIndex -1, and a statue from storage) are one
		// salvage each. The client bumps scrappedArtifact (@0x2a4010, +1) from
		// exactly this command's execute (@0x2b49e0).
		Achievements.Bump(Device.Player.Avatar, "artisan", null, 1, "statue salvaged");
		VictoryPointManager.PersistAvatar(Device.Player.Avatar);
	}
}
