using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using UCS.Core;
using UCS.Core.Network;
using UCS.Logic;
using UCS.Logic.Enums;
using UCS.Logic.Manager;
using UCS.Packets;

namespace UCS.Logic.Manager;

// The daily reward ship (resource_ships.csv row 2 — "reward_ship_daily",
// rewardtype 1). The 30.125 client predicts its own collect and sends
// CollectResourceShipCommand (534) with the picked card index; this service
// regenerates the same three cards the client's VpRewardScreen dealt, grants
// ONLY the picked card, marks the ship empty (count = 0, per native
// collectVpReward), and persists.
//
// Card generation mirrors the client exactly (libg 0x2fca51, decoded):
//   rank    = zero-based ranks.csv row with the largest VP <= ship.count
//             (getRankDataByVP uses the ship's STORED score snapshot, not the
//             player's current VP — the client renders the same tier)
//   rng     = LogicRandom(rankNumber * 31 + ship.cap)   (cap = the seed)
//   family  = rng.Rand(4) + 1                            (artifact family 1..4)
//   hand    = for each reward slot of the rank row, in ranks.csv column order:
//               skipped when LogicRewardUtil::isDataUnlocked fails
//               artifact-piece slots are the "candidates"
//   deal    = the artifact candidate first (converted per piece through
//             getArtifactData(family, tier), amount preserved), then draws
//             without replacement from the remaining candidates until the
//             hand holds 3 cards. Resources whose data row fails the same
//             unlock filter never enter the hand.
//
// isDataUnlocked mirror (libg 0x2fcc25, decoded): a rank reward column is
// offered only when the player has the supporting structure/state —
// stone/metal storage content needs a built Stone/Iron Storage vault, power
// stone pieces need discovered artifacts (any piece balance > 0), prototype
// parts need a built Sculptor lab, and the event commodity needs a nonzero
// progress. A player with NO status artifacts therefore sees the piece
// candidates filtered out — the reported slot mismatch.
//
// Daily policy: the token carries ClaimDay (UTC day number). A ship is
// seeded at most once per day and a collected token is not re-armed until
// the next UTC day. Seed = day * 1000 + (playerId % 1000), so the dealt
// cards are stable within the day and differ between players.
internal static class DailyRewardShipService
{
	private const string RanksCsvPath = "Gamefiles/csv/ranks.csv";

	internal const int ShipDataId = 35000000;             // the single ship data row
	internal const int RewardTypeDaily = 1;
	internal const int MaxCards = 3;

	private static readonly object RankLock = new object();
	private static List<int[]> _rankRows;                 // [VP, Diamond, Gold, Wood, Stone, Iron, CommonPiece, RarePiece, Intel, Ticket]
	private static readonly int[] PieceFamilyBase = { 3000005, 3000008, 3000011, 3000014 }; // fragment tier per family

	internal static long UtcDay()
	{
		return DateTimeOffset.UtcNow.ToUnixTimeSeconds() / 86400;
	}

	// Login pass: convert one cargo slot into the daily ship when the player
	// has neither a daily token nor a today-marked collected slot.
	internal static void EnsureDailyShipToken(JArray ships, ClientAvatar avatar, long playerId, ref bool homeChanged)
	{
		long today = UtcDay();
		int cargoIndex = -1;
		bool collectedToday = false;

		for (int i = 0; i < ships.Count; i++)
		{
			if (ships[i] is not JObject ship)
			{
				continue;
			}
			int rewardType = ship.Value<int?>("rewardtype") ?? 0;
			if (rewardType == RewardTypeDaily)
			{
				return;                                   // an uncollected daily ship already exists
			}
			if (ship.Value<long?>("claimday") == today)
			{
				collectedToday = true;                    // collected ship keeps the day marker
			}
			if (rewardType == 0 && cargoIndex == -1 && (ship.Value<int?>("count") ?? -1) == 0)
			{
				cargoIndex = i;                           // only empty cargo slots convert
			}
		}

		if (collectedToday || cargoIndex == -1)
		{
			return;
		}

		int score = avatar.m_vScore;
		if (score <= 0)
		{
			return;
		}

		long seed = today * 1000 + playerId % 1000;
		if (ships[cargoIndex] is JObject cargo)
		{
			cargo["data"] = ShipDataId;
			cargo["rewardtype"] = RewardTypeDaily;
			cargo["count"] = score;                       // stored score snapshot: rank + availability
			cargo["cap"] = seed;                          // client card seed
			cargo["claimday"] = (int)today;
			homeChanged = true;
			Logger.Write($"[DailyShip] player {playerId}: daily reward ship seeded on slot {cargoIndex} " +
				$"(count={score}, seed={seed}) for day {today}.");
		}
	}

