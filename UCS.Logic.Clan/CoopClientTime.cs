using System;

namespace UCS.Logic.Clan;

// CoopState::getSecondsLeft = wire EndTime - client global time (+0x190).
// That global time must match OwnHomeDataMessage (24101); player 100026 uses
// the Hammerman test clock, everyone else uses real UTC.
internal static class CoopClientTime
{
	private const long HammermanTestPlayerId = 100026L;

	// Monday 2026-09-14 12:00:00 UTC — keep in sync with OwnHomeDataMessage.
	private const int HammermanTestUnixTime = 1789387200;

	public static int GetUnixTime(long userId)
	{
		if (userId == HammermanTestPlayerId)
		{
			return HammermanTestUnixTime;
		}
		return checked((int)DateTimeOffset.UtcNow.ToUnixTimeSeconds());
	}

	// Real UTC seconds, the clock every CoopMissionState timestamp lives on.
	private static int RealNow()
	{
		return checked((int)DateTimeOffset.UtcNow.ToUnixTimeSeconds());
	}

	// Remaining seconds of the real operation window, <= 0 once it is over.
	private static int RemainingSeconds(CoopMissionState mission)
	{
		if (mission == null || mission.EndTime <= 0)
		{
			return 0;
		}
		return mission.EndTime - RealNow();
	}

	public static int GetActiveMissionWireEndTime(long userId, CoopMissionState mission)
	{
		if (mission == null || mission.MissionId < 0 || mission.State != 1)
		{
			return 0;
		}
		// EndTime must live on the same epoch as 24101 / globalTime, so map the
		// REAL remaining window onto the recipient's client clock. The old
		// "clientNow + 86400" reset the window to a fresh 24 h on every encode,
		// so getSecondsLeft never reached 0: CoopMapScreen::createMission
		// (@0x23a79a) kept taking the live branch and returned without ever
		// building the operation cards — the START flow could not come back
		// while the client believed an operation was running.
		int remaining = RemainingSeconds(mission);
		if (remaining <= 0)
		{
			return 0;
		}
		return GetUnixTime(userId) + remaining;
	}

	public static int GetActiveMissionWireStartTime(long userId, CoopMissionState mission)
	{
		if (mission == null || mission.MissionId < 0 || mission.State != 1)
		{
			return 0;
		}
		// int2 must be non-zero while an operation is live (CoopMapScreen::update
		// cbz on CoopState+0x04 @0x23be85). Map the real elapsed time onto the
		// 24101 clock so it stays consistent with the end time above.
		int elapsed = 0;
		if (mission.StartTime > 0)
		{
			elapsed = Math.Max(0, RealNow() - mission.StartTime);
		}
		return Math.Max(1, GetUnixTime(userId) - elapsed);
	}
}
