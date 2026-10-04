using System.Collections.Generic;
using Newtonsoft.Json.Linq;
using UCS.Helpers.List;
using UCS.Logic.Clan.StreamEntry;
using UCS.Logic.StreamEntry;

namespace UCS.Logic.Clan.StreamEntry.Entries;

// These three ride 24412 (AvatarStreamEntryMessage), NOT 24312: the alliance
// path's StreamEntryFactory::createStreamEntryByType (@0x3243d1) only builds
// types 2..6 and AllianceStreamEntryMessage::decode (@0x323399) derefs the
// null with no check — broadcasting type 9/30/99 there was the round-2 device
// SIGSEGV. 24412's decode (@0x324b75) reads two leading ints (entryType ->
// AvatarStreamEntryFactory @0x19e048, which DOES build 9/30/60/99; streamType
// -> msg+0x34, never read back — 0 is safe), null-checks the factory result,
// then hands the rest to the entry's own decode.
internal class CoopMissionSummaryStreamEntry : AvatarStreamEntry
{
	public int MissionId;

	public int Difficulty;

	public int VpsGained;

	public int TotalVps;

	public int AttackCount;

	public int SabotageCount;

	public int ReportCount;

	public int NewItemsCount;

	// This override owns the whole 24412 wire. AvatarStreamEntry::decode
	// (@0x32493a) reads bool idPresent, then the conditional long id, int age,
	// and TWO bools — consecutive bools pack one BIT each into one byte
	// (reader @0x39ec34; see Writer.AddBoolBits), which is why the pair below
	// is a single AddBoolBits byte, not two AddBool bytes.
	public override byte[] Encode
	{
		get
		{
			List<byte> list = new List<byte>();
			list.AddInt(StreamEntryType);
			list.AddInt(0);                // streamType -> msg+0x34, never read
			list.AddBool(true);            // id present (bit 0; the long re-aligns)
			list.AddLong(EntryID);         // +0x04
			list.AddInt(0);                // +0x08 age
			list.AddBoolBits(false, false); // +0x0c/+0x0d — 2 bits, one byte
			// CoopMissionSummaryStreamEntry::decode (@0x325500): AvatarStreamEntry
			// base ONLY (no BattleReport layer), then exactly 6 ints.
			list.AddInt(MissionId);        // +0x10
			list.AddInt(Difficulty);       // +0x14
			list.AddInt(VpsGained);        // +0x18
			list.AddInt(TotalVps);         // +0x1c
			list.AddInt(AttackCount);      // +0x20
			list.AddInt(SabotageCount);    // +0x24
			// getNewItemsCount (+0x28) and getReportCount (+0x2c) are OFF-WIRE: the
			// ctor (@0x32548d) zeroes 0x20 bytes at +0x10 and decode fills only the
			// six ints above, so sending them made the next entry's decode start
			// mid-garbage.
			return list.ToArray();
		}
	}

	public override JObject SaveToJObject
	{
		get
		{
			JObject saveToJObject = base.SaveToJObject;
			saveToJObject["MissionId"] = MissionId;
			saveToJObject["Difficulty"] = Difficulty;
			saveToJObject["VpsGained"] = VpsGained;
			saveToJObject["TotalVps"] = TotalVps;
			saveToJObject["AttackCount"] = AttackCount;
			saveToJObject["SabotageCount"] = SabotageCount;
			saveToJObject["ReportCount"] = ReportCount;
			saveToJObject["NewItemsCount"] = NewItemsCount;
			return saveToJObject;
		}
	}

	public CoopMissionSummaryStreamEntry()
	{
		StreamEntryType = 99;
	}

	public override void LoadFromJObject(JObject jobj)
	{
		base.LoadFromJObject(jobj);
		MissionId = jobj.Value<int>("MissionId");
		Difficulty = jobj.Value<int>("Difficulty");
		VpsGained = jobj.Value<int>("VpsGained");
		TotalVps = jobj.Value<int>("TotalVps");
		AttackCount = jobj.Value<int>("AttackCount");
		SabotageCount = jobj.Value<int>("SabotageCount");
		ReportCount = jobj.Value<int>("ReportCount");
		NewItemsCount = jobj.Value<int>("NewItemsCount");
	}
}

internal class CoopAttackStreamEntry : AvatarStreamEntry
{
	public int MissionId;

	public int TileIndex;

	public long AttackerAvatarID;

	public string AttackerName = "";

