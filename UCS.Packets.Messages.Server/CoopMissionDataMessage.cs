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
	// 8c/90 — the embedded CoopState — and the trailer int to MM+0x94.
	//   int1 -> CoopState+0x00: active mission id (1..24). CoopMapScreen::update uses
	//          this for the live-operation UI; openContextMenu only arms "under
	//          attack" when int1>0 AND base int3!=int4 (full-health bases keep
	//          int3==int4 so attacks stay allowed).
	//   int2 -> CoopState+0x04: non-zero while the operation is running. update
	//          treats int2==0 as no live operation (@0x23be85). Use client-clock
	//          start time, not server State.
	//   int3 -> CoopState+0x08: destroyed-base change counter.
	//   int4 -> CoopState+0x0c: epoch end on the 24101 clock; getSecondsLeft =
	//          int4 - globalTime (@0x284b24). CoopClientTime maps the REAL
	//          remaining window onto the recipient's clock so the countdown
	//          reaches 0 — while it is > 0 the client keeps the live-operation
	//          view (createMission @0x23a79a returns without building the
	//          operation cards, so no START then is correct behavior).
	//   trailer -> MM+0x94: mission id; isCurrentMission @0x284b18 matches this
	//          against the requested mission before newCoopMissionStarted runs.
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
		int clientNow = CoopClientTime.GetUnixTime(userId);
		int wireStartTime = CoopClientTime.GetActiveMissionWireStartTime(userId, mission);
		int wireEndTime = CoopClientTime.GetActiveMissionWireEndTime(userId, mission);
		int remaining = mission.EndTime > 0 ? mission.EndTime - (int)DateTimeOffset.UtcNow.ToUnixTimeSeconds() : 0;
		Logger.Write($"[Alliance] CoopMissionData(24166) alliance={allianceId} player={userId} mission={mission.MissionId} state={mission.State} destroyed={destroyed}/{mission.Bases?.Count ?? 0} wireStart={wireStartTime} wireEndTime={wireEndTime} clientNow={clientNow} serverEndTime={mission.EndTime} remaining={remaining}s");
		Data.AddInt(mission.MissionId);
		Data.AddInt(wireStartTime);
		Data.AddInt(destroyed);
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
		Data.AddInt(mission.MissionId);
	}
}
