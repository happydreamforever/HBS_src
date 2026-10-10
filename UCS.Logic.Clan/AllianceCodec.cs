using System;
using System.Collections.Generic;
using UCS.Helpers.Binary;
using UCS.Helpers.List;

namespace UCS.Logic.Clan;

// Encoders for the alliance wire structures, reconstructed from the genuine libg
// (AllianceHeaderEntry/AllianceFullEntry/AllianceMemberEntry ::encode + getters).
// Primitive mapping: IDs in this message family are encoded as Int32, Int = AddInt (4B BE),
// String = AddString (int32 len + utf8), Bool/Byte = AddBool — all verified against
// the working avatar/stream encoders the genuine client already accepts.
public static class AllianceCodec
{
	public static void AddInt32(List<byte> d, long value)
	{
		d.AddInt((int)value);
	}

	public static long ReadLogicLong(Reader r)
	{
		long high = r.ReadInt32();
		long low = r.ReadInt32() & 0xFFFFFFFFL;
		return (high << 32) | low;
	}

	// The write side of ReadLogicLong: HIGH then LOW, 8 bytes total. Several
	// alliance Ok messages (24306/24307/24309) decode the member id with
	// readLogicLong (libg 0x39ef92 allocates 8 bytes) — sending a 4-byte id
	// there shifts the stream so the member is never found and the client UI
	// never updates live.
	public static void AddLogicLong(List<byte> d, long value)
	{
		AddInt32(d, value >> 32);
		AddInt32(d, value & 0xFFFFFFFFL);
	}

	// AllianceHeaderEntry::encode (verified working format from commit b9212b7).
	// Wire format: LogicLong(8B) allianceId + String name + Int(4B) badge +
	//               4 ints (type/members/score/requiredScore) + String allianceCode + 4 ints.
	// The client reads allianceId as readLogicLong (8B). If we send 4B AddInt32,
	// the stream is misaligned and the next alliance's data is read as the
	// remaining bytes of the name string, producing a huge "name length" that
	// triggers std::bad_alloc on the JoinableAllianceList.
	public static void EncodeHeader(List<byte> d, Alliance a)
	{
		AddInt32(d, (int)(a.AllianceId >> 32)); // +0  allianceId HIGH
		AddInt32(d, (int)a.AllianceId);          // +0  allianceId LOW (8B total)
		d.AddString(a.AllianceName);                  // +8  allianceName
		d.AddInt(a.AllianceBadge);                    // +0xc  badge
		d.AddInt(a.AllianceType);                     // +0x10 type
		d.AddInt(a.NumberOfMembers);                  // +0x14 numberOfMembers
		d.AddInt(a.Score);                            // +0x18 score
		d.AddInt(a.RequiredScore);                     // +0x1c requiredScore
		d.AddString(string.IsNullOrWhiteSpace(a.AllianceCode) ? a.AllianceName : a.AllianceCode); // +0x20 allianceCode
		d.AddInt(a.MaxMembers);                       // +0x24 maxMembers
		d.AddInt(0);                                  // +0x28 (unknown)
		d.AddInt(0);                                  // +0x2c (unknown)
		d.AddInt(0);                                  // +0x30 facebookIds list count
		d.AddInt(0);                                  // +0x34 list2 count
	}

	// AllianceMemberEntry::encode — matches AllianceMemberEntry::decode (libg 30.125,
	// 0x317410) slot for slot. The struct offsets below are the client's own accessors
	// (0x3174ce..0x317630), so a wrong order here shows a member with the wrong role,
	// level or score. Wire order:
	//   1 : writeLogicLong  avatarId       +0x00  (LogicLong = 8B)
	//   2 : writeString     facebookId     +0x08
	//   3 : writeString     name           +0x0c
	//   4 : writeInt        role           +0x10
	//   5 : writeInt        expLevel       +0x14
	//   6 : writeInt        score          +0x18
	//   7 : writeInt        order          +0x24
	//   8 : writeInt        previousOrder  +0x28
	//   9 : writeBool       newMember      +0x30
	//  10 : writeInt        collectedIntel +0x34
	//  11 : writeInt        numberOnePosCounter +0x40
	//  12 : writeInt        coopAttackStatus     +0x44
	//  13 : conditional: if the bool is 1, writeLogicLong homeId +0x04
	//  14 : writeInt        megaCrabScore      +0x1c
	//  15 : writeInt        megaCrabEventIndex +0x20
	//
	// CRITICAL: avatarId MUST be 8 bytes (high+low), not 4. The client's
	// decode reads it as readLogicLong (8B). If we send only 4B, the client
	// reads 4B of the facebookId string length as the low half of avatarId,
	// then reads the name string length as the high half — producing a huge
	// name length that causes std::bad_alloc when the client tries to allocate
	// memory for the name string. This is the cause of the crash.
	public static void EncodeMember(List<byte> d, AllianceMember m)
	{
		int score = m.Score;
		int level = m.Level < 1 ? 1 : m.Level;

		// avatarId as LogicLong (8B) — high then low
		AddInt32(d, (int)(m.AvatarId >> 32));
		AddInt32(d, (int)m.AvatarId);
		d.AddString("");                   // facebookId (empty)
		d.AddString(m.Name ?? "");         // name
		d.AddInt(m.Role);                  // +0x10 role
		d.AddInt(level);                   // +0x14 expLevel
		d.AddInt(score);                   // +0x18 score
		d.AddInt(0);                       // +0x24 order
		d.AddInt(0);                       // +0x28 previousOrder
		d.AddBool(false);                  // +0x30 newMember
		d.AddInt(0);                       // +0x34 collectedIntel
		d.AddInt(0);                       // +0x40 numberOnePosCounter
		d.AddInt(0);                       // +0x44 coopAttackStatus
		// Conditional homeId LogicLong: ALWAYS send (1) + zero LogicLong.
		// If we send bool(false), the client's decode skips the LogicLong and
		// leaves the homeId field as a null pointer. When the user clicks the
		// member, the client tries to access member->homeId->... and crashes
		// at offset +4 (homeId pointer + some field). By sending bool(true) +
		// a zero LogicLong, the client creates a non-null homeId object.
		d.AddBool(true);                   // conditional: homeId LogicLong IS present
		AddInt32(d, 0);                    // homeId HIGH
		AddInt32(d, 0);                    // homeId LOW
		d.AddInt(0);                       // +0x1c megaCrabScore
		d.AddInt(0);                       // +0x20 megaCrabEventIndex
	}


