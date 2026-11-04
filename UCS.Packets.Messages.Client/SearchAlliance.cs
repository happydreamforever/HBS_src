using System.Collections.Generic;
using System.Linq;
using UCS.Core;
using UCS.Core.Network;
using UCS.Helpers.Binary;
using UCS.Logic.Clan;
using UCS.Logic.Manager;
using UCS.Packets.Messages.Server;

namespace UCS.Packets.Messages.Client;

internal class SearchAlliance : Message
{
	internal string Name;

	public SearchAlliance(Device device, Reader reader)
		: base(device, reader)
	{
	}

	internal override void Decode()
	{
		Name = Reader.ReadString();
	}

	internal override void Process()
	{
		List<Alliance> alliances = AllianceManager.Search(Name);
		new AllianceListMessage(Device)
		{
			SearchTerm = Name ?? "",
			Alliances = alliances
		}.Send();

		// Native user search (ranking-screen Find): the libg.so cave sends this
		// same message with a player name when OK is pressed on High Scores.
		// When the query matches no alliance, treat it as a player-name search —
		// store the matches for this searcher so their next Local-tab request
		// (14404) renders them with a working Visit. The (empty) 24310 reply
		// above still goes out so the alliance panel stays consistent.
		if ((alliances == null || alliances.Count == 0) && !string.IsNullOrWhiteSpace(Name))
		{
			long searcherId = Device.Player?.Avatar?.UserID ?? 0L;
			List<AvatarRankingEntryData> matches = RankingListManager.SearchByName(Name, UserSearchStore.MaxResults);
			if (matches.Count > 0)
			{
				UserSearchStore.Store(searcherId, matches.Select((AvatarRankingEntryData m) => m.PlayerID).ToList());
				Logger.Write($"[UserSearch] alliance-search fallback: '{Name}' by player {searcherId} -> {matches.Count} player matches (stored; next 14404 serves them).");
			}
		}
	}
}