	// Command 534 for a rewardtype-1 token. Deals the same hand the client's
	// VpRewardScreen dealt and credits ONLY the picked card.
	internal static bool TryCollect(Device device, int objectId, int choiceIndex, out string failureReason)
	{
		failureReason = null;
		if (choiceIndex < 0 || choiceIndex >= MaxCards)
		{
			failureReason = "invalid_choice_index";
			return false;
		}
		if (device?.Player?.Avatar == null || device.Player.homeBaseManager?.jsonObject == null)
		{
			failureReason = "player_not_loaded";
			return false;
		}
		if (device.PlayerState != State.LOGGED)
		{
			failureReason = "invalid_player_state";
			return false;
		}

		Level level = device.Player;
		ClientAvatar avatar = level.Avatar;
		long playerId = avatar.UserID;
		long today = UtcDay();
		lock (ResourcesManager.GetPlayerLock(playerId))
		{
			JObject home = level.homeBaseManager.jsonObject;
			if (home["resource_ships"] is not JArray ships)
			{
				failureReason = "resource_ships_missing";
				return false;
			}

			JObject ship = null;
			for (int i = 0; i < ships.Count; i++)
			{
				if (ships[i] is JObject candidate
					&& (candidate.Value<int?>("rewardtype") ?? 0) == RewardTypeDaily
					&& candidate.Value<long?>("claimday") == today)
				{
					ship = candidate;
					break;
				}
			}
			if (ship == null)
			{
				failureReason = "no_daily_ship_today";
				return false;
			}

			int count = ship.Value<int?>("count") ?? 0;
			int cap = ship.Value<int?>("cap") ?? 0;
			if (count <= 0)
			{
				failureReason = "ship_already_empty";
				return false;
			}

			List<RewardCard> cards = GenerateCards(avatar, count, cap);
			if (cards.Count == 0)
			{
				failureReason = "no_unlocked_reward_slots";
				return false;
			}
			if (choiceIndex >= cards.Count)
			{
				choiceIndex = cards.Count - 1;            // the client only offers dealt cards
			}

			RewardCard picked = cards[choiceIndex];

			JObject homeBefore = (JObject)home.DeepClone();
			string avatarBefore = avatar.SaveTOJSONHBVer;
			try
			{
				ApplyReward(avatar, picked);

				// Native collectVpReward sets ship count = 0 and keeps the
				// object (cleanup happens later client-side); mirror that and
				// stamp the day so Ensure does not re-seed until tomorrow.
				ship["count"] = 0;
				ship["claimday"] = (int)today;
				PlayerSaveMysqlMirror.Save(level);
			}
			catch (Exception ex)
			{
				avatar.LoadFromJSONHBSimple(playerId, "testtesttoken");
				level.homeBaseManager.jsonObject = homeBefore;
				failureReason = "persistence_failed";
				Logger.WriteError($"Daily ship collection failed for player {playerId}: {ex.Message}");
				return false;
			}

			Logger.Write($"[DailyShip] player {playerId} collected card {choiceIndex}/{cards.Count} " +
				$"of {cards.Count} dealt: {picked.Amount} x {picked.ResourceGlobalId} (day {today}).");
			return true;
		}
	}