	// The eleven ints of AllianceFullEntry, in the order AllianceFullEntry::decode reads
	// them (libg 30.125: 0x316484..0x31653a). Each offset below is the client's own
	// accessor (a 4-byte `ldr r0,[r0,#n]; bx lr` at 0x31675e..), so the order and the
	// field names are both read out of the client, not assumed. EncodeFullEntry writes
	// this array as-is and AllianceDataMessage logs it, so the console line is the wire.
	internal static int[] FullEntrySlots(Alliance a)
	{
		CoopMissionState mission = a.CoopMission ?? new CoopMissionState();
		return new[]
		{
			0,                                                 // +0x18 nextAllianceSize
			0,                                                 // +0x1c intel
			mission.StartedMissions,                           // +0x20 startedMissions
			0,                                                 // +0x24 operationSuccessRate
			mission.LastStartedMissionId,                      // +0x28 lastStartedMissionId
			Math.Max(1, mission.TotalAmountOfStartedMissions), // +0x2c totalAmountOfStartedMissions
			0,                                                 // +0x30 totalOperationSuccessRate
			a.Score,                                           // +0x34 highestAmountOfForcePoints
			mission.MostStartedMissionId,                      // +0x38 mostStartedMissionId
			0,                                                 // +0x3c highestRankingPosition
			0                                                  // +0x40 taskForceAgeInDays
		};
	}

	// AllianceFullEntry::encode = header + description + 11 ints + chatFilter + members.
	//
	// The eleven ints (FullEntrySlots above) are what the client's Stats view prints and
	// what decides whether two of the task force screen's four buttons exist at all.
	//
	//   wire #  offset  field                        value sent
	//   1       +0x18   nextAllianceSize             0 — no member-capacity upgrade implemented;
	//                                                   non-zero makes the client draw that element
	//   2       +0x1c   intel                        0 — Alliance has no intel
	//   3       +0x20   startedMissions              CoopMission.StartedMissions
	//   4       +0x24   operationSuccessRate         0
	//   5       +0x28   lastStartedMissionId         CoopMission.LastStartedMissionId
	//   6       +0x2c   totalAmountOfStartedMissions CoopMission.TotalAmountOfStartedMissions, min 1
	//   7       +0x30   totalOperationSuccessRate    0
	//   8       +0x34   highestAmountOfForcePoints   Alliance.Score (no historical peak is tracked)
	//   9       +0x38   mostStartedMissionId         CoopMission.MostStartedMissionId
	//   10      +0x3c   highestRankingPosition       0
	//   11      +0x40   taskForceAgeInDays           0 — Alliance has no creation date
	//
	// A different order — the previous version sent startedMissions, lastStartedMissionId,
	// mostStartedMissionId, totalAmountOfStartedMissions and then seven zeros — leaves every
	// field in the wrong slot, and slot 6 was a literal 0. That is what hid two of the screen's
	// four buttons: AllianceScreen::setAllianceData (0x1b4b6a) and AllianceScreen::update
	// (0x1b44ee) both set button.visible = false for the Stats (+0x144) and Members (+0x148)
	// buttons while getTotalAmountOfStartedMissions() < 1, which left a task force showing only
	// Leave and Edit. Slot 6 is the same number the Stats view prints as
	// TID_OPERATIONS_STARTED_TOTAL, so it keeps the real count and is only floored at 1: 0 means
	// "this task force can have no stats and no member list", which is never true of one that
	// exists. Every setter for these offsets is dead code in 30.125 (no callers), so the client
	// cannot correct us later — the number on screen is always this one.
	public static void EncodeFullEntry(List<byte> d, Alliance a)
	{
		EncodeHeader(d, a);
		d.AddString(a.AllianceDescription);
		foreach (int slot in FullEntrySlots(a))
		{
			d.AddInt(slot);
		}
		d.AddBool(a.ChatFilterOn);
		d.AddInt(a.NumberOfMembers);
		foreach (AllianceMember m in a.Members)
		{
			EncodeMember(d, m);
		}
	}
}
