using System;
using System.Collections.Generic;
using Newtonsoft.Json.Linq;
using Newtonsoft.Json;
using UCS.Database;
using UCS.Core;

namespace UCS.Logic.Manager;

// Per-player PvP placements on the archipelago: every tile whose regions.csv
// node this server re-encodes as a live enemy player base, and the real saved
// avatar that owns it. Persisted in MongoDB under Saves/pvp_targets.json
//   {"players":{"<uid>":{"tile":512,"tiles":{"512":{"opponent":100003,"destroyed":false},
//                                               "4352":{"opponent":100005,"destroyed":false}}}}}
// because the login blob rebuilds the whole map from regions.csv on every login —
// anything not stored here reverts to the csv face (the try_23 rematch replacement
// had exactly that problem mid-session only).
//
// "tile" is the PRIMARY placement — the designated npc_base island seeded on
// first login (see DefaultTile); "tiles" holds every placement, keyed by tile:
// the primary one plus one entry per explored player_base/player_outpost node
// (regions r11/r13/r17… are full of them; the client's own getNpcForPlayer can
// never bind those nodes — their "layout/playerbase.level" family has no
// IsOutpost rows, so the server alone decides who lives there). Saves from the
// single-tile era ({"tile":512,"opponent":…,"destroyed":…}) migrate on load.
//
// Life cycle per tile: seeded (EnsurePlayer for the primary, EnsureTile for
// player-tile nodes when the region is explored or first encoded) → attacked
// (AttackTileMessage resolves the owner and serves their saved base on the NPC
// battle wire; the confirmed 14101 victory destroys the tile) → the login blob
// encodes it with the -2 destroyed marker in LogicMapNode +0x44, which is what
// makes the client offer "Find new opponent" (598) — RematchMakePlayerCommand
// replaces that tile's opponent here, clearing the flag.
internal static class PvpTargetStore
{
	// Region r2 (ExplorationOrder 2) node 0 — the first base island in exploration
	// order, i.e. the nearest island with a base on it after the home region
	// (r0 is the home itself, r1 holds only treasure).
	internal const int DefaultTile = 512;

	// The single face every regions.csv player_base/player_outpost node carries:
	// player 100003 'ccc'. Live testing showed the client reveals these nodes
	// happily with ONE consistent owner (its local fallback even resolved to
	// 'ccc' on its own), while per-tile random owners read as unrelated names
	// on the map. The designated primary target (DefaultTile) keeps its own
	// random opponent.
	// RETIRED pin, kept only for the un-pin migration below: an earlier era
	// forced every regions.csv player_base/player_outpost node to one fixed
	// face, player 100003 'ccc'. Region player tiles now carry a random REAL
	// saved avatar each (see EnsureTile); UnpinFixedFaces re-rolls the rows
	// this pin still owns the first time the player logs in after that change.
	internal const long RegionTileOwner = 100003;

	// One-time un-pin, run from EnsurePlayer at login: every tile row still
	// owned by the retired fixed face is re-rolled to a fresh random real
	// avatar (preferring owners the player does not already have) and brought
	// back alive. Idempotent — the picker excludes the pin, so after one pass
	// no row carries it and later logins do nothing.
	private static bool UnpinFixedFaces(long playerId, JObject tiles)
	{
		HashSet<long> used = UsedOpponents(tiles);
		used.Add(RegionTileOwner); // the pin itself must not come back
		bool changed = false;
		foreach (JProperty property in tiles.Properties())
		{
			if (!(property.Value is JObject row) || (row.Value<long?>("opponent") ?? 0) != RegionTileOwner)
			{
				continue;
			}
			long opponent = PickOpponent(playerId, used);
			row["opponent"] = opponent;
			row["destroyed"] = false;
			used.Add(opponent);
			changed = true;
			Logger.Write($"[PvpTarget] player {playerId}: tile {property.Name} un-pinned from the retired fixed face " +
				$"{RegionTileOwner} -> random opponent {opponent} '{OpponentName(opponent)}' (alive).");
		}
		return changed;
	}

