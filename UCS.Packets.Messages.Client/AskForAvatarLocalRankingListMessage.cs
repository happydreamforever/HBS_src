using System.Collections.Generic;
using UCS.Core;
using UCS.Core.Network;
using UCS.Helpers.Binary;
using UCS.Packets.Messages.Server;

namespace UCS.Packets.Messages.Client;

// 14404 — local victory-point ranking (RankingMenu screen 1, the
// "Local-<cluster>" tab). Payload is the base encode: bool HasAvatarId,
// [long AvatarId].
internal class AskForAvatarLocalRankingListMessage : Message
{
	private bool HasAvatarId;

	private long AvatarId;

	public AskForAvatarLocalRankingListMessage(Device device, Reader reader)
		: base(device, reader)
	{
	}

	internal override void Decode()
	{
		HasAvatarId = Reader.ReadBoolean();
		if (HasAvatarId)
		{
			AvatarId = Reader.ReadInt64();
		}
	}

	internal override void Process()
	{
		Logger.WriteDebug($"HasAvatarId -> {HasAvatarId}");
		Logger.WriteDebug($"AvatarId     -> {AvatarId}");
		// User search (branch feat/user-search): a fresh /api/usersearch result
		// stored by UserSearchStore is served INSTEAD of the local VP list,
		// keeping RankingType = 0 so the Local tab renders the matches as normal
		// PlayerRankItems (working Visit, patched visit flow intact). This tab is
		// the only feedable one — the Global tab renders a real leaderboard and
		// the Friends tab renders client-locally without ever sending 14404
		// (live-verified 11/03). Without fresh results this stays the ordinary
		// local ranking.
		long searcher = Device.Player?.Avatar?.UserID ?? 0L;
		List<long> matches = UCS.Logic.Manager.UserSearchStore.Get(searcher);
		if (matches != null)
		{
			Logger.Write($"[UserSearch] serving {matches.Count} name-search matches on the Local tab for player {searcher}.");
			new AvatarRankingListMessage(Device)
			{
				RankingType = UCS.Logic.Manager.RankingListManager.RankingTypeVp,
				SearchResults = matches
			}.Send();
			return;
		}
		new AvatarRankingListMessage(Device)
		{
			RankingType = UCS.Logic.Manager.RankingListManager.RankingTypeVp
		}.Send();
	}
}
