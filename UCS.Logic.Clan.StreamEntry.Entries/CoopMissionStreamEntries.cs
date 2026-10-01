using System.Collections.Generic;
using Newtonsoft.Json.Linq;
using UCS.Helpers.List;
using UCS.Logic.Clan.StreamEntry;

namespace UCS.Logic.Clan.StreamEntry.Entries;

public class CoopMissionSummaryStreamEntry : AllianceStreamEntry
{
	public int MissionId;

	public int Difficulty;

	public int VpsGained;

	public int TotalVps;

	public int AttackCount;

	public int SabotageCount;

	public int ReportCount;

	public int NewItemsCount;

	// 24312 (AllianceStreamEntryMessage) sends ONLY Entry.Encode, so this override
	// owns the whole wire — including the two ints AvatarStreamEntryMessage::decode
	// (@0x324b75) consumes before any entry body: readInt#1 = entryType (feeds
	// AvatarStreamEntryFactory::createStreamEntryByType @0x19e048), readInt#2 =
	// streamType (stored at msg+0x34; getStreamType has no BL callers — 0 is safe).
	// The Boom client does NOT use the CoC-style base layout the shared
	// AllianceStreamEntry.Encode emits (type, EntryID, SenderID, SenderID, name,
	// level, role, age, pinned): AvatarStreamEntry::decode (@0x32493a) reads
	// bool idPresent, then conditional long id, int, bool, bool. 24311 history
	// only ever carries chat types 2/3/4, which still use that base, so this
	// divergence is side-effect free.
	public override byte[] Encode
	{
		get
		{
			List<byte> list = new List<byte>();
			list.AddInt(StreamEntryType);
			list.AddInt(0);                // streamType -> msg+0x34, never read
			list.AddBool(true);            // id present
			list.AddLong(EntryID);         // +0x04
			list.AddInt(0);                // +0x08 age
			list.AddBool(false);           // +0x0c
			list.AddBool(false);           // +0x0d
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

public class CoopAttackStreamEntry : AllianceStreamEntry
{
	public int MissionId;

	public int TileIndex;

	public long AttackerAvatarID;

	public string AttackerName = "";

	public int AttackerLevel;

	public int AttackerScore;

	public int AttackerNumberOnePosCounter;

	// See the type-99 note above: this override owns the whole 24312 wire. The
	// type-30 layout chains THREE decoders, each contributing its own fields in
	// order — the old CoC-style base.Encode emitted none of them, so the client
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
			list.AddBool(true);            // id present
			list.AddLong(EntryID);         // +0x04
			list.AddInt(0);                // +0x08 age
			list.AddBool(false);           // +0x0c
			list.AddBool(false);           // +0x0d
			// BattleReportStreamEntry::decode (@0x32522e)
			list.AddInt(TileIndex);        // +0x24 tile — getEventIndexForStreamEntry returns -1 for type 30 (no table lookup)
			list.AddString(null);          // +0x10 battle-log JSON — NULL (wire -1) => getBattleLogJSON (@0x3252dd) returns 0, ctor skips the parse branch
			list.AddInt(0);                // +0x18
			list.AddInt(0);                // +0x1c
			list.AddInt(0);                // +0x20
			list.AddBool(false);           // no second avatar long => +0x14 stays 0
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
	}
}

// 24312 entry type 9 — "sabotaged a defensive building" battle-log line
// (BattleLogPopover::createSabotagePopover @0x2283ed renders it, and
// BattleLogSideBar::combineSuccessiveSabotages @0x22bbf1 merges repeats).
// getStreamEntryType @0x326130 = 9.
public class SabotageStreamEntry : AllianceStreamEntry
{
	public int MissionId;

	public int IntelSpent;

	public int BuildingCount;

	public string SabotagerName = "";

	public long SabotagerAvatarID;

	// See the type-99 note above: this override owns the whole 24312 wire.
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
			list.AddBool(true);            // id present
			list.AddLong(EntryID);         // +0x04
			list.AddInt(0);                // +0x08 age
			list.AddBool(false);           // +0x0c
			list.AddBool(false);           // +0x0d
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
}
