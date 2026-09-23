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

	public static int GetActiveMissionWireEndTime(long userId, CoopMissionState mission)
	{
		if (mission == null || mission.MissionId < 0 || mission.State != 1)
		{
			return 0;
		}
		int now = GetUnixTime(userId);
		return mission.EndTime > now ? mission.EndTime : now + 86400;
	}
}
