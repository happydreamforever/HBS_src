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
	//   int1 -> CoopState+0x00: the SAME slot 24172's int writes (handler @0x2822b0).
	//          It is the coop ATTACK button's gate, not an "under attack" blocker
	//          (round-2 RE, try_20): openContextMenu (@0x23c692) needs int1 > 0 —
	//          next to the op being live and the base not destroyed — before the
	//          PlayerActionMenu ctor adds the ATTACK button. We keep 0 HERE because
	//          24172 always follows this message (login + START broadcast) and
	//          carries the authoritative remaining-attacks value.
	//   int2 -> CoopState+0x04: CoopMapScreen::update (@0x23be82) cbz-diverges to
	//          TID_CAN_NOT_ATTACK_COOP — must simply be non-zero while an op is live.
	//   int3 -> CoopState+0x08: the task force's total attacks for this operation
	//          (1 per member). update computes int3 − Σ(CoopBase attackCount) and
	//          keeps the LIVE banner only while the delta is ≥ 1 — the delta is the
	//          attacks still unused, and the client shows it as "Task Force attacks
	//          remaining". Keep the units of int3 and CoopBase int5 identical.
	//   int4 -> CoopState+0x0c: REMAINING SECONDS counted from THIS message — not an
	//          epoch. receiveMessage zeroes GameMain+0x190 on every 24166 (@0x28219a),
	//          GameMain::update adds dt each frame (@0x1a87b6), and getSecondsLeft
	//          (@0x284b24) = int4 − that uptime. An epoch here rendered as "20711d".
	//   int5 -> CoopState name index: the "operation over" banner formats
	//          TID_COOP_MISSION_NAME_%i with int5 + 1 (@0x23bd20), so int5 = MissionId-1.
	// The trailer lands in MM+0x94, whose reader isCurrentMission (@0x284af4):
	//   (MM+0x98 != 0) && getSecondsLeft(CoopState) >= 1 && (MM+0x94 == missionId)
	// — it decides whether a stream entry's mission is the one currently on the
	// map, so the trailer MUST carry MissionId (0 made every entry look stale).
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
		int attacksUsed = 0;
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
				attacksUsed += Math.Max(0, coopBase.AttackCount);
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
		int attackPool = Math.Max(1, alliance.Members?.Count ?? 1);
		Data.AddInt(0);                    // int1 live-attack marker — MUST stay 0 (see header note)
		Data.AddInt(wireStart);            // int2 non-zero while live (see header note)
		Data.AddInt(attackPool);           // int3 task-force attack pool (see header note)
		Data.AddInt(remaining);            // int4 remaining seconds from this send
		Data.AddInt(mission.MissionId - 1); // int5 mission name index (see header note)
		// int6 -> MM+0x90, the SAME slot 24377 writes: the sabotage intel price.
		// Sending 0 here made the button free-looking until the first 24377.
		Data.AddInt(SabotageLogic.GetSabotageCost(mission));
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
		Data.AddInt(mission.MissionId); // trailer -> MM+0x94, read by isCurrentMission (@0x284af4)
		Logger.Write($"[Alliance] CoopMissionData(24166) alliance={allianceId} player={playerId} mission={mission.MissionId} state={mission.State} destroyed={destroyedBases}/{mission.Bases?.Count ?? 0} attacksLeft={attackPool - attacksUsed}/{attackPool} hpStanding={hpPool - destroyedHp}/{hpPool} wireRemaining={remaining}s serverEnd={mission.EndTime}");
	}
}