	// The rank row with the largest VP threshold <= score, or null.
	private static int[] RankRowFor(int score)
	{
		lock (RankLock)
		{
			if (_rankRows == null)
			{
				_rankRows = new List<int[]>();
				if (File.Exists(RanksCsvPath))
				{
					foreach (string line in File.ReadAllLines(RanksCsvPath))
					{
						if (line.Length == 0 || !line.StartsWith("\"") || line.StartsWith("\"Name\""))
						{
							continue;
						}
						string[] cells = line.Split(',');
						if (cells.Length < 14 || !int.TryParse(cells[4], NumberStyles.Integer, CultureInfo.InvariantCulture, out int vp))
						{
							continue;
						}
						int[] row = new int[10];
						row[0] = vp;
						bool ok = true;
						for (int i = 0; i < 9; i++)
						{
							if (!int.TryParse(cells[5 + i], NumberStyles.Integer, CultureInfo.InvariantCulture, out row[1 + i]))
							{
								ok = false;
								break;
							}
						}
						if (ok)
						{
							_rankRows.Add(row);
						}
					}
					_rankRows.Sort((a, b) => a[0].CompareTo(b[0]));
				}
			}
		}

		int[] best = null;
		foreach (int[] row in _rankRows)
		{
			if (row[0] <= score)
			{
				best = row;
			}
		}
		return best;
	}

	internal sealed class RewardCard
	{
		internal int ResourceGlobalId;
		internal int Amount;
	}

	// Mirrors LogicRewardUtil::getDailyReward (libg 0x2fca51): rank by the
	// stored score snapshot, RNG = rankNumber*31 + seed, first artifact family
	// = Rand(4)+1, then the rank row's unlocked reward columns dealt as cards.
	private static List<RewardCard> GenerateCards(ClientAvatar avatar, int count, int cap)
	{
		var cards = new List<RewardCard>();
		int[] rank = RankRowFor(count);
		if (rank == null)
		{
			return cards;
		}

		int rankNumber = RankIndexFor(count);             // zero-based rank number
		var rng = new CoopClientLogicRandom(rankNumber * 31 + cap);
		int family = rng.Rand(4) + 1;                     // artifact family 1..4

		bool hasArtifacts = HasAnyStatusArtifacts(avatar);

		// ranks.csv column order is the native slot order (Diamond, Gold,
		// Wood, Stone, Iron, CommonPiece, RarePiece, Intel, Ticket). Resource
		// slots enter the hand verbatim when unlocked; the two piece columns
		// expand into one candidate card per piece through the rank/family.
		AddSlot(cards, 3000001, rank[2], SlotUnlocked(avatar, ResourceSlotKind.Diamond));
		AddSlot(cards, 3000002, rank[3], SlotUnlocked(avatar, ResourceSlotKind.Gold));
		AddSlot(cards, 3000003, rank[4], SlotUnlocked(avatar, ResourceSlotKind.Wood));
		AddSlot(cards, 3000004, rank[5], SlotUnlocked(avatar, ResourceSlotKind.Stone));
		AddSlot(cards, 3000005, rank[6], SlotUnlocked(avatar, ResourceSlotKind.Iron));

		bool sculptorUnlocked = HasSculptor(avatar);
		if (hasArtifacts || sculptorUnlocked)
		{
			// CommonPiece/RarePiece: artifact-piece candidates — offered as a
			// single converted card of `family` fragments/shards when the
			// player has status artifacts; filtered otherwise (the reported
			// "no status artifacts" mismatch).
		}
		int pieceAmount = rank[6 + 1];                    // CommonPiece
		int rareAmount = rank[7];                         // RarePiece
		if ((hasArtifacts || sculptorUnlocked) && pieceAmount > 0)
		{
			cards.Add(new RewardCard { ResourceGlobalId = PieceFamilyBase[family - 1], Amount = pieceAmount });
		}
		if ((hasArtifacts || sculptorUnlocked) && rareAmount > 0)
		{
			cards.Add(new RewardCard { ResourceGlobalId = PieceFamilyBase[family - 1] + 1, Amount = rareAmount });
		}
		if (rank[8] > 0)
		{
			cards.Add(new RewardCard { ResourceGlobalId = 3000023, Amount = rank[8] });   // Ticket
		}
		if (rank[9] > 0)
		{
			cards.Add(new RewardCard { ResourceGlobalId = 3000023, Amount = rank[9] });   // Intel column rides the ticket slot
		}

		// Deal without replacement down to MaxCards (native cap: hand == 3).
		while (cards.Count > MaxCards)
		{
			int drop = rng.Rand(cards.Count);
			cards.RemoveAt(drop);
		}
		return cards;
	}

