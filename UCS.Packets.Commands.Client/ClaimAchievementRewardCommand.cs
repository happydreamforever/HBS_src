using System.IO;
using UCS.Core;
using UCS.Helpers.Binary;
using UCS.Logic;
using UCS.Logic.DataSlots;

namespace UCS.Packets.Commands.Client;

// Client wire (libg LogicClaimAchievementRewardCommand @0x2aea70, type 521):
// encode() writes ONE DataReference — the achievement's global id — then the
// shared command epilogue, the exact shape of MissionProgressCommand (595).
// The reward is diamonds (achievements.csv DiamondReward): the client grants
// them locally (execute: setDiamonds + setFreeDiamonds) and marks the
// achievement claimed, but reports NEITHER. Every 24101 carries Avatar.Encode
// with AchievementClaimed as a key-only DataSlot list, so an unmirrored claim
// is reverted (button back, diamonds gone) on the next battle return/login.
// This handler mirrors both and persists them to Saves/pp.
internal class ClaimAchievementRewardCommand : Command
{
	internal int AchievementID;

	internal int CommandEndValue;

	public ClaimAchievementRewardCommand(Reader Reader, Device Device, int ID)
		: base(Reader, Device, ID)
	{
	}

	internal override void Decode()
	{
		AchievementID = Reader.ReadInt32();
		CommandEndValue = Reader.ReadInt32();
	}

	internal override void Process()
	{
		if (AchievementID <= 0)
		{
			Logger.Write($"[Achievement] Player {Device.Player.Avatar.UserID} sent bad achievement id {AchievementID}");
			return;
		}

		ClientAvatar avatar = Device.Player.Avatar;
		if (avatar.AchievementClaimed.GetValueByGlobalID(AchievementID) != 0)
		{
			Logger.Write($"[Achievement] Player {avatar.UserID} re-claimed achievement {AchievementID} — already claimed, ignored");
			return;
		}

		// Gid rule (verified: characters 4000000+ ParserThread.cs:339, npc
		// tutorial rows 17000000+ NpcDataMessage): gid = classID*1000000 +
		// 0-BASED index of the name-group; achievements are classID 23 (see
		// Achievements.cs — readDataReference(0x16) requires classID 0x16+1).
		// gid % 1000000 IS the 0-based csv row.
		int row = AchievementID % 1000000;
		Achievements.Row data = Achievements.RowAt(row);
		string name = data?.Title ?? ("gid " + AchievementID);
		int reward = data?.Diamonds ?? 0;

		avatar.AchievementClaimed.Add(new DataSlot(AchievementID, 1));
		if (reward > 0)
		{
			avatar.Resource_Diamonds += reward;
		}
		File.WriteAllText(avatar.PPFilePath, avatar.SaveTOJSONHBVer);
		Logger.Write($"[Achievement] Player {avatar.UserID} claimed {name} (gid {AchievementID}, base {AchievementID / 1000000}, row {row} 0-based) +{reward} diamonds -> {avatar.Resource_Diamonds}, claimed total {avatar.AchievementClaimed.Count}");
	}
}
