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
	// 8c/90 — the embedded CoopState — and the trailer int to MM+0x94. Readers:
	//   int1 -> CoopState+0x00: live-attack marker; CoopMapScreen::openContextMenu
	//          (@0x23c6a0) arms the "Base under attack!" flag when it is > 0. MUST be 0
	//          while no attack is in flight — the old MissionId (1..24) blocked every base.
	//   int2 -> CoopState+0x04: CoopMapScreen::update (@0x23be82) cbz-diverges to
	//          TID_CAN_NOT_ATTACK_COOP — must simply be non-zero while an op is live.
	//   int3 -> CoopState+0x08: the hp pool anchor. update computes
	//          int3 − Σ(CoopBase destroyedHp) and keeps the LIVE banner only while the
	//          delta is ≥ 1, so int3 = Σ max hp makes the delta = hp still standing.
	//   int4 -> CoopState+0x0c: REMAINING SECONDS counted from THIS message — not an
	//          epoch. receiveMessage zeroes GameMain+0x190 on every 24166 (@0x28219a),
	//          GameMain::update adds dt each frame (@0x1a87b6), and getSecondsLeft
	//          (@0x284b24) = int4 − that uptime. An epoch here rendered as "20711d".
	//   int5 -> CoopState name index: the "operation over" banner formats
	//          TID_COOP_MISSION_NAME_%i with int5 + 1 (@0x23bd20), so int5 = MissionId-1.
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
		int hpPool = 0;
		int destroyedHp = 0;
		int destroyedBases = 0;
		if (mission.Bases != null)
		{
			foreach (CoopBase coopBase in mission.Bases)
			{
				if (coopBase == null)
				{
					continue;
				}
				hpPool += coopBase.WireMaxHp;
				destroyedHp += coopBase.WireDestroyedHp;
				if (coopBase.State == 2)
				{
					destroyedBases++;
				}
			}
		}
		long playerId = Device.Player.Avatar.UserID;
		int wireStart = CoopClientTime.GetActiveMissionWireStartTime(playerId, mission);
		int serverNow = (int)DateTimeOffset.UtcNow.ToUnixTimeSeconds();
		int remaining = Math.Max(0, mission.EndTime - serverNow);
		Data.AddInt(0);                    // int1 live-attack marker — MUST stay 0 (see header note)
		Data.AddInt(wireStart);            // int2 non-zero while live (see header note)
		Data.AddInt(hpPool);               // int3 total hp pool (see header note)
		Data.AddInt(remaining);            // int4 remaining seconds from this send
		Data.AddInt(mission.MissionId - 1); // int5 mission name index (see header note)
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
		Logger.Write($"[Alliance] CoopMissionData(24166) alliance={allianceId} player={playerId} mission={mission.MissionId} state={mission.State} destroyed={destroyedBases}/{mission.Bases?.Count ?? 0} hpStanding={hpPool - destroyedHp}/{hpPool} wireRemaining={remaining}s serverEnd={mission.EndTime}");
	}
}