	public int AttackerLevel;

	public int AttackerScore;

	public int AttackerNumberOnePosCounter;

	// Replay stamping (round 4): the Watch Replay button on this entry's
	// battle-log popover exists only when attackReplayId != 0, majorVersion
	// == 30 and contentVersion == GameMain+0xc8 (the login-echoed
	// ContentVersion) — BattleLogPopover::isReplayEnabled @0x229ea9. The id
	// resolves through CoopRaidReplayStore when the client sends 14366.
	public int AttackReplayId;

	public int MajorVersion;

	public int Build;

	public int ContentVersion;

	// See the type-99 note above: this override owns the whole 24412 wire. The
	// type-30 layout chains THREE decoders, each contributing its own fields in
	// order. The old CoC-style base.Encode emitted none of them, so the client
	// consumed EntryID's low word as streamType, its high word as the idPresent
	// bool, and then read strings at garbage lengths: the deterministic GLThread
	// SIGSEGV the moment an attack entry was broadcast as the battlefield opened.
	public override byte[] Encode
	{
		get
		{
			List<byte> list = new List<byte>();
			list.AddInt(StreamEntryType);
			list.AddInt(0);                // streamType -> msg+0x34, never read
			// AvatarStreamEntry::decode (@0x32493a)
			list.AddBool(true);            // id present (bit 0; the long re-aligns)
			list.AddLong(EntryID);         // +0x04
			list.AddInt(0);                // +0x08 age
			list.AddBoolBits(false, false); // +0x0c/+0x0d — 2 bits, one byte
			// BattleReportStreamEntry::decode (@0x32522e), in wire order:
			// int -> +0x24 tile, string(900000) -> +0x10 battle-log JSON,
			// int -> +0x18 majorVersion, int -> +0x1c build, int -> +0x20
			// contentVersion, LONG -> +0x14 attackReplayId. The long reader
			// (ByteStream vtable+0x6c, the same slot AttackerAvatarID uses
			// below) is UNCONDITIONAL: the bool + conditional-int pair this
			// slot used to send desynced the whole coop tail — garbage
			// missionId made the sidebar's getTileIndexForStreamEntry
			// (@0x22e564) force tile -1, and LogicPlayerMap::getNode (-1)
			// (@0x2f00a0, no bounds check) crashed isAttackable() on garbage:
			// the deterministic Active-log SIGSEGV. isReplayEnabled
			// (@0x229ea9) reads +0x14 != 0, +0x18 == 30, +0x20 == GameMain+0xc8.
			list.AddInt(TileIndex);        // +0x24 tile
			list.AddString(null);          // +0x10 battle-log JSON — NULL (wire -1) => getBattleLogJSON (@0x3252dd) returns 0, ctor skips the parse branch
			list.AddInt(MajorVersion);     // +0x18 — 30 = the coop marker isReplayEnabled wants
			list.AddInt(Build);            // +0x1c
			list.AddInt(ContentVersion);   // +0x20 — the sender device's login ContentVersion
			list.AddLong(AttackReplayId);  // +0x14 — 8-byte long, always present (low word kept)
			// CoopAttackStreamEntry::decode (@0x3253ac)
			list.AddInt(-1);               // +0x28 unread; -1 = the ctor default
			list.AddInt(MissionId);        // +0x2c
			list.AddInt(AttackerLevel);    // +0x30
			list.AddInt(AttackerScore);    // +0x34
			list.AddInt(AttackerNumberOnePosCounter); // +0x38
			list.AddString(AttackerName ?? "");       // +0x3c
			list.AddLong(AttackerAvatarID);           // +0x40
			return list.ToArray();
		}
	}

	public override JObject SaveToJObject
	{
		get
		{
			JObject saveToJObject = base.SaveToJObject;
			saveToJObject["MissionId"] = MissionId;
			saveToJObject["TileIndex"] = TileIndex;
			saveToJObject["AttackerAvatarID"] = AttackerAvatarID;
			saveToJObject["AttackerName"] = AttackerName;
			saveToJObject["AttackerLevel"] = AttackerLevel;
			saveToJObject["AttackerScore"] = AttackerScore;
			saveToJObject["AttackerNumberOnePosCounter"] = AttackerNumberOnePosCounter;
			saveToJObject["AttackReplayId"] = AttackReplayId;
			saveToJObject["MajorVersion"] = MajorVersion;
			saveToJObject["Build"] = Build;
			saveToJObject["ContentVersion"] = ContentVersion;
			return saveToJObject;
		}
	}

