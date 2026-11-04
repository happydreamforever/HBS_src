using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using UCS.Database;
using UCS.Logic.Clan;

namespace UCS.Logic.Manager;

internal sealed class AvatarRankingEntryData
{
	internal long PlayerID;
	internal string PlayerName;
	internal int Order;
	internal int Score;
	internal int PreviousOrder;
	internal int Level;
	internal int NumberOnePosCounter;
	internal long VisitPlayerID;
	internal string Region;
	internal long AllianceID;
	internal string AllianceName;
	internal int AllianceBadgeData;
}

// Builds the entries for AvatarRankingListMessage (24403). The ranking type
// decides the member set and the score column, mirroring the 30.125 client's
// RankingMenu: 0/1 = victory points, 2 = task force megabase, 3 = local
// megabase, 4 = global megabase, 5 = requested avatar ids (friends).
internal static class RankingListManager
{
	internal const int RankingTypeVp = 0;
	internal const int RankingTypeGlobalVp = 1;
	internal const int RankingTypeTaskforceMegabase = 2;
	internal const int RankingTypeLocalMegabase = 3;
	internal const int RankingTypeGlobalMegabase = 4;
	internal const int RankingTypeCustomMegabase = 5;

	// Leaderboards ship the top 100 only, like the official servers. The client
	// builds a full PlayerRankItem (UI object + text layout) per entry on its UI
	// thread — a 3000+ entry list wedged it solid (High Scores spinner frozen,
	// frame diffs bit-identical, live-reprobed 11/03).
	internal const int MaxEntries = 100;

	private sealed class PlayerSnapshot
	{
		internal long PlayerID;
		internal string PlayerName;
		internal int AvatarLevel;
		internal int NumberOnePosCounter;
		internal int VictoryPoint;
		internal int MegabaseScore;
		internal long AllianceID;
		internal string AllianceName;
		internal int AllianceBadgeData;
	}

	internal static bool IsMegabaseRanking(int rankingType)
	{
		return rankingType == RankingTypeTaskforceMegabase ||
		       rankingType == RankingTypeLocalMegabase ||
		       rankingType == RankingTypeGlobalMegabase ||
		       rankingType == RankingTypeCustomMegabase;
	}

	internal static List<AvatarRankingEntryData> BuildEntries(int rankingType, long allianceId,
		List<long> requestedAvatarIds)
	{
		List<PlayerSnapshot> snapshots = LoadSnapshots();

		IEnumerable<PlayerSnapshot> selection;
		if (rankingType == RankingTypeTaskforceMegabase)
		{
			selection = snapshots.Where(s => s.AllianceID != 0 && s.AllianceID == allianceId);
		}
		else if (rankingType == RankingTypeCustomMegabase)
		{
			List<long> wanted = requestedAvatarIds ?? new List<long>();
			selection = snapshots.Where(s => wanted.Contains(s.PlayerID));
		}
		else
		{
			selection = snapshots;
		}

		bool megabase = IsMegabaseRanking(rankingType);
		List<PlayerSnapshot> ordered = selection
			.OrderByDescending(s => megabase ? s.MegabaseScore : s.VictoryPoint)
			.ThenBy(s => s.PlayerID)
			.Take(MaxEntries)
			.ToList();

		List<AvatarRankingEntryData> entries = new List<AvatarRankingEntryData>(ordered.Count);
		for (int i = 0; i < ordered.Count; i++)
		{
			PlayerSnapshot snapshot = ordered[i];
			entries.Add(ToEntry(snapshot, i + 1, megabase ? snapshot.MegabaseScore : snapshot.VictoryPoint));
		}
		return entries;
	}

	// User search (branch feat/user-search): the WebAPI /api/usersearch scans
	// the same snapshot pool the leaderboards walk. Ordering is relevance-based
	// — exact name, then prefix, then substring, ties broken by VP — so the
	// best match leads the tab. cap <= 0 falls back to the leaderboard cap.
	internal static List<AvatarRankingEntryData> SearchByName(string query, int cap)
	{
		List<AvatarRankingEntryData> empty = new List<AvatarRankingEntryData>();
		if (string.IsNullOrWhiteSpace(query))
		{
			return empty;
		}
		string needle = query.Trim();
		bool Exact(PlayerSnapshot s) => string.Equals(s.PlayerName, needle, StringComparison.OrdinalIgnoreCase);
		bool Prefix(PlayerSnapshot s) => s.PlayerName.StartsWith(needle, StringComparison.OrdinalIgnoreCase);
		bool Contains(PlayerSnapshot s) => s.PlayerName.IndexOf(needle, StringComparison.OrdinalIgnoreCase) >= 0;
		return LoadSnapshots()
			.Where(s => Exact(s) || Prefix(s) || Contains(s))
			.OrderByDescending(s => Exact(s) ? 3 : Prefix(s) ? 2 : 1)
			.ThenByDescending(s => s.VictoryPoint)
			.ThenBy(s => s.PlayerID)
			.Take(cap > 0 ? cap : MaxEntries)
			.Select((s, i) => ToEntry(s, i + 1, s.VictoryPoint))
			.ToList();
	}

