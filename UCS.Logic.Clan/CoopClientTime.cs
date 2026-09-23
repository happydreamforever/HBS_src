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
		const int operationWindowSeconds = 86400;
		// Server persists EndTime with real UTC (CoopNow). Player 100026 receives
		// HammermanTestUnixTime in 24101 while coop globalTime often stays ~0, so
		// publishing the UTC EndTime makes getSecondsLeft ≈ EndTime (~20720d).
		// When server EndTime is far ahead of the 24101 clock, send a small epoch
		// value so getSecondsLeft ≈ 24h while globalTime is still unset.
		if (mission.EndTime > now + operationWindowSeconds + 3600)
		{
			return operationWindowSeconds;
		}
		return now + operationWindowSeconds;
	}
}
