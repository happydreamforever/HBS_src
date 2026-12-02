using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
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
			entries.Add(new AvatarRankingEntryData
			{
				PlayerID = snapshot.PlayerID,
				PlayerName = snapshot.PlayerName,
				Order = i + 1,
				Score = megabase ? snapshot.MegabaseScore : snapshot.VictoryPoint,
				PreviousOrder = i + 1,
				Level = snapshot.AvatarLevel,
				NumberOnePosCounter = snapshot.NumberOnePosCounter,
				VisitPlayerID = snapshot.PlayerID,
				Region = "CN",
				AllianceID = snapshot.AllianceID,
				AllianceName = snapshot.AllianceName,
				AllianceBadgeData = snapshot.AllianceBadgeData
			});
		}
		return entries;
	}

	// Reads the ranking-relevant fields straight from Mongo player records (a full
	// ClientAvatar load drags the whole home base along, which the ranking
	// never needs). Alliance membership is reconciled against the alliance store
	// the same way LoadFromJSONHBSimple does, so kicked/renamed task forces
	// show up correctly.
	// Every ranking request used to re-read and re-parse EVERY avatar (1 s at 2k
	// players, ~10 s at 20k), concurrently per requester. One shared snapshot is
	// served instead: built once, refreshed in the background when older than
	// SnapshotTtlMs, so requests never wait on a rebuild after the first one.
	private const int SnapshotTtlMs = 20000;
	private static readonly object SnapshotLock = new object();
	private static List<PlayerSnapshot> _snapshots;
	private static long _snapshotsAt;
	private static int _snapshotRefreshing;

	private static List<PlayerSnapshot> LoadSnapshots()
	{
		List<PlayerSnapshot> current = Volatile.Read(ref _snapshots);
		if (current == null)
		{
			lock (SnapshotLock) // single flight: concurrent first requests share one build
			{
				if (_snapshots == null)
				{
					_snapshots = LoadSnapshotsUncached();
					_snapshotsAt = Environment.TickCount64;
				}
				return _snapshots;
			}
		}
		if (Environment.TickCount64 - Volatile.Read(ref _snapshotsAt) > SnapshotTtlMs
			&& Interlocked.Exchange(ref _snapshotRefreshing, 1) == 0)
		{
			System.Threading.Tasks.Task.Run(() =>
			{
				try
				{
					List<PlayerSnapshot> fresh = LoadSnapshotsUncached();
					Volatile.Write(ref _snapshots, fresh);
					Volatile.Write(ref _snapshotsAt, Environment.TickCount64);
				}
				catch (Exception) { /* keep serving the previous snapshot */ }
				finally { Volatile.Write(ref _snapshotRefreshing, 0); }
			});
		}
		return current;
	}

	private static List<PlayerSnapshot> LoadSnapshotsUncached()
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
