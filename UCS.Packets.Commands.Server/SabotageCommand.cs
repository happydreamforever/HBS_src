using UCS.Helpers.Binary;
using UCS.Helpers.List;

namespace UCS.Packets.Commands.Server;

// Command id 9 (LogicCommandManager::createCommand @0x2b0a18 builds a 0x14-byte
// LogicSabotageCommand). Wire = [int baseIndex][int seed][int executeSubTick]
// (LogicSabotageCommand::decode @0x30035f reads the two ints, the LogicCommand
// base appends the tick). On execute (@0x3001bd) makeSabotage (@0x3001d1)
// requires level state 4 (scout) AND baseIndex == the coop base tile index at
// LogicLevel+0xd0, then picks
// candidates[abs(xorshift32(seed)) % count] among the level's isSabotageable
// buildings and arms the 30-tick destroy timer — so baseIndex MUST be the SAME
// raw tile index the 24133 scout carried (TileIndex), and seed MUST be the seed
// the server used for its own mirrored pick.
internal class SabotageCommand : Command
{
	internal int BaseIndex;

	internal int Seed;

	public SabotageCommand(Device Device)
		: base(Device)
	{
		Identifier = 9;
	}

	public SabotageCommand(Reader Reader, Device Device, int Identifier)
		: base(Reader, Device, Identifier)
	{
		base.Identifier = 9;
	}

	internal override void Decode()
	{
		BaseIndex = Reader.ReadInt32();
		Seed = Reader.ReadInt32();
		base.Decode();
	}

	internal override void Encode()
	{
		Data.AddInt(BaseIndex);
		Data.AddInt(Seed);
		base.Encode();
	}

	internal override void Process()
	{
		Console.WriteLine($"BaseIndex        -> {BaseIndex}");
		Console.WriteLine($"Seed             -> {Seed}");
	}
}
