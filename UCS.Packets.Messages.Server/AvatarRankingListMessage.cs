using System;
using System.Collections.Generic;
using System.Linq;
using UCS.Core;
using UCS.Core.Network;
using UCS.Helpers.List;
using UCS.Logic.Manager;

namespace UCS.Packets.Messages.Server;

// Entry format verified against the 30.125 client (AvatarRankingEntry::decode
// @0x322bba on top of RankingEntry::decode @0x322fe0):
//   long PlayerID, string PlayerName, int Order, int Score, int PreviousOrder,
//   int ExpLevel, int NumberOnePosCounter, long VisitPlayerID, string Region,
//   bool HasAlliance, [long AllianceID, string AllianceName, int AllianceBadgeData],
//   ... repeated per entry, then int RankingType.
// The client routes the response to a ranking screen by RankingType
// (RankingMenu table @0x5b96d0): 1 global VP, 0 local VP, 4 global megabase,
// 3 local megabase, 2 task force megabase, 5 friends megabase.
internal class AvatarRankingListMessage : Message
{
	public int RankingType;

	public long AllianceId;

	public List<long> AvatarIds;

	// User search (branch feat/user-search): when set, the reply carries these
	// players INSTEAD of the RankingType selection (see BuildEntriesForIds).
	// RankingType stays at the caller's value so the client renders the rows on
	// the tab that asked — the hijacked Local tab keeps type 0.
	public List<long> SearchResults;

	public AvatarRankingListMessage(Device client)
		: base(client)
	{
		Identifier = 24403;
	}

	internal override void Encode()
	{
		List<AvatarRankingEntryData> entries;
		try
		{
			entries = SearchResults != null
				? RankingListManager.BuildEntriesForIds(SearchResults)
				: RankingListManager.BuildEntries(RankingType, AllianceId, AvatarIds);
		}
		catch (System.Exception ex)
		{
			Logger.WriteDebug("ExceptionTracer发现了异常！");
			Logger.WriteDebug("【异常类型】 " + ex.ToString());
			Logger.WriteDebug("【异常来源】 " + ex.Message);
			Logger.WriteDebug("【错误源】 " + ex.Source);
			Logger.WriteDebug("【堆栈信息】 " + ex.StackTrace);
			Logger.WriteDebug("异常报告完毕！");
			entries = new List<AvatarRankingEntryData>();
		}
		Data.AddInt(entries.Count);
		foreach (AvatarRankingEntryData entry in entries)
		{
			Data.AddLong(entry.PlayerID);
			Data.AddString(entry.PlayerName);
			Data.AddInt(entry.Order);
			Data.AddInt(entry.Score);
			Data.AddInt(entry.PreviousOrder);
			Data.AddInt(entry.Level);
			Data.AddInt(entry.NumberOnePosCounter);
			Data.AddLong(entry.VisitPlayerID);
			Data.AddString(entry.Region);
			Data.AddBool(entry.AllianceID != 0);
			if (entry.AllianceID != 0)
			{
				Data.AddLong(entry.AllianceID);
				Data.AddString(entry.AllianceName);
				Data.AddInt(entry.AllianceBadgeData);
			}
		}
		Data.AddInt(RankingType);
		// Wire-truth log for the High Scores hang diagnosis (count / RankingType /
		// first entries, so a misparse can be recognized in the log). The full
		// payload-hex line this used to also dump was removed on feat/user-search:
		// hexing a 100-entry payload cost ~28s of encode time on the game's
		// network thread (measured live 11/03 — tabs lagged half a minute behind
		// their taps), and the hang itself was already fixed by MaxEntries=100.
		Logger.Write($"[Rankings] 24403 encode: type={RankingType} entries={entries.Count} bytes={Data.Count} " +
			(SearchResults != null ? "(user-search results) " : "") +
			$"first={string.Join(" | ", entries.Take(3).Select(e => $"#{e.Order} {e.PlayerName}(id={e.PlayerID},vp={e.Score},lvl={e.Level},n1={e.NumberOnePosCounter})"))}");
	}
}
