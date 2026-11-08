using UCS.Core.Distribution.Native;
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


	private static readonly object Lock = new object();
	private static JObject _store;

	// One shared generator: a fresh Random() per call can land in the same
	// tick window (its seed has ~15 ms resolution on net48) and return the
	// SAME opponent for every tile of one login's un-pin migration.
	private static readonly Random Rng = new Random();

	private static int RandomIndex(int count)
	{
		lock (Rng)
		{
			return Rng.Next(count);
		}
	}

	private static string Path => "Saves/pvp_targets.json";

	private static JObject Store()
	{
		if (_store != null)
		{
			return _store;
		}
		_store = GameStateStore.TryReadAllText(Path, out string json)
			? JObject.Parse(json)
			: new JObject { ["players"] = new JObject() };
		return _store;
	}

	private static void Save()
	{
		try
		{
			GameStateStore.WriteAllText(Path, _store.ToString(Formatting.None));
		}
		catch
		{
			_store = null;
			throw;
		}
	}

	private static JObject Entry(long playerId)
	{
		JObject e = Store()["players"][playerId.ToString()] as JObject;
		// Single-tile era migration: fold the old top-level placement into the
		// per-tile map the first time the entry is touched.
		if (e != null && e["tiles"] == null)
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

	private static JObject TileEntry(long opponent, bool destroyed)
	{
		return new JObject
		{
			["opponent"] = opponent,
			["destroyed"] = destroyed
		};
	}

	private static JObject TileRow(long playerId, int tile)
	{
		JObject e = Entry(playerId);
		return e?["tiles"]?[tile.ToString()] as JObject;
	}

	// Makes sure the player has a target row, seeding the primary placement on
	// first login.
	public static void EnsurePlayer(long playerId)
	{
        if (NativeSharedRpc.IsRemote)
        {
            object[] remoteArguments = new object[] { playerId };
            NativeSharedRpc.Invoke("PvpTargetStore", "EnsurePlayer", remoteArguments);
            return;
        }

		if (playerId <= 0)
		{
			return;
		}
		lock (Lock)
		{
			JObject players = (JObject)Store()["players"];
			if (players[playerId.ToString()] != null)
			{
				JObject existing = Entry(playerId); // runs the single-tile migration for old saves
				if (existing?["tiles"] is JObject tiles && UnpinFixedFaces(playerId, tiles))
				{
					Save();
				}
				return;
			}
			long opponent = PickOpponent(playerId);
			players[playerId.ToString()] = new JObject
			{
				["tile"] = DefaultTile,
				["tiles"] = new JObject { [DefaultTile.ToString()] = TileEntry(opponent, false) }
			};
			Save();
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
        if (NativeSharedRpc.IsRemote)
        {
            object[] remoteArguments = new object[] { playerId, tile };
            long remoteResult = NativeSharedRpc.Invoke<long>("PvpTargetStore", "EnsureTile", remoteArguments);
            return remoteResult;
        }

		if (playerId <= 0 || tile < 0)
		{
			return 0;
		}
		lock (Lock)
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
			Save();
			Logger.Write($"[PvpTarget] player {playerId}: placed opponent {opponent} '{OpponentName(opponent)}' " +
				$"on tile {tile} (region {tile >> 8}, node {tile & 255}).");
			return opponent;
		}
	}

	public static int TileFor(long playerId)
	{
        if (NativeSharedRpc.IsRemote)
        {
            object[] remoteArguments = new object[] { playerId };
            int remoteResult = NativeSharedRpc.Invoke<int>("PvpTargetStore", "TileFor", remoteArguments);
            return remoteResult;
        }

		lock (Lock)
		{
			return Entry(playerId)?.Value<int?>("tile") ?? -1;
		}
	}

	public static long OpponentFor(long playerId, int tile)
	{
        if (NativeSharedRpc.IsRemote)
        {
            object[] remoteArguments = new object[] { playerId, tile };
            long remoteResult = NativeSharedRpc.Invoke<long>("PvpTargetStore", "OpponentFor", remoteArguments);
            return remoteResult;
        }

		lock (Lock)
		{
			return TileRow(playerId, tile)?.Value<long?>("opponent") ?? 0;
		}
	}

	public static bool IsDestroyed(long playerId, int tile)
	{
        if (NativeSharedRpc.IsRemote)
        {
            object[] remoteArguments = new object[] { playerId, tile };
            bool remoteResult = NativeSharedRpc.Invoke<bool>("PvpTargetStore", "IsDestroyed", remoteArguments);
            return remoteResult;
        }

		lock (Lock)
		{
			return TileRow(playerId, tile)?.Value<bool?>("destroyed") == true;
		}
	}

	// A confirmed victory over this player's tile destroys the base: the tile
	// keeps its owner but comes back with the -2 marker, which is what arms the
	// client's "Find new opponent" button after a relogin.
	public static void MarkDestroyed(long playerId, int tile)
	{
        if (NativeSharedRpc.IsRemote)
        {
            object[] remoteArguments = new object[] { playerId, tile };
            NativeSharedRpc.Invoke("PvpTargetStore", "MarkDestroyed", remoteArguments);
            return;
        }

		lock (Lock)
		{
			JObject row = TileRow(playerId, tile);
			if (row == null)
			{
				return;
			}
			row["destroyed"] = true;
			Save();
			Logger.Write($"[PvpTarget] player {playerId}: base of opponent {row.Value<long?>("opponent")} on tile " +
				$"{tile} destroyed; the tile offers Find-new-opponent from the next login on.");
		}
	}

	// The confirmed 14101 report names the beaten opponent, not the tile —
	// destroy every placement that opponent owned (normally just one).
	public static void MarkDestroyedWhereOpponent(long playerId, long opponentId)
	{
        if (NativeSharedRpc.IsRemote)
        {
            object[] remoteArguments = new object[] { playerId, opponentId };
            NativeSharedRpc.Invoke("PvpTargetStore", "MarkDestroyedWhereOpponent", remoteArguments);
            return;
        }

		lock (Lock)
		{
			JObject tiles = Entry(playerId)?["tiles"] as JObject;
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
			Save();
		}
	}

	// The Find-new-opponent loop: swap in another real saved avatar and bring the
	// base back alive, both mid-session (AddMapTileCommand) and on disk. The
	// primary "tile" pointer only rides along for a brand-new entry — replacing
	// a non-primary tile must not move it.
	public static void ReplaceOpponent(long playerId, int tile, long newOpponentId)
	{
        if (NativeSharedRpc.IsRemote)
        {
            object[] remoteArguments = new object[] { playerId, tile, newOpponentId };
            NativeSharedRpc.Invoke("PvpTargetStore", "ReplaceOpponent", remoteArguments);
            return;
        }

		lock (Lock)
		{
			JObject players = (JObject)Store()["players"];
			JObject e = Entry(playerId);
			if (e == null)
			{
				e = new JObject { ["tile"] = tile, ["tiles"] = new JObject() };
				players[playerId.ToString()] = e;
			}
			(e["tiles"] as JObject)[tile.ToString()] = TileEntry(newOpponentId, false);
			Save();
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
        if (NativeSharedRpc.IsRemote)
        {
            object[] remoteArguments = new object[] { victimId, attackerId };
            int remoteResult = NativeSharedRpc.Invoke<int>("PvpTargetStore", "PlaceRevengeTarget", remoteArguments);
            return remoteResult;
        }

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
        if (NativeSharedRpc.IsRemote)
        {
            object[] remoteArguments = new object[] { victimId, attackerId, allowLiveFallback };
            int remoteResult = NativeSharedRpc.Invoke<int>("PvpTargetStore", "PlaceRevengeTarget", remoteArguments);
            return remoteResult;
        }

		if (victimId <= 0 || attackerId <= 0 || victimId == attackerId)
		{
			return -1;
		}
		lock (Lock)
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
				Save();
				Logger.Write($"[PvpTarget] player {victimId}: RETALIATE placement replaced the primary tile {primary}'s " +
					$"opponent {displaced} with attacker {attackerId} '{OpponentName(attackerId)}' (no destroyed slot existed).");
				return primary;
			}
			if (chosen == null)
			{
				Logger.Write($"[PvpTarget] player {victimId}: no destroyed placement for the retaliate target " +
					$"{attackerId} '{OpponentName(attackerId)}' (every slot is a live, un-attacked target).");
				return -1;
			}
			int tile = int.Parse(chosen);
			tiles[chosen] = TileEntry(attackerId, false);
			Save();
			Logger.Write($"[PvpTarget] player {victimId}: RETALIATE placement — tile {tile} (region {tile >> 8}, " +
				$"node {tile & 255}) now belongs to attacker {attackerId} '{OpponentName(attackerId)}' (alive).");
			return tile;
		}
	}

	// A random REAL saved avatar other than the requester, mirroring
	// RematchMakePlayerCommand's picker. Ids below 100000 are system shells
	// ("Commander"); the requester's own id is the single-account mirror
	// fallback.
	public static long PickOpponent(long excludeId)
	{
        if (NativeSharedRpc.IsRemote)
        {
            object[] remoteArguments = new object[] { excludeId };
            long remoteResult = NativeSharedRpc.Invoke<long>("PvpTargetStore", "PickOpponent", remoteArguments);
            return remoteResult;
        }

		return PickOpponent(excludeId, null);
	}

	// Same picker, but skips ids the player already owns on another tile when
	// that still leaves a choice.
	public static long PickOpponent(long excludeId, HashSet<long> alreadyUsed)
	{
        if (NativeSharedRpc.IsRemote)
        {
            object[] remoteArguments = new object[] { excludeId, alreadyUsed };
            long remoteResult = NativeSharedRpc.Invoke<long>("PvpTargetStore", "PickOpponent", remoteArguments);
            return remoteResult;
        }

		List<long> candidates = new List<long>();
		List<long> fallback = new List<long>();
		foreach (long id in GameStateStore.GetPlayerIds())
		{
			// Use authoritative MongoDB avatar IDs, including accounts created
			// since startup; local legacy save files are not an opponent catalog.
			if (id >= 100000 && id != excludeId && id != RegionTileOwner)
			{
				fallback.Add(id);
				if (alreadyUsed == null || !alreadyUsed.Contains(id))
				{
					candidates.Add(id);
				}
			}
		}
		if (candidates.Count > 0)
		{
			return candidates[RandomIndex(candidates.Count)];
		}
		if (fallback.Count > 0)
		{
			return fallback[RandomIndex(fallback.Count)];
		}
		return excludeId;
	}

	// The owner's level and victory points straight out of the pp save — the
	// TileLevel/VictoryPoint fields of the reveal's AddMapTileCommand.
	public static void OpponentProfile(long opponentId, out int level, out int victoryPoints)
	{
        if (NativeSharedRpc.IsRemote)
        {
            object[] remoteArguments = new object[] { opponentId, null, null };
            NativeSharedRpc.Invoke("PvpTargetStore", "OpponentProfile", remoteArguments);
            level = NativeSharedRpc.Argument<int>(remoteArguments[1]);
            victoryPoints = NativeSharedRpc.Argument<int>(remoteArguments[2]);
            return;
        }

		level = 1;
		victoryPoints = 0;
		string file = $"Saves/pp/{opponentId}.json";
		if (!GameStateStore.TryReadAllText(file, out string data))
		{
			return;
		}
		try
		{
			JObject json = JObject.Parse(data);
			level = json.Value<int?>("Level") ?? 1;
			victoryPoints = json.Value<int?>("VictoryPoint") ?? 0;
		}
		catch (JsonException)
		{
		}
	}

	// The display name straight out of the pp save, without loading a full
	// avatar. The pp saves key the name "PlayerName"; "avatar_name" is the
	// older spelling some saves may still carry.
	public static string OpponentName(long opponentId)
	{
        if (NativeSharedRpc.IsRemote)
        {
            object[] remoteArguments = new object[] { opponentId };
            string remoteResult = NativeSharedRpc.Invoke<string>("PvpTargetStore", "OpponentName", remoteArguments);
            return remoteResult;
        }

		string file = $"Saves/pp/{opponentId}.json";
		if (!GameStateStore.TryReadAllText(file, out string data))
		{
			return "Player " + opponentId;
		}
		try
		{
			JObject json = JObject.Parse(data);
			return json.Value<string>("PlayerName")
				?? json.Value<string>("avatar_name")
				?? ("Player " + opponentId);
		}
		catch (JsonException)
		{
			return "Player " + opponentId;
		}
	}
}
