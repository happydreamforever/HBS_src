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
using UCS.Packets;

namespace UCS.Logic.Manager;

// The daily reward ship (resource_ships.csv row 2, "reward_ship_daily",
// rewardtype 1). The 30.125 client predicts its own collect locally and sends
// CollectResourceShipCommand (534) with the picked card index; this service
// validates the ship token, grants the player's rank-tier daily bundle from
// Gamefiles/csv/ranks.csv (the same table the client's
// LogicRewardUtil::getDailyReward renders), consumes the token, and persists.
//
// Seeding: EnsureDailyShipToken converts one cargo slot into the daily ship
// once per calendar day (the token's Cap carries the day number as both the
// seed and the collected-day marker). The client removed the ship locally
// when it predicted the collect, so the ship re-appears at the next
// OwnHomeData only when a new day starts.
//
// v1 note: the client's VpRewardScreen previews its own
// getDailyReward(avatar, missionSeed, calendarMultiplier) cards; the exact
// client RNG sequence is not mirrored here, so the server grants the whole
// rank bundle on any picked card (never under-grants). Card-exact mirroring
// needs the client mission-seed RE.
internal static class DailyRewardShipService
{
	private const string RanksCsvPath = "Gamefiles/csv/ranks.csv";

	internal const int DailyShipDataId = 35000002;   // resource_ships.csv row 2 (reward_ship_daily)
	internal const int RewardTypeDaily = 1;
	internal const int CargoResourceBase = 3000001;  // cargo slots carry resource 3000001 + index

	private static readonly object RankLock = new object();
	private static List<int[]> _rankRows;            // [VP, Diamond, Gold, Wood, Stone, Iron, CommonPiece, RarePiece, Intel, Ticket]

	internal static long CurrentDay()
	{
		return DateTimeOffset.UtcNow.ToUnixTimeSeconds() / 86400;
	}

	// Login pass: convert one cargo slot into the daily reward ship when the
	// player has neither a daily token nor a cargo slot already marked with
	// today's day number (a previously collected ship keeps the marker).
	internal static void EnsureDailyShipToken(JArray ships, long playerId, ref bool homeChanged)
	{
		long today = CurrentDay();
		lock (RankLock)
		{
			int cargoIndex = -1;
			bool hasDaily = false;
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
					hasDaily = true;
					break;
				}
				if (rewardType == 0 && ship.Value<int?>("cap") == (int)today)
				{
					collectedToday = true;
				}
				if (rewardType == 0 && cargoIndex == -1)
				{
					cargoIndex = i;
				}
			}

			if (hasDaily || collectedToday || cargoIndex == -1)
			{
				return;
			}

