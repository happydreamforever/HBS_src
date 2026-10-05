using UCS.Core;
using UCS.Helpers.Binary;
using UCS.Logic;
using UCS.Logic.Manager;

namespace UCS.Packets.Commands.Client;

// Client wire (libg LogicClaimDeepseaCommand @0x2aecd0, type 582 = 0x246):
// the decode chain is ONLY the LogicCommand base subtick — the command carries
// no payload (execute @0x2aecfc reads the dive from the player map via
// getDeepseaMissionInProgressTileIndex). This is the "collect dive reward"
// press: LogicClaimDeepseaCommand::execute is what calls
// LogicAchievementManager::deepseaDone (@0x2a3ecc, +1 for action 10 =
// "Dive for treasure <number> times" = Submariner).
internal class ClaimDeepseaCommand : Command
{
	public ClaimDeepseaCommand(Reader Reader, Device Device, int ID)
		: base(Reader, Device, ID)
	{
	}

	internal override void Decode()
	{
		ExecuteSubTick = Reader.ReadInt32();
	}

	internal override void Process()
	{
		Logger.Write($"[Deepsea] player {Device.Player.Avatar.UserID} claimed a dive (subtick {ExecuteSubTick})");
		// Mirror the client's deepseaDone +1. Persisted the same way every
		// other pp-touching command persists (BumpOffline's pattern).
		Achievements.Bump(Device.Player.Avatar, "deepsea", null, 1, "dive claimed");
		VictoryPointManager.PersistAvatar(Device.Player.Avatar);
	}
}