	// The owners this player already has on some tile — EnsureTile and the
	// un-pin migration pass it to PickOpponent so one archipelago never shows
	// the same rival twice while the pool allows it.
	private static HashSet<long> UsedOpponents(JObject tiles)
	{
		HashSet<long> used = new HashSet<long>();
		foreach (JProperty property in tiles.Properties())
		{
			long usedId = ((JObject)property.Value).Value<long?>("opponent") ?? 0;
			if (usedId > 0)
			{
				used.Add(usedId);
			}
		}
		return used;
	}


	// Storage: one MongoDB document per player (collection PvpTargets) instead of
	// the old global Saves/pvp_targets.json blob. The blob forced every placement
	// through ONE lock, a scan of every player and a rewrite of every player's
	// targets (O(players) per login). Now a placement locks only its own player
	// and writes only its own small document. The legacy blob is still read, once,
	// to migrate a player's entry the first time that player is touched.
	private sealed class Slot
	{
		internal readonly object Gate = new object();
		internal string Json;   // cached entry; null = no entry
		internal bool Loaded;
	}

	private static readonly System.Collections.Concurrent.ConcurrentDictionary<long, Slot> Slots =
		new System.Collections.Concurrent.ConcurrentDictionary<long, Slot>();

	private static Slot SlotOf(long playerId) => Slots.GetOrAdd(playerId, _ => new Slot());

	private static readonly object LegacyLock = new object();
	private static JObject _legacy;
	private static bool _legacyLoaded;

	private static readonly Random Rng = new Random();

	private static int RandomIndex(int count)
	{
		lock (Rng)
		{
			return Rng.Next(count);
		}
	}

	private static string Path => "Saves/pvp_targets.json";

	// Test hook: forget every in-process cache so the next call reads Mongo.
	internal static void ResetCachesForTests()
	{
		Slots.Clear();
		Profiles.Clear();
		lock (LegacyLock) { _legacy = null; _legacyLoaded = false; }
	}

	private static string LegacyEntryJson(long playerId)
	{
		lock (LegacyLock)
		{
			if (!_legacyLoaded)
			{
				_legacy = GameStateStore.TryReadAllText(Path, out string json) ? JObject.Parse(json) : null;
				_legacyLoaded = true;
			}
			return (_legacy?["players"]?[playerId.ToString()] as JObject)?.ToString(Formatting.None);
		}
	}

	// Caller holds SlotOf(playerId).Gate. Returns a private, mutable copy.
	private static JObject Entry(long playerId)
	{
		Slot slot = SlotOf(playerId);
		if (!slot.Loaded)
		{
			string json = GameStateStore.ReadPvpTarget(playerId);
			if (json == null)
			{
				json = LegacyEntryJson(playerId);
				if (json != null) GameStateStore.WritePvpTarget(playerId, json); // migrate once
			}
			slot.Json = json;
			slot.Loaded = true;
		}
		if (slot.Json == null)
		{
			return null;
		}
		JObject e = JObject.Parse(slot.Json);
		// Single-tile era migration: fold the old top-level placement into the
		// per-tile map the first time the entry is touched.
		if (e["tiles"] == null)
		{
			int tile = e.Value<int?>("tile") ?? -1;
			long opponent = e.Value<long?>("opponent") ?? 0;
			bool destroyed = e.Value<bool?>("destroyed") == true;
			e["tiles"] = tile >= 0 && opponent > 0
				? new JObject { [tile.ToString()] = TileEntry(opponent, destroyed) }
				: new JObject();
			e.Remove("opponent");
			e.Remove("destroyed");
		}
		return e;
	}

	// Caller holds the gate. Durable before it returns; a failure drops the cache
	// so the next read reflects what Mongo really has.
	private static void Save(long playerId, JObject entry)
	{
		Slot slot = SlotOf(playerId);
		string json = entry.ToString(Formatting.None);
		try
		{
			GameStateStore.WritePvpTarget(playerId, json);
			slot.Json = json;
			slot.Loaded = true;
		}
		catch
		{
			slot.Loaded = false;
			slot.Json = null;
			throw;
		}
	}

