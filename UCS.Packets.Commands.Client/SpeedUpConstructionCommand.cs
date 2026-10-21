using System;
using UCS.Helpers.Binary;
using UCS.Logic;

namespace UCS.Packets.Commands.Client;

internal class SpeedUpConstructionCommand : Command
{
	internal int ObjectIndex;

	internal int CommandEndValue;

	public SpeedUpConstructionCommand(Reader Reader, Device Device, int ID)
		: base(Reader, Device, ID)
	{
	}

	internal override void Decode()
	{
		ObjectIndex = Reader.ReadInt32();
		CommandEndValue = Reader.ReadInt32();
	}

	internal override void Process()
	{
		Console.WriteLine($"ObjectIndex -> {ObjectIndex}");
		Console.WriteLine($"CommandEndValue -> {CommandEndValue}");
		// The client priced and paid this speed-up locally (CommandEndValue =
		// the remaining build seconds it finished away) — mirror the diamonds.
		CostLog.InstantFinish($"SpeedUpConstruction player {Device.Player.Avatar.UserID} building {ObjectIndex}",
			CommandEndValue);
	}
}