	// Answers the hijacked 14404 with the stored search matches, preserving the
	// relevance order they were stored in. Missing saves are skipped; the score
	// column shows VP like the tab normally does (the reply keeps RankingType
	// 0, so the Local tab renders the rows unchanged).
	internal static List<AvatarRankingEntryData> BuildEntriesForIds(List<long> ids)
	{
		List<AvatarRankingEntryData> entries = new List<AvatarRankingEntryData>(ids?.Count ?? 0);
		if (ids == null || ids.Count == 0)
		{
			return entries;
		}
		Dictionary<long, PlayerSnapshot> byId = LoadSnapshots().ToDictionary(s => s.PlayerID);
		foreach (long id in ids)
		{
			if (byId.TryGetValue(id, out PlayerSnapshot snapshot))
			{
				entries.Add(ToEntry(snapshot, entries.Count + 1, snapshot.VictoryPoint));
			}
		}
		return entries;
	}

	private static AvatarRankingEntryData ToEntry(PlayerSnapshot snapshot, int order, int score)
	{
		return new AvatarRankingEntryData
		{
			PlayerID = snapshot.PlayerID,
			PlayerName = snapshot.PlayerName,
			Order = order,
			Score = score,
			PreviousOrder = order,
			Level = snapshot.AvatarLevel,
			NumberOnePosCounter = snapshot.NumberOnePosCounter,
			VisitPlayerID = snapshot.PlayerID,
			Region = "CN",
			AllianceID = snapshot.AllianceID,
			AllianceName = snapshot.AllianceName,
			AllianceBadgeData = snapshot.AllianceBadgeData
		};
	}

	// Reads the ranking-relevant fields straight from Mongo player records (a full
	// ClientAvatar load drags the whole home base along, which the ranking
	// never needs). Alliance membership is reconciled against the alliance store
	// the same way LoadFromJSONHBSimple does, so kicked/renamed task forces
	// show up correctly.
	//
	// The scan is expensive (~3.2k avatar reads + an alliance lookup each) and
	// every ranking wire pays it: the login auto-fires 14403 AND prefetches
	// 14404, so a fresh login ran three concurrent scans and each took 15s+ —
	// both the tab lag seen 11/03 and the user-search client timeouts trace
	// here, not just to the (since removed) payload-hex logging. Cache the pool
	// for a short window; callers only read it, sharing is safe. A renamed/new
	// player shows up within the TTL, which is fine for a leaderboard.
	private static List<PlayerSnapshot> SnapshotCache;
	private static DateTime SnapshotCacheAt = DateTime.MinValue;
	private static readonly object SnapshotLock = new object();

	private const int SnapshotCacheSeconds = 30;

	private static List<PlayerSnapshot> LoadSnapshots()
	{
		lock (SnapshotLock)
		{
			if (SnapshotCache != null && (DateTime.UtcNow - SnapshotCacheAt).TotalSeconds < SnapshotCacheSeconds)
			{
				return SnapshotCache;
			}
			SnapshotCache = ReadSnapshots();
			SnapshotCacheAt = DateTime.UtcNow;
			return SnapshotCache;
		}
	}

	private static List<PlayerSnapshot> ReadSnapshots()
	{
		List<PlayerSnapshot> snapshots = new List<PlayerSnapshot>();
		foreach (string avatarJson in GameStateStore.ReadPlayerAvatars())
		{
			JObject save;
			try
			{
				save = JObject.Parse(avatarJson);
			}
			catch (Exception ex) when (ex is JsonException || ex is FileNotFoundException)
			{
				continue;
			}
			long playerId = save.Value<long?>("PlayerID") ?? 0;
			if (playerId <= 0)
			{
				continue;
			}
			int stageCount = save.Value<int?>("MegabaseCompletedStageCount") ?? 0;
			PlayerSnapshot snapshot = new PlayerSnapshot
			{
				PlayerID = playerId,
				PlayerName = save.Value<string>("PlayerName") ?? "",
				AvatarLevel = save.Value<int?>("Level") ?? 1,
				NumberOnePosCounter = save.Value<int?>("NumberOnePosCounter") ?? 0,
				VictoryPoint = save.Value<int?>("VictoryPoint") ?? 0,
				MegabaseScore = save.Value<int?>("MegabaseScore")
					?? Level.calculateMegabaseScore(stageCount, 0, 0)
			};
			Alliance alliance = AllianceManager.FindByMember(playerId);
			if (alliance != null)
			{
				snapshot.AllianceID = alliance.AllianceId;
				snapshot.AllianceName = alliance.AllianceName;
				snapshot.AllianceBadgeData = alliance.AllianceBadge;
			}
			snapshots.Add(snapshot);
		}
		return snapshots;
	}
}
