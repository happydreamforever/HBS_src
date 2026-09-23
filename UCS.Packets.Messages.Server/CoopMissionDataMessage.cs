using System.Collections.Generic;
using UCS.Core;
using UCS.Helpers.List;
using UCS.Logic.Clan;
using UCS.Logic.Manager;

namespace UCS.Packets.Messages.Server;

internal class CoopMissionDataMessage : Message
{
	public CoopMissionDataMessage(Device client)
		: base(client)
	{
		Identifier = 24166;
	}

	// Wire order proven in libg MessageManager::receiveMessage @0x28219e (24166 handler,
	// service node type 9): the 6 header ints are copied to MessageManager+0x74/78/7c/80/
	// 8c/90 — the embedded CoopState — and the trailer int to MM+0x94. Only three slots
	// have gameplay readers:
	//   int1 -> CoopState+0x00: live-attack marker; CoopMapScreen::openContextMenu
	//          (@0x23c6a0) arms the "Base under attack!" flag when it is > 0. MUST be 0
	//          while no attack is in flight — the old MissionId (1..24) blocked every base.
	//   int4 -> CoopState+0x0c: epoch end time; CoopState::getSecondsLeft (@0x284b24)
	//          computes this minus the client's global-time float.
	//   int3 -> CoopState+0x08: consumed by CoopMapScreen::update as a change-detect
	//          counter; we send the destroyed-base count.
	// The trailer lands in MM+0x94 whose only reader (isCurrentMission @0x284af4) is
	// never called, so 0 is fine.
	internal override void Encode()
	{
		long allianceId = Device.Player.Avatar.AllianceId;
		AllianceManager.PrepareCoopMissionForWire(allianceId);
		Alliance alliance = AllianceManager.Get(allianceId);
		CoopMissionState mission = alliance?.CoopMission;
		if (mission == null || mission.MissionId < 0)
		{
			Logger.Write($"[Alliance] CoopMissionData(24166) alliance={allianceId} idle");
			Data.AddInt(-1);
			Data.AddInt(0);
			Data.AddInt(0);
			Data.AddInt(0);
			Data.AddInt(0);
			Data.AddInt(0);
			Data.AddInt(0);
			Data.AddInt(0);
			return;
		}
		int destroyed = 0;
		if (mission.Bases != null)
		{
			foreach (CoopBase coopBase in mission.Bases)
			{
				if (coopBase != null && coopBase.State == 2
					&& (coopBase.RemainingHpPercent <= 0 || coopBase.RemainingHp <= 0))
				{
					destroyed++;
				}
			}
		}
		long userId = Device.Player.Avatar.UserID;
		int wireEndTime = CoopClientTime.GetActiveMissionWireEndTime(userId, mission);
		Logger.Write($"[Alliance] CoopMissionData(24166) alliance={allianceId} player={userId} mission={mission.MissionId} state={mission.State} destroyed={destroyed}/{mission.Bases?.Count ?? 0} wireEndTime={wireEndTime} clientNow={CoopClientTime.GetUnixTime(userId)} serverEndTime={mission.EndTime}");
		Data.AddInt(0);
		Data.AddInt(mission.State);
		Data.AddInt(destroyed);
		// int4 -> CoopState+0x0c: getSecondsLeft = EndTime - globalTime. EndTime must
		// use the same clock as OwnHomeDataMessage (24101). wireEndTime=0 makes
		// getSecondsLeft<=0 and the client shows "Operation over" immediately.
		Data.AddInt(wireEndTime);
		Data.AddInt(0);
		Data.AddInt(0);
		Data.AddInt(mission.Bases?.Count ?? 0);
		if (mission.Bases != null)
		{
			foreach (CoopBase coopBase in mission.Bases)
			{
				if (coopBase == null)
				{
					continue;
				}
				if (string.IsNullOrEmpty(coopBase.LevelJson))
				{
					coopBase.LevelJson = CoopMissionCatalog.GetLevelJson(coopBase);
				}
				Data.AddRange(coopBase.Encode);
			}
		}
		Data.AddInt(0);
	}
}
