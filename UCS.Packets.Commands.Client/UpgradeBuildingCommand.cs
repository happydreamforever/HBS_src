using UCS.Logic.Manager;
using UCS.Helpers.Binary;

namespace UCS.Packets.Commands.Client;

internal class UpgradeBuildingCommand : Command
{
	internal int ObjectIndex;

	internal bool IsInstant;
	internal bool BuyMissingResources;

	internal int CommandEndValue;

	public UpgradeBuildingCommand(Reader Reader, Device Device, int ID)
		: base(Reader, Device, ID)
	{
	}

	internal override void Decode()
	{
		ObjectIndex = Reader.ReadInt32();
		IsInstant = Reader.ReadBoolean();
		ExecuteSubTick = CommandEndValue = Reader.ReadInt32();
	}

	internal override void Process()
	{
		BuildingConstruction.Upgrade(Device, ObjectIndex, IsInstant, BuyMissingResources, CommandEndValue);
	}
}