	public CoopAttackStreamEntry()
	{
		StreamEntryType = 30;
	}

	public override void LoadFromJObject(JObject jobj)
	{
		base.LoadFromJObject(jobj);
		MissionId = jobj.Value<int>("MissionId");
		TileIndex = jobj.Value<int>("TileIndex");
		AttackerAvatarID = jobj.Value<long>("AttackerAvatarID");
		AttackerName = jobj.Value<string>("AttackerName") ?? "";
		AttackerLevel = jobj.Value<int>("AttackerLevel");
		AttackerScore = jobj.Value<int>("AttackerScore");
		AttackerNumberOnePosCounter = jobj.Value<int>("AttackerNumberOnePosCounter");
		AttackReplayId = jobj.Value<int>("AttackReplayId");
		MajorVersion = jobj.Value<int>("MajorVersion");
		Build = jobj.Value<int>("Build");
		ContentVersion = jobj.Value<int>("ContentVersion");
	}
}

// 24412 entry type 9 — "sabotaged a defensive building" battle-log line
// (BattleLogPopover::createSabotagePopover @0x2283ed renders it, and
// BattleLogSideBar::combineSuccessiveSabotages @0x22bbf1 merges repeats).
// getStreamEntryType @0x326130 = 9.
internal class SabotageStreamEntry : AvatarStreamEntry
{
	public int MissionId;

	public int IntelSpent;

	public int BuildingCount;

	public string SabotagerName = "";

	public long SabotagerAvatarID;

	// See the type-99 note above: this override owns the whole 24412 wire.
	// SabotageStreamEntry::decode (@0x325ff0) = AvatarStreamEntry base
	// (@0x19e150) then, in order: readInt -> +0x10, readInt -> +0x14 (the intel
	// spent — decode also copies it to +0x30 for the sidebar's revert),
	// readInt -> +0x18, readString(900000) -> +0x24 (sabotager name — plain
	// length-prefixed string, slot vtable+0x48 with the max-length arg
	// 0xDBBA0), readInt -> +0x1c, readInt -> +0x20, readLong -> +0x28
	// (sabotager avatar id). The popover formats the name, a +0x18 getter and
	// the +0x14 intel value into its text.
	public override byte[] Encode
	{
		get
		{
			List<byte> list = new List<byte>();
			list.AddInt(StreamEntryType);
			list.AddInt(0);                // streamType -> msg+0x34, never read
			list.AddBool(true);            // id present (bit 0; the long re-aligns)
			list.AddLong(EntryID);         // +0x04
			list.AddInt(0);                // +0x08 age
			list.AddBoolBits(false, false); // +0x0c/+0x0d — 2 bits, one byte
			list.AddInt(MissionId);        // +0x10
			list.AddInt(IntelSpent);       // +0x14 intel spent (popover text)
			list.AddInt(BuildingCount);    // +0x18 building count (popover text)
			list.AddString(SabotagerName ?? ""); // +0x24 sabotager name
			list.AddInt(0);                // +0x1c
			list.AddInt(0);                // +0x20
			list.AddLong(SabotagerAvatarID);     // +0x28
			return list.ToArray();
		}
	}

	public SabotageStreamEntry()
	{
		StreamEntryType = 9;
	}

	// Persistence round-trip (Mongo rows are JSON): without this the
	// 24411-rebuilt entry encodes all zeros — a blank log line.
	public override JObject SaveToJObject
	{
		get
		{
			JObject saveToJObject = base.SaveToJObject;
			saveToJObject["MissionId"] = MissionId;
			saveToJObject["IntelSpent"] = IntelSpent;
			saveToJObject["BuildingCount"] = BuildingCount;
			saveToJObject["SabotagerName"] = SabotagerName ?? "";
			saveToJObject["SabotagerAvatarID"] = SabotagerAvatarID;
			return saveToJObject;
		}
	}

	public override void LoadFromJObject(JObject jobj)
	{
		base.LoadFromJObject(jobj);
		MissionId = jobj.Value<int>("MissionId");
		IntelSpent = jobj.Value<int>("IntelSpent");
		BuildingCount = jobj.Value<int>("BuildingCount");
		SabotagerName = jobj.Value<string>("SabotagerName") ?? "";
		SabotagerAvatarID = jobj.Value<long>("SabotagerAvatarID");
	}
}
