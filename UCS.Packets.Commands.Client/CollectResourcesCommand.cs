using UCS.Core;
using UCS.Logic;
using UCS.Helpers.Binary;

namespace UCS.Packets.Commands.Client;

internal class CollectResourcesCommand : Command
{
	internal int BuildingIndex;

	internal int CommandEndValue;

	public CollectResourcesCommand(Reader Reader, Device Device, int ID)
		: base(Reader, Device, ID)
	{
	}

	internal override void Decode()
	{
		BuildingIndex = Reader.ReadInt32();
		CommandEndValue = Reader.ReadInt32();
	}

	internal override void Process()
	{
		int collected = PvpTileLoot.Collect(Device, BuildingIndex);
		Logger.WriteDebug($"BuildingIndex -> {BuildingIndex}, collected -> {collected}");
		Logger.WriteDebug($"CommandEndValue -> {CommandEndValue}");
	}
}
