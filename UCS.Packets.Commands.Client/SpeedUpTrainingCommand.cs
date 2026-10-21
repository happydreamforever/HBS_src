using System;
using UCS.Helpers.Binary;
using UCS.Logic;

namespace UCS.Packets.Commands.Client;

internal class SpeedUpTrainingCommand : Command
{
	internal int BuildingIndex;

	internal int CommandEndValue;

	public SpeedUpTrainingCommand(Reader Reader, Device Device, int ID)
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
		Console.WriteLine($"ID -> {BuildingIndex}");
		Console.WriteLine($"CommandEndValue -> {CommandEndValue}");
		// CommandEndValue = the remaining training seconds the client finished
		// away — mirror the diamonds its popover priced.
		CostLog.InstantFinish($"SpeedUpTraining player {Device.Player.Avatar.UserID} building {BuildingIndex}",
			CommandEndValue);
	}
}
