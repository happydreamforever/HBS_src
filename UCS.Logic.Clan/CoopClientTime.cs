using System;

namespace UCS.Logic.Clan;

// 24166 (CoopMissionData) does NOT share the 24101/globalTime epoch. Its countdown is
// uptime-based: MessageManager::receiveMessage zeroes GameMain+0x190 on every 24166
// (@0x28219a), GameMain::update adds dt each frame (@0x1a87b6), and
// CoopState::getSecondsLeft (@0x284b24) = int4 − that uptime — so the message carries
// REMAINING SECONDS, not an end time (CoopMissionDataMessage now sends exactly that).
// The only remaining consumer of this class is int2, which the client merely tests
// for non-zero (CoopMapScreen::update cbz @0x23be85 → TID_CAN_NOT_ATTACK_COOP).
internal static class CoopClientTime
{
	// Non-zero while an operation is live: the UTC start moment, clamped to >= 1.
	public static int GetActiveMissionWireStartTime(long userId, CoopMissionState mission)
	{
		if (mission == null || mission.MissionId < 0 || mission.State != 1)
		{
			return 0;
		}
		return Math.Max(1, mission.StartTime);
	}
}