			if (ships[cargoIndex] is JObject cargo)
			{
				cargo["data"] = DailyShipDataId;
				cargo["rewardtype"] = RewardTypeDaily;
				cargo["cap"] = (int)today;           // day marker + client card seed
				cargo["level"] = 0;
				cargo.Remove("resource");            // the daily ship carries no fixed resource
				homeChanged = true;
				Logger.Write($"[DailyShip] player {playerId}: daily reward ship seeded on slot {cargoIndex} " +
					$"for day {today}.");
			}
		}
	}

	// Command 534 for a rewardtype-1 token. Returns true when the claim was
	// granted; false leaves the token untouched (retryable).
	internal static bool TryCollect(Device device, int objectId, int choiceIndex, out string failureReason)
	{
		failureReason = null;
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
		long today = CurrentDay();
		lock (ResourcesManager.GetPlayerLock(playerId))
		{
			JObject home = level.homeBaseManager.jsonObject;
			if (home["resource_ships"] is not JArray ships)
			{
				failureReason = "resource_ships_missing";
				return false;
			}

			JObject ship = null;
			int slotIndex = -1;
			for (int i = 0; i < ships.Count; i++)
			{
				if (ships[i] is JObject candidate
					&& (candidate.Value<int?>("rewardtype") ?? 0) == RewardTypeDaily)
				{
					ship = candidate;
					slotIndex = i;
					break;
				}
			}
			if (ship == null)
			{
				failureReason = "no_daily_ship";
				return false;
			}
			if (ship.Value<int?>("cap") != (int)today)
			{
				// A stale token from an earlier day: re-seed it for today and
				// ask the client to refresh (next 24101 carries the new ship).
				ship["cap"] = (int)today;
				failureReason = "stale_daily_ship_reseeded";
				return false;
			}

			int[] bundle = RankBundleFor(avatar);
			if (bundle == null)
			{
				failureReason = "rank_table_unavailable";
				return false;
			}

			// bundle = [diamonds, gold, wood, stone, iron, commonPieces, rarePieces, intel, tickets]
			if (bundle[0] > 0)
			{
				avatar.Resource_Diamonds += bundle[0];
			}
			// resources 3000001..3000004 = gold, wood, stone, iron (resources.csv rows 1-4)
			for (int i = 0; i < 4; i++)
			{
				if (bundle[1 + i] > 0)
				{
					int id = 3000001 + i;
					TraderService.SetResource(avatar, id, TraderService.GetResource(avatar, id) + bundle[1 + i]);
				}
			}
			GrantArtifactPieces(avatar, bundle[5], bundle[6]);
			if (bundle[8] > 0)
			{
				int ticketId = 3000023;
				TraderService.SetResource(avatar, ticketId,
					TraderService.GetResource(avatar, ticketId) + bundle[8]);
			}
			if (bundle[7] > 0 && avatar.AllianceId != 0
				&& UCS.Logic.Clan.AllianceManager.Get(avatar.AllianceId)?.GetMember(avatar.UserID) != null)
			{
				UCS.Logic.Clan.AllianceManager.CollectIntel(avatar.AllianceId, avatar.UserID);
			}

			// Consume the ship: restore the cargo token marked with today's day
			// number, so the slot re-arms as a daily ship tomorrow.
			ship["data"] = 35000000;
			ship["rewardtype"] = 0;
			ship["resource"] = CargoResourceBase + slotIndex;
			ship["cap"] = (int)today;
			ship["level"] = 0;
			PlayerSaveMysqlMirror.Save(level);

			Logger.Write($"[DailyShip] player {playerId} collected the daily reward ship " +
				$"(choice {choiceIndex}): +{bundle[0]}💎 +{bundle[1]}💰 +{bundle[2]}🪵 +{bundle[3]}🪨 " +
				$"+{bundle[4]}⚙️ +{bundle[5]} common +{bundle[6]} rare pieces +{bundle[7]} intel " +
				$"+{bundle[8]} tickets; slot {slotIndex} re-arms tomorrow.");
			return true;
		}
	}

	// The ranks.csv row with the largest VP threshold <= the avatar's score.
	// Columns: Name, TID, IconSWF, IconExportName, VP, Diamond, Gold, Wood,
	// Stone, Iron, CommonPiece, RarePiece, Intel, Ticket.
	private static int[] RankBundleFor(ClientAvatar avatar)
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
						if (line.Length == 0 || !line.StartsWith("\""))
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
			if (row[0] <= avatar.m_vScore)
			{
				best = row;
			}
		}
		return best;
	}

	// Power-stone pieces: four families (life/ice/fire/dark), fragment tier for
	// common pieces, shard tier for rare ones. Family picked round-robin by a
	// per-call counter seeded from the piece count, so mixed families accrue.
	private static void GrantArtifactPieces(ClientAvatar avatar, int common, int rare)
	{
		for (int i = 0; i < common; i++)
		{
			int id = 3000005 + (i + avatar.m_vScore) % 4 * 3;
			TraderService.SetResource(avatar, id, TraderService.GetResource(avatar, id) + 1);
		}
		for (int i = 0; i < rare; i++)
		{
			int id = 3000006 + (i + avatar.m_vScore) % 4 * 3;
			TraderService.SetResource(avatar, id, TraderService.GetResource(avatar, id) + 1);
		}
	}
}