	private static JObject TileEntry(long opponent, bool destroyed)
	{
		return new JObject
		{
			["opponent"] = opponent,
			["destroyed"] = destroyed
		};
	}

	private static JObject TileRow(JObject entry, int tile)
	{
		return entry?["tiles"]?[tile.ToString()] as JObject;
	}

	// Makes sure the player has a target row, seeding the primary placement on
	// first login.
	public static void EnsurePlayer(long playerId)
	{
		if (playerId <= 0)
		{
			return;
		}
		lock (SlotOf(playerId).Gate)
		{
			JObject existing = Entry(playerId); // runs the single-tile migration for old saves
			if (existing != null)
			{
				if (existing["tiles"] is JObject tiles && UnpinFixedFaces(playerId, tiles))
				{
					Save(playerId, existing);
				}
				return;
			}
			long opponent = PickOpponent(playerId);
			JObject created = new JObject
			{
				["tile"] = DefaultTile,
				["tiles"] = new JObject { [DefaultTile.ToString()] = TileEntry(opponent, false) }
			};
			Save(playerId, created);
			Logger.Write($"[PvpTarget] player {playerId}: seeded tile {DefaultTile} with opponent {opponent} " +
				$"(the nearest attackable island; a real saved avatar).");
		}
	}

	// Makes sure the TILE has an owner and returns it: the placement for a
	// player_base/player_outpost node of an explored region, seeded lazily so
	// regions explored before this store existed (or whose seed was skipped)
	// still encode with a real owner on the next OwnHomeData.
	public static long EnsureTile(long playerId, int tile)
	{
		if (playerId <= 0 || tile < 0)
		{
			return 0;
		}
		lock (SlotOf(playerId).Gate)
		{
			EnsurePlayer(playerId);
			JObject e = Entry(playerId);
			JObject tiles = e["tiles"] as JObject;
			if (tiles?[tile.ToString()] is JObject row)
			{
				return row.Value<long?>("opponent") ?? 0;
			}
			// Prefer an owner this player does not already have on another
			// tile, so one archipelago never shows the same rival twice.
			long opponent = PickOpponent(playerId, UsedOpponents(tiles));
			tiles[tile.ToString()] = TileEntry(opponent, false);
			Save(playerId, e);
			Logger.Write($"[PvpTarget] player {playerId}: placed opponent {opponent} " +
				$"on tile {tile} (region {tile >> 8}, node {tile & 255}).");
			return opponent;
		}
	}

	public static int TileFor(long playerId)
	{
		lock (SlotOf(playerId).Gate)
		{
			return Entry(playerId)?.Value<int?>("tile") ?? -1;
		}
	}

	public static long OpponentFor(long playerId, int tile)
	{
		lock (SlotOf(playerId).Gate)
		{
			return TileRow(Entry(playerId), tile)?.Value<long?>("opponent") ?? 0;
		}
	}

	public static bool IsDestroyed(long playerId, int tile)
	{
		lock (SlotOf(playerId).Gate)
		{
			return TileRow(Entry(playerId), tile)?.Value<bool?>("destroyed") == true;
		}
	}

	// A confirmed victory over this player's tile destroys the base: the tile
	// keeps its owner but comes back with the -2 marker, which is what arms the
	// client's "Find new opponent" button after a relogin.
	public static void MarkDestroyed(long playerId, int tile)
	{
		lock (SlotOf(playerId).Gate)
		{
			JObject e = Entry(playerId);
			JObject row = TileRow(e, tile);
			if (row == null)
			{
				return;
			}
			row["destroyed"] = true;
			Save(playerId, e);
			Logger.Write($"[PvpTarget] player {playerId}: base of opponent {row.Value<long?>("opponent")} on tile " +
				$"{tile} destroyed; the tile offers Find-new-opponent from the next login on.");
		}
	}

