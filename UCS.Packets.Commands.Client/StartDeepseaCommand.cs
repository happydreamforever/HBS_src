using UCS.Core;
using UCS.Helpers.Binary;

namespace UCS.Packets.Commands.Client;

// Client wire (libg LogicStartDeepseaCommand @0x2b5a84, type 581 = 0x245):
// decode @0x2b5d06 reads int -> +0x8, int -> +0xc, then the base subtick.
// This is the "start dive" press — NOT an achievement trigger (the client
// bumps deepseaDone only when the dive is claimed, see ClaimDeepseaCommand);
// the decoder exists so the command stops falling into ExecuteCommandsMessage's
// unknown-id path, which drops the rest of its 14102 batch.
internal class StartDeepseaCommand : Command
{
	internal int MissionIndex;

	internal int TileIndex;

	public StartDeepseaCommand(Reader Reader, Device Device, int ID)
		: base(Reader, Device, ID)
	{
	}

	internal override void Decode()
	{
		MissionIndex = Reader.ReadInt32();
		TileIndex = Reader.ReadInt32();
		ExecuteSubTick = Reader.ReadInt32();
	}

	internal override void Process()
	{
		Logger.Write($"[Deepsea] player {Device.Player.Avatar.UserID} started dive mission {MissionIndex} on tile {TileIndex}");
	}
}
