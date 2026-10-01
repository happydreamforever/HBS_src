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

	// AllianceMemberEntry::encode (verified against libg.so ARM at 0x31735C).
	// Wire order from disassembly:
	//  1: writeLogicLong(stream, struct[0])  — avatarId (LogicLong = 8B)
	//  2: writeString(stream, struct[2])     — facebookId
	//  3: writeString(stream, struct[3])     — name
	//  4: writeInt(stream, struct[4])        — score
	//  5: writeInt(stream, struct[5])        — level
	//  6: writeInt(stream, struct[6])        — role
	//  7: writeInt(stream, struct[9])        — +36
	//  8: writeInt(stream, struct[10])       — +40
	//  9: writeBool(stream, struct[12] byte) — +48
	// 10: writeInt(stream, struct[13])       — +52
	// 11: writeInt(stream, struct[16])       — +64
	// 12: writeInt(stream, struct[17])       — +68
	// 13: conditional: if struct[1]!=0 writeBool(1)+writeLogicLong(struct[1])
	//     else writeBool(0) (no facebook LogicLong)
	// 14: writeInt(stream, struct[7])        — +28
	// 15: writeInt(stream, struct[8])        — +32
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
		d.AddInt(m.Role);                  // +16 role
		d.AddInt(level);                   // +20 level
		d.AddInt(score);                   // +24 score
		d.AddInt(0);                       // +36
		d.AddInt(0);                       // +40
		d.AddBool(false);                  // +48
		d.AddInt(0);                       // +52
		d.AddInt(0);                       // +64
		d.AddInt(m.CoopAttackStatus);      // +0x44 coopAttackStatus (1 = attack left this op)
		// Conditional facebook LogicLong: ALWAYS send (1) + zero LogicLong.
		// If we send bool(false), the client's decode skips the LogicLong and
		// leaves the badge field as a null pointer. When the user clicks the
		// member, the client tries to access member->badge->... and crashes
		// at offset +4 (badge pointer + some field). By sending bool(true) +
		// a zero LogicLong, the client creates a non-null badge object.
		d.AddBool(true);                   // conditional: facebook LogicLong IS present
		AddInt32(d, 0);                   // badge HIGH
		AddInt32(d, 0);                   // badge LOW
		d.AddInt(0);                       // +28
		d.AddInt(0);                       // +32
	}


	// The eleven ints of AllianceFullEntry, in the order AllianceFullEntry::decode reads
	// them (libg 30.125: 0x316484..0x31653a).
	internal static int[] FullEntrySlots(Alliance a)
	{
		CoopMissionState mission = a.CoopMission ?? new CoopMissionState();
		return new[]
		{
			0,
			0,
			mission.StartedMissions,
			0,
			mission.LastStartedMissionId,
			Math.Max(1, mission.TotalAmountOfStartedMissions),
			0,
			a.Score,
			mission.MostStartedMissionId,
			0,
			0
		};
	}

	// AllianceFullEntry::encode = header + description + 11 ints + chatFilter + members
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