	// The confirmed 14101 report names the beaten opponent, not the tile —
	// destroy every placement that opponent owned (normally just one).
	public static void MarkDestroyedWhereOpponent(long playerId, long opponentId)
	{
		lock (SlotOf(playerId).Gate)
		{
			JObject e = Entry(playerId);
			JObject tiles = e?["tiles"] as JObject;
			if (tiles == null)
			{
				return;
			}
			foreach (JProperty property in tiles.Properties())
			{
				JObject row = (JObject)property.Value;
				if ((row.Value<long?>("opponent") ?? 0) == opponentId && row.Value<bool?>("destroyed") != true)
				{
					row["destroyed"] = true;
					Logger.Write($"[PvpTarget] player {playerId}: base of opponent {opponentId} on tile " +
						$"{property.Name} destroyed; the tile offers Find-new-opponent from the next login on.");
				}
			}
			Save(playerId, e);
		}
	}

	// The Find-new-opponent loop: swap in another real saved avatar and bring the
	// base back alive, both mid-session (AddMapTileCommand) and on disk. The
	// primary "tile" pointer only rides along for a brand-new entry — replacing
	// a non-primary tile must not move it.
	public static void ReplaceOpponent(long playerId, int tile, long newOpponentId)
	{
		lock (SlotOf(playerId).Gate)
		{
			JObject e = Entry(playerId);
			if (e == null)
			{
				e = new JObject { ["tile"] = tile, ["tiles"] = new JObject() };
			}
			(e["tiles"] as JObject)[tile.ToString()] = TileEntry(newOpponentId, false);
			Save(playerId, e);
			Logger.Write($"[PvpTarget] player {playerId}: tile {tile} now belongs to opponent {newOpponentId} (alive).");
		}
	}

	// Retaliation: after a confirmed PvP raid, the victim must be able to
	// strike back. Places the ATTACKER on the victim's archipelago — over a
	// destroyed placement only (the primary tile first, then any explored
	// player tile), so a live untouched matchmaking target is never wiped.
	// Returns the chosen tile, or -1 when the victim's map had no destroyed
	// slot, the pair is invalid, or the attacker already sits there alive
	// (nothing to place). The victim picks the base up from the next login
	// blob; a connected victim additionally gets the same AddMapTileCommand
	// push the Find-new-opponent replacement uses.
	public static int PlaceRevengeTarget(long victimId, long attackerId)
	{
		return PlaceRevengeTarget(victimId, attackerId, false);
	}

	// allowLiveFallback: when the victim's map has no destroyed slot, replace
	// the PRIMARY target's opponent anyway instead of giving up. The retaliate
	// flow needs this - a victim whose every slot is a live, un-attacked target
	// (the usual case) otherwise gets NO defense log at all and can never
	// strike back. Same trade the Find-new-opponent replacement makes, just
	// with a specific player.
	public static int PlaceRevengeTarget(long victimId, long attackerId, bool allowLiveFallback)
	{
		if (victimId <= 0 || attackerId <= 0 || victimId == attackerId)
		{
			return -1;
		}
		lock (SlotOf(victimId).Gate)
		{
			EnsurePlayer(victimId);
			JObject e = Entry(victimId);
			JObject tiles = e?["tiles"] as JObject;
			if (tiles == null)
			{
				return -1;
			}
			foreach (JProperty property in tiles.Properties())
			{
				JObject row = (JObject)property.Value;
				if ((row.Value<long?>("opponent") ?? 0) == attackerId && row.Value<bool?>("destroyed") != true)
				{
					return int.Parse(property.Name);
				}
			}
			int primary = e.Value<int?>("tile") ?? DefaultTile;
			string chosen = null;
			if (tiles[primary.ToString()] is JObject prow && prow.Value<bool?>("destroyed") == true)
			{
				chosen = primary.ToString();
			}
			else
			{
				foreach (JProperty property in tiles.Properties())
				{
					if (((JObject)property.Value).Value<bool?>("destroyed") == true)
					{
						chosen = property.Name;
						break;
					}
				}
			}
			if (chosen == null && allowLiveFallback &&
				tiles[primary.ToString()] is JObject live &&
				(live.Value<long?>("opponent") ?? 0) != attackerId)
			{
				long displaced = live.Value<long?>("opponent") ?? 0;
				live["opponent"] = attackerId;
				live["destroyed"] = false;
				Save(victimId, e);
				Logger.Write($"[PvpTarget] player {victimId}: RETALIATE placement replaced the primary tile {primary}'s " +
					$"opponent {displaced} with attacker {attackerId} (no destroyed slot existed).");
				return primary;
			}
			if (chosen == null)
			{
				Logger.Write($"[PvpTarget] player {victimId}: no destroyed placement for the retaliate target " +
					$"{attackerId} (every slot is a live, un-attacked target).");
				return -1;
			}
			int tile = int.Parse(chosen);
			tiles[chosen] = TileEntry(attackerId, false);
			Save(victimId, e);
			Logger.Write($"[PvpTarget] player {victimId}: RETALIATE placement — tile {tile} (region {tile >> 8}, " +
				$"node {tile & 255}) now belongs to attacker {attackerId} (alive).");
			return tile;
		}
	}

