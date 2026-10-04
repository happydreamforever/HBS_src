using System;
using Newtonsoft.Json.Linq;
using UCS.Logic.Clan.StreamEntry.Entries;

namespace UCS.Logic.StreamEntry;

internal static class AvatarStreamEntryFactory
{
	internal static AvatarStreamEntry CreateStreamEntryByType(int type)
	{
		switch (type)
		{
			case 6:
				return new BattleLogSummaryAvatarStreamEntry();
			case 9:
				return new SabotageStreamEntry();
			case 11:
				return new DefenseLogAvatarStreamEntry();
			case 12:
				return new AttackLogAvatarStreamEntry();
			case 30:
				return new CoopAttackStreamEntry();
			case 99:
				return new CoopMissionSummaryStreamEntry();
			default:
				throw new Exception($"Unknown AvatarStreamEntryType: {type}");
		}
	}

	internal static AvatarStreamEntry UniversalLoadAndCreate(JObject jobj)
	{
		int type = jobj.Value<int>("StreamEntryType");
		AvatarStreamEntry entry = CreateStreamEntryByType(type);
		entry.LoadFromJObject(jobj);
		return entry;
	}
}
