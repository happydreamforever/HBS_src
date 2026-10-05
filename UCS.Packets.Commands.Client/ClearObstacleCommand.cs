using Newtonsoft.Json.Linq;
using UCS.Core;
using UCS.Helpers.Binary;
using UCS.Logic;
using UCS.Logic.Manager;

namespace UCS.Packets.Commands.Client;

internal class ClearObstacleCommand : Command
{
	internal int value1;

	internal int value2;

	internal int ObjectIndex;

	internal byte value3;

	internal int value4;

	public ClearObstacleCommand(Reader Reader, Device Device, int ID)
		: base(Reader, Device, ID)
	{
	}

	internal override void Decode()
	{
		value1 = Reader.ReadInt32();
		value2 = Reader.ReadInt32();
		ObjectIndex = Reader.ReadInt32();
		value3 = Reader.ReadByte();
		value4 = Reader.ReadInt32();
	}

	internal override void Process()
	{
		JObject jsonObject = Device.Player.homeBaseManager.jsonObject;
		JArray jArray = (JArray)jsonObject["obstacles"];
		jArray[ObjectIndex - 503000000]["hb_del"] = true;
		Logger.WriteDebug($"ObjectIndex -> {ObjectIndex}");
		Logger.WriteDebug($"value1 -> {value1}, value2 -> {value2}");
		// clear_obstacles ("Remove <n> trees and rocks"): the client bumps its
		// own counter in obstacleCleared (@0x2a3b9a, +1 per removal on the
		// player's home) — mirror it server-side so the value survives relogin.
		Achievements.Bump(Device.Player.Avatar, "clear_obstacles", null, 1, "obstacle cleared");
		VictoryPointManager.PersistAvatar(Device.Player.Avatar);
	}
}
