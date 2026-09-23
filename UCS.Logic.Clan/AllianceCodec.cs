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

	// AllianceMemberEntry::encode — matches AllianceMemberEntry::decode (libg 30.125,
	// 0x317410) slot for slot.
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
		d.AddInt(m.CoopAttackStatus);      // +0x44 coopAttackStatus (1 = attack left)
		// Conditional homeId LogicLong: ALWAYS send (1) + zero LogicLong.
		d.AddBool(true);
		AddInt32(d, 0);                    // homeId HIGH
		AddInt32(d, 0);                    // homeId LOW
		d.AddInt(0);                       // +0x1c megaCrabScore
		d.AddInt(0);                       // +0x20 megaCrabEventIndex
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