	// A random REAL saved avatar other than the requester, mirroring
	// RematchMakePlayerCommand's picker. Ids below 100000 are system shells
	// ("Commander"); the requester's own id is the single-account mirror
	// fallback.
	public static long PickOpponent(long excludeId)
	{
		return PickOpponent(excludeId, null);
	}

	// Same picker, but skips ids the player already owns on another tile when
	// that still leaves a choice.
	public static long PickOpponent(long excludeId, HashSet<long> alreadyUsed)
	{
		// Use authoritative MongoDB avatar IDs, including accounts created
		// since startup; local legacy save files are not an opponent catalog.
		// The catalog is cached and sampled at random: no per-call scan.
		bool Eligible(long id) => id >= 100000 && id != excludeId && id != RegionTileOwner;
		Random random;
		lock (Rng) random = new Random(Rng.Next());
		long pick = GameStateStore.PickRandomPlayerId(
			id => Eligible(id) && (alreadyUsed == null || !alreadyUsed.Contains(id)), random);
		if (pick > 0)
		{
			return pick;
		}
		pick = GameStateStore.PickRandomPlayerId(Eligible, random);
		return pick > 0 ? pick : excludeId;
	}

	// Short-lived cache of what the map needs to show about an opponent. The
	// map reveal asks once per explored tile; each used to decode a whole
	// ~35 KB player document for two numbers and a name.
	private sealed class Profile { internal int Level = 1; internal int Vp; internal string Name; internal long Expires; }
	private static readonly System.Collections.Concurrent.ConcurrentDictionary<long, Profile> Profiles =
		new System.Collections.Concurrent.ConcurrentDictionary<long, Profile>();

	private static Profile ProfileOf(long opponentId)
	{
		long now = Environment.TickCount64;
		if (Profiles.TryGetValue(opponentId, out Profile cached) && cached.Expires > now)
		{
			return cached;
		}
		Profile fresh = new Profile { Expires = now + 10000 };
		try
		{
			if (GameStateStore.TryReadAvatarSummary(opponentId, out int level, out int vp, out string name))
			{
				fresh.Level = level; fresh.Vp = vp; fresh.Name = name;
			}
		}
		catch (JsonException)
		{
		}
		if (Profiles.Count > 20000) Profiles.Clear();
		Profiles[opponentId] = fresh;
		return fresh;
	}

	// The owner's level and victory points — the TileLevel/VictoryPoint fields of
	// the reveal's AddMapTileCommand.
	public static void OpponentProfile(long opponentId, out int level, out int victoryPoints)
	{
		Profile profile = ProfileOf(opponentId);
		level = profile.Level;
		victoryPoints = profile.Vp;
	}

	// The display name, without loading a full avatar.
	public static string OpponentName(long opponentId)
	{
		return ProfileOf(opponentId).Name ?? ("Player " + opponentId);
	}
}
