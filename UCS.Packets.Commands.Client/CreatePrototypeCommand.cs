using UCS.Core;
using UCS.Files.CSV_Logic;
using UCS.Helpers.Binary;
using UCS.Logic;
using UCS.Logic.Manager;

namespace UCS.Packets.Commands.Client;

// Client wire (libg LogicCreatePrototypeCommand @0x2b1048, type 543 = 0x21F):
// decode @0x2b11cc reads int (weapon-lab object id) -> +0x8,
// ByteStreamHelper::readDataReference -> +0xc (the prototype building data,
// e.g. ShockTurret1 / Laser1 named-row gid), then the base subtick.
//
// Achievement link: the client's usedProtoparts(int) (@0x2a4008, action 17 =
// "Use <number> parts in the Weapon Lab") is DEAD in 30.125 — its only would-be
// caller is the stubbed LogicAvatarChangeListener::createPrototypeStarted, so
// the parts count only ever existed in the resource bundle the listener
// receives (execute @0x2b1084 tail). The parts total is exactly
// buildings.csv's PrototypeCost column summed ("3,3,0,0" = 4 module types),
// which is what this hook counts.
//
// The factory previously mapped 543 to DebugCommand, which decodes NOTHING —
// every command after a prototype press in the same 14102 batch was parsed
// from mid-command garbage.
internal class CreatePrototypeCommand : Command
{
	internal int BuildingObjectID;

	internal int PrototypeGlobalID;

	public CreatePrototypeCommand(Reader Reader, Device Device, int ID)
		: base(Reader, Device, ID)
	{
	}

	internal override void Decode()
	{
		BuildingObjectID = Reader.ReadInt32();
		PrototypeGlobalID = Reader.ReadInt32();
		ExecuteSubTick = Reader.ReadInt32();
	}

	internal override void Process()
	{
		Logger.Write($"[Prototype] player {Device.Player.Avatar.UserID} builds prototype gid {PrototypeGlobalID} in weapon lab {BuildingObjectID}");
		int parts = CountPrototypeParts(PrototypeGlobalID);
		if (parts <= 0)
		{
			Logger.Write($"[Prototype] no PrototypeCost found for gid {PrototypeGlobalID} — counting 1 part");
			parts = 1;
		}
		Achievements.Bump(Device.Player.Avatar, "prototype", null, parts, "weapon lab build");
		VictoryPointManager.PersistAvatar(Device.Player.Avatar);
	}

	private static int CountPrototypeParts(int prototypeGlobalID)
	{
		try
		{
			Buildings row = CSVManager.Tables.GetWithGlobalID(prototypeGlobalID) as Buildings;
			if (row == null || string.IsNullOrEmpty(row.PrototypeCost))
			{
				return 0;
			}
			string[] cells = row.PrototypeCost.Split(',');
			int total = 0;
			for (int i = 0; i < cells.Length; i++)
			{
				int value;
				if (int.TryParse(cells[i].Trim(), out value))
				{
					total += value;
				}
			}
			return total;
		}
		catch (System.Exception ex)
		{
			Logger.Write($"[Prototype] PrototypeCost parse failed for gid {prototypeGlobalID}: {ex.Message}");
			return 0;
		}
	}
}