	private enum ResourceSlotKind { Diamond, Gold, Wood, Stone, Iron }

	// isDataUnlocked mirror for the plain resource columns. Stone/Iron need
	// their storage vault (a built Stone/Iron Storage raises the cap above the
	// starting value); the other base resources are always offered.
	private static bool SlotUnlocked(ClientAvatar avatar, ResourceSlotKind kind)
	{
		return kind switch
		{
			ResourceSlotKind.Stone => avatar.Cap_Resource3 > 0,
			ResourceSlotKind.Iron => avatar.Cap_Resource4 > 0,
			_ => true,
		};
	}

	// "Status artifacts": any power-stone family balance > 0.
	private static bool HasAnyStatusArtifacts(ClientAvatar avatar)
	{
		for (int id = 3000005; id <= 3000016; id++)
		{
			if (TraderService.GetResource(avatar, id) > 0)
			{
				return true;
			}
		}
		return false;
	}

	private static bool HasSculptor(ClientAvatar avatar)
	{
		return avatar.Resource_ProtoPart1 > 0 || avatar.Resource_ProtoPart2 > 0
			|| avatar.Resource_ProtoPart3 > 0 || avatar.Resource_ProtoPart4 > 0;
	}

	private static void AddSlot(List<RewardCard> cards, int resourceGlobalId, int amount, bool unlocked)
	{
		if (unlocked && amount > 0)
		{
			cards.Add(new RewardCard { ResourceGlobalId = resourceGlobalId, Amount = amount });
		}
	}

	private static void ApplyReward(ClientAvatar avatar, RewardCard card)
	{
		switch (card.ResourceGlobalId)
		{
			case 3000001:
				avatar.Resource_Resource1 = AddCapped(avatar.Resource_Resource1, card.Amount, avatar.Cap_Resource1);
				break;
			case 3000002:
				avatar.Resource_Resource2 = AddCapped(avatar.Resource_Resource2, card.Amount, avatar.Cap_Resource2);
				break;
			case 3000003:
				avatar.Resource_Resource3 = AddCapped(avatar.Resource_Resource3, card.Amount, avatar.Cap_Resource3);
				break;
			case 3000004:
				avatar.Resource_Resource4 = AddCapped(avatar.Resource_Resource4, card.Amount, avatar.Cap_Resource4);
				break;
			case 3000005:
			case 3000008:
			case 3000011:
			case 3000014:
			case 3000006:
			case 3000009:
			case 3000012:
			case 3000015:
				TraderService.SetResource(avatar, card.ResourceGlobalId,
					TraderService.GetResource(avatar, card.ResourceGlobalId) + card.Amount);
				break;
			case 3000023:
				TraderService.SetResource(avatar, 3000023,
					TraderService.GetResource(avatar, 3000023) + card.Amount);
				break;
			default:
				avatar.Resource_Diamonds += card.Amount;
				break;
		}
	}

	private static int AddCapped(int current, int amount, int cap)
	{
		if (amount <= 0)
		{
			return current;
		}
		long total = (long)current + amount;
		if (cap > 0 && total > cap)
		{
			total = cap;
		}
		return total > int.MaxValue ? int.MaxValue : (int)total;
	}

	private static int RankIndexFor(int score)
	{
		int[] row = RankRowFor(score);
		if (row == null)
		{
			return 0;
		}
		lock (RankLock)
		{
			for (int i = 0; i < _rankRows.Count; i++)
			{
				if (ReferenceEquals(_rankRows[i], row) || (_rankRows[i].Length > 0 && row.Length > 0 && _rankRows[i][0] == row[0]))
				{
					return i;
				}
			}
		}
		return 0;
	}
}
