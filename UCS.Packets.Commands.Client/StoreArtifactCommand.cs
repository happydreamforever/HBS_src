using Newtonsoft.Json.Linq;
using UCS.Core;
using UCS.Helpers.Binary;
using UCS.Logic;

namespace UCS.Packets.Commands.Client;

internal class StoreArtifactCommand : Command
{
	internal int CommandEndValue;

	public StoreArtifactCommand(Reader Reader, Device Device, int ID)
		: base(Reader, Device, ID)
	{
	}

	internal override void Decode()
	{
		CommandEndValue = Reader.ReadInt32();
	}

	internal override void Process()
	{
		JObject jsonObject = Device.Player.homeBaseManager.jsonObject;
		JArray jArray = (JArray)jsonObject["buildings"];
		int num = 0;
		int num2 = 0;
		int num3 = 0;
		int num4 = 0;
		int index = 0;
		for (int i = 0; i < jArray.Count; i++)
		{
			if (jArray[i].Value<int>("data") == 1000011)
			{
				num = ((JObject)jArray[i]["artifact_prod"]).Value<int>("a");
				num2 = ((JObject)jArray[i]["artifact_prod"]).Value<int>("b");
				num3 = ((JObject)jArray[i]["artifact_prod"]).Value<int>("t");
				num4 = ((JObject)jArray[i]["artifact_prod"]).Value<int>("id");
				index = i;
				break;
			}
		}
		for (int j = 0; j < jArray.Count; j++)
		{
			if (jArray[j].Value<int>("data") == 1000075)
			{
				int num5 = ((JObject)jArray[j]["artifact_storage"]).Count / 3;
				jArray[j]["artifact_storage"][$"a{num5}"] = num;
				jArray[j]["artifact_storage"][$"b{num5}"] = num2;
				jArray[j]["artifact_storage"][$"id{num5}"] = num4;
			}
		}
		// LogicStoreArtifactCommand::execute (@0x2b5fce) -> artifactRemoved(true)
		// -> iterateRandoms: storing the statue steps its type's seed too.
		string stepped = SculptorRandom.IterateOnRemoval(jArray[index]["artifact_prod"] as JObject);
		if (stepped != null)
		{
			Logger.Write($"[Sculptor] statue stored: {stepped}");
		}
		((JObject)jArray[index]["artifact_prod"]).Remove("a");
		((JObject)jArray[index]["artifact_prod"]).Remove("b");
		((JObject)jArray[index]["artifact_prod"]).Remove("t");
		((JObject)jArray[index]["artifact_prod"]).Remove("id");
		Device.SculptorTimerEndSubtick = -1;
		Device.Player.homeBaseManager.SaveHomeBase();
		Logger.WriteDebug($"CommandEndValue -> {CommandEndValue}");
	}
}
