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
		// EndTime must live on the same epoch as 24101 / globalTime. A bare 86400
		// only works for the single frame globalTime is still 0 after 24166; once
		// globalTime catches up to Hammerman (~1.78e9) getSecondsLeft goes negative
		// and the client shows "Operation over" + cooldown.
		return now + operationWindowSeconds;
	}

	public static int GetActiveMissionWireStartTime(long userId, CoopMissionState mission)
	{
		if (mission == null || mission.MissionId < 0 || mission.State != 1)
		{
			return 0;
		}
		int now = GetUnixTime(userId);
		// int2 must be non-zero while an operation is live (CoopMapScreen::update
		// cbz on CoopState+0x04 @0x23be85). Use the 24101 clock, not UTC StartTime.
		if (mission.StartTime > 0 && mission.StartTime <= now)
		{
			return mission.StartTime;
		}
		return now;
	}
}
