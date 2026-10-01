using System;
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
				if (coopBase != null && coopBase.State == 2)
				{
					destroyed++;
				}
			}
		}
		long playerId = Device.Player.Avatar.UserID;
		int wireStart = CoopClientTime.GetActiveMissionWireStartTime(playerId, mission);
		int wireEnd = CoopClientTime.GetActiveMissionWireEndTime(playerId, mission);
		Data.AddInt(0);          // int1 live-attack marker — MUST stay 0 (see header note)
		Data.AddInt(wireStart);  // int2 start time on the recipient's 24101 clock
		Data.AddInt(destroyed);  // int3 destroyed-base count
		Data.AddInt(wireEnd);    // int4 end time on the recipient's 24101 clock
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
		Data.AddInt(0);          // trailer -> MM+0x94, never read
		Logger.Write($"[Alliance] CoopMissionData(24166) alliance={allianceId} player={playerId} mission={mission.MissionId} state={mission.State} destroyed={destroyed}/{mission.Bases?.Count ?? 0} wireStart={wireStart} wireEnd={wireEnd} clientNow={CoopClientTime.GetUnixTime(playerId)} serverEnd={mission.EndTime} remaining={Math.Max(0, mission.EndTime - (int)DateTimeOffset.UtcNow.ToUnixTimeSeconds())}s");
	}
}
