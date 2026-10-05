using UCS.Core;
using UCS.Helpers.Binary;

namespace UCS.Packets.Commands.Client;

// Client wire (libg LogicCoopMissionCompletedCommand @0x2ff814, type 12 = 0xC):
// decode reads one int -> +0xc (the mission's force points), then the base
// subtick. execute (@0x2ff848) hands exactly that int to
// LogicAchievementManager::coopMissionCompleted (@0x2a3f40) — action 11
// ("Gain <number> task force points from a single operation" = Co-operator),
// which ADDS the value per completed operation (increseAchievementProgress
// @0x2a3ed4 is a plain cumulative add, not a max).
//
// The server stays authoritative for the bump (Alliance.TryReportCoopMissionSummary
// bumps every member with the same math, so offline members get credit too);
// this decoder exists so command 12 stops falling into ExecuteCommandsMessage's
// unknown-id path, which drops the rest of its 14102 batch.
internal class CoopMissionCompletedCommand : Command
{
	internal int Vps;

	public CoopMissionCompletedCommand(Reader Reader, Device Device, int ID)
		: base(Reader, Device, ID)
	{
	}

	internal override void Decode()
	{
		Vps = Reader.ReadInt32();
		ExecuteSubTick = Reader.ReadInt32();
	}

	internal override void Process()
	{
		Logger.Write($"[Coop] mission-completed echo from player {Device.Player.Avatar.UserID}: vps={Vps} (server summary owns the Co-operator bump)");
	}
}
