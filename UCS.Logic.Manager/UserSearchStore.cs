using System;
using System.Collections.Concurrent;
using System.Collections.Generic;

namespace UCS.Logic.Manager;

// Per-player name-search results for the High-Scores Local-tab hijack (user
// search, branch feat/user-search). /api/usersearch stores the matched player
// ids here; the next AskForAvatarLocalRankingListMessage (14404) from the SAME
// player is then answered with those ids instead of the local VP list, so the
// matches render as ordinary PlayerRankItems with a working Visit button.
// Kept until the TTL expires (not one-shot): re-tapping the Local tab within
// the window keeps showing the same matches, which reads as "the search tab"
// rather than a flaky one-shot swap.
internal static class UserSearchStore
{
	internal const int TtlSeconds = 300;

	internal const int MaxResults = 20;

	private sealed class Entry
	{
		internal DateTime At;
		internal List<long> Ids;
	}

	private static readonly ConcurrentDictionary<long, Entry> Results = new();

	internal static void Store(long searcherId, List<long> ids)
	{
		Results[searcherId] = new Entry { At = DateTime.UtcNow, Ids = ids };
	}

	// Fresh matches for this searcher, or null when none/expired.
	internal static List<long> Get(long searcherId)
	{
		if (!Results.TryGetValue(searcherId, out Entry entry))
		{
			return null;
		}
		if ((DateTime.UtcNow - entry.At).TotalSeconds > TtlSeconds)
		{
			Results.TryRemove(searcherId, out _);
			return null;
		}
		return entry.Ids;
	}
}
