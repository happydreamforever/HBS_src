using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using UCS.Core;
using UCS.Database;
using UCS.Logic;
using UCS.Logic.Enums;
using UCS.Packets;

namespace UCS.Logic.Manager;

internal enum CoopRewardCollectionStatus
{
	Collected,
	NotCoopShip,
	Rejected
}

/// <summary>
/// HBS adapter for rewardtype=2 ships. It keeps the client's load-time object ID
/// stable, regenerates the client-visible cards, applies the selected card, removes
/// the exact ship token, and persists home/avatar state.
/// </summary>
internal static class CoopRewardShipService
{
	internal const int ResourceShipDataId = 35000000;
	internal const int FirstResourceShipObjectId = 509000000;

	private static readonly ConditionalWeakTable<Device, ResourceShipSessionIndex> SessionIndexes = new();

	/// <summary>
	/// Call immediately before OwnHomeDataMessage serializes the home JSON. Object IDs
	/// are assigned by the client in resource_ships load order.
	/// </summary>
	internal static void RebuildSessionIndex(Device device, JObject home)
	{
		if (device == null || home == null)
		{
			return;
		}

		ResourceShipSessionIndex index = SessionIndexes.GetValue(
			device,
			static _ => new ResourceShipSessionIndex());
		index.ByObjectId.Clear();
		JArray ships = home["resource_ships"] as JArray;
		if (ships != null)
		{
			for (int loadIndex = 0; loadIndex < ships.Count; loadIndex++)
			{
				if (ships[loadIndex] is JObject ship)
				{
					index.ByObjectId[FirstResourceShipObjectId + loadIndex] = ship;
				}
			}
		}
		index.Initialized = true;
	}

    // Persist only IDs that were actually published, bound to their current
    // array positions. Recreating Device/JSON objects must not allocate a new
    // ID epoch or resurrect holes left by already-collected ships.
    internal static JObject CapturePersistentSessionIndex(Device device, JObject home)
    {
        if (device == null || !SessionIndexes.TryGetValue(device, out var index) || !index.Initialized) return null;
        var objects = new JObject();
        if (home?["resource_ships"] is JArray ships)
            foreach (var entry in index.ByObjectId)
                for (int position = 0; position < ships.Count; position++)
                    if (ReferenceEquals(ships[position], entry.Value))
                    {
                        objects[entry.Key.ToString(System.Globalization.CultureInfo.InvariantCulture)] = position;
                        break;
                    }
        return new JObject { ["initialized"] = true, ["objects"] = objects };
    }

    internal static void RestorePersistentSessionIndex(Device device, JObject home, JObject snapshot)
    {
        if (device == null || snapshot == null) return;
        if (snapshot.Value<bool>("initialized") != true || snapshot["objects"] is not JObject objects || objects.Count > 10000)
            throw new InvalidOperationException("Invalid native resource ship index snapshot");
        JArray ships = home?["resource_ships"] as JArray;
        if (ships == null && objects.Count != 0) throw new InvalidOperationException("Native resource ship snapshot has no home array");
        var restored = new Dictionary<int, JObject>();
        foreach (var property in objects.Properties())
        {
            if (!int.TryParse(property.Name, out int id) || id < FirstResourceShipObjectId || property.Value.Type != JTokenType.Integer)
                throw new InvalidOperationException("Invalid published native resource ship ID");
            int position = property.Value.Value<int>();
            if (position < 0 || ships == null || position >= ships.Count || ships[position] is not JObject ship)
                throw new InvalidOperationException("Native resource ship snapshot position is invalid");
            restored[id] = ship;
        }
        var index = SessionIndexes.GetValue(device, static _ => new ResourceShipSessionIndex());
        index.ByObjectId.Clear();
        foreach (var entry in restored) index.ByObjectId[entry.Key] = entry.Value;
        index.Initialized = true;
    }

	// Resolve only IDs published for this device's loaded home. Never infer a
	// runtime ID from the current (possibly compacted) JSON array during a claim.
	internal static bool TryResolveSessionShip(Device device, JObject home, int objectId, out JObject ship)
	{
		ship = null;
		return device != null && SessionIndexes.TryGetValue(device, out var index) && index.Initialized
			&& index.ByObjectId.TryGetValue(objectId, out ship)
			&& ship.Parent == home?["resource_ships"];
	}

	// A failed save restores a deep-cloned home. Rebind existing IDs to the
	// corresponding clone tokens BEFORE the original array is mutated, retaining
	// holes left by earlier collections. Do not allocate IDs to unpublished ships.
	internal static Dictionary<int, JObject> CaptureRollbackIndex(Device device, JObject home, JObject clone)
	{
		var result = new Dictionary<int, JObject>();
		if (device == null || !SessionIndexes.TryGetValue(device, out var index)) return result;
		if (home?["resource_ships"] is not JArray ships || clone?["resource_ships"] is not JArray copies) return result;
		foreach (var entry in index.ByObjectId)
			for (int i = 0; i < ships.Count; i++)
				if (ReferenceEquals(ships[i], entry.Value) && copies[i] is JObject copy)
				{
					result[entry.Key] = copy;
					break;
				}
		return result;
	}

	internal static void RestoreSessionIndex(Device device, Dictionary<int, JObject> restored)
	{
		if (device == null || !SessionIndexes.TryGetValue(device, out var index)) return;
		index.ByObjectId.Clear();
		foreach (var entry in restored) index.ByObjectId[entry.Key] = entry.Value;
	}

	/// <summary>
	/// Returns NotCoopShip so an existing command handler can continue into its
	/// already-working daily/cargo branch.
	/// </summary>
	internal static CoopRewardCollectionStatus TryCollect(
		Device device,
		int resourceShipObjectId,
		int choiceIndex,
		out string failureReason)
	{
		failureReason = null;
		if (device?.Player?.Avatar == null || device.Player.homeBaseManager?.jsonObject == null)
		{
			failureReason = "player_not_loaded";
			return CoopRewardCollectionStatus.Rejected;
		}
		if (device.PlayerState != State.LOGGED)
		{
			failureReason = "invalid_player_state";
			return CoopRewardCollectionStatus.Rejected;
		}
		if (choiceIndex < 0 || choiceIndex > 2)
		{
			failureReason = "invalid_choice_index";
			return CoopRewardCollectionStatus.Rejected;
		}

		Level level = device.Player;
		ClientAvatar avatar = level.Avatar;
		long playerId = avatar.UserID;
		lock (ResourcesManager.GetPlayerLock(playerId))
		{
			JObject home = level.homeBaseManager.jsonObject;
			JArray ships = home["resource_ships"] as JArray;
			if (ships == null)
			{
				failureReason = "resource_ships_missing";
				return CoopRewardCollectionStatus.Rejected;
			}

			if (!TryResolveSessionShip(device, home, resourceShipObjectId, out JObject ship))
			{
				failureReason = "unknown_or_already_collected_ship";
				return CoopRewardCollectionStatus.Rejected;
			}

			if ((ship.Value<int?>("rewardtype") ?? 0) != 2)
			{
				return CoopRewardCollectionStatus.NotCoopShip;
			}
			if ((ship.Value<int?>("data") ?? 0) != ResourceShipDataId)
			{
				failureReason = "wrong_ship_data";
				return CoopRewardCollectionStatus.Rejected;
			}

			JToken resource = ship["resource"];
			if (resource != null && resource.Type != JTokenType.Null)
			{
				failureReason = "coop_ship_must_not_have_resource";
				return CoopRewardCollectionStatus.Rejected;
			}

			int score = ship.Value<int?>("count") ?? 0;
			int seed = ship.Value<int?>("cap") ?? 0;
			int coopMultiplier = ship.Value<int?>("coop") ?? 0;
			if (score < 1)
			{
				failureReason = "empty_ship";
				return CoopRewardCollectionStatus.Rejected;
			}
			if (coopMultiplier < 1)
			{
				failureReason = "invalid_coop_multiplier";
				return CoopRewardCollectionStatus.Rejected;
			}

			// These are capacities, not current stored resource counts.
			avatar.refreshResourceCapacity();
			List<string> trace = new();
			CoopRewardResult generated = ClientCoopRewardCalculator.Create(
				score,
				seed,
				coopMultiplier,
				new CoopRewardUnlocks(avatar.Cap_Resource3, avatar.Cap_Resource4),
				ResolveClosestNpcLoot(ship.Value<int?>("level") ?? 0),
				CoopRewardParameters.Version30125,
				trace);
			CoopRewardCard selected = generated.Cards[choiceIndex];
			if (selected.Amount < 1)
			{
				failureReason = "generated_nonpositive_reward";
				return CoopRewardCollectionStatus.Rejected;
			}

			JObject homeBefore = (JObject)home.DeepClone();
			var rollbackIndex = CaptureRollbackIndex(device, home, homeBefore);
			AvatarResourceSnapshot avatarBefore = new(avatar);
			try
			{
				ApplyReward(avatar, selected);
				ship.Remove();
				PersistCurrentState(level);
				SessionIndexes.GetValue(device, static _ => new ResourceShipSessionIndex()).ByObjectId.Remove(resourceShipObjectId);
			}
			catch (Exception ex)
			{
				avatarBefore.Restore(avatar);
				level.homeBaseManager.jsonObject = homeBefore;
				RestoreSessionIndex(device, rollbackIndex);
				failureReason = "persistence_failed";
				Logger.WriteError($"Coop reward collection failed for player {playerId}: {ex.Message}");
				throw;
			}

			Logger.Write(
				$"[CoopReward] player={playerId} ship={resourceShipObjectId} choice={choiceIndex} " +
				$"resource={ClientCoopRewardCalculator.ResourceName(selected.ResourceGlobalId)} " +
				$"amount={selected.Amount}");
			Logger.Write("[CoopReward] " + DescribeCards(playerId, resourceShipObjectId, score, seed, coopMultiplier, generated, trace));
			return CoopRewardCollectionStatus.Collected;
		}
	}

	/// <summary>
	/// Adds a valid co-op reward ship to a home. The operation-completion code must
	/// supply its chosen score, persisted seed, XP lookup level, and multiplier.
	/// Send OwnHomeDataMessage afterwards so the client loads the ship and the session
	/// object-ID map is rebuilt.
	/// </summary>
	internal static JObject AddAndPersist(Level level, CoopRewardShipSpec spec)
	{
		if (level?.Avatar == null || level.homeBaseManager?.jsonObject == null)
		{
			throw new ArgumentException("A loaded level is required.", nameof(level));
		}
		if (spec.Score < 1)
		{
			throw new ArgumentOutOfRangeException(nameof(spec), "Score must be positive.");
		}
		if (spec.CoopMultiplierPercent < 1)
		{
			throw new ArgumentOutOfRangeException(nameof(spec), "Co-op multiplier must be positive.");
		}

		lock (ResourcesManager.GetPlayerLock(level.Avatar.UserID))
		{
			JObject home = level.homeBaseManager.jsonObject;
			JObject homeBefore = (JObject)home.DeepClone();
			var rollbackIndex = CaptureRollbackIndex(level.Client, home, homeBefore);
			JArray ships = home["resource_ships"] as JArray;
			if (ships == null)
			{
				ships = new JArray();
				home["resource_ships"] = ships;
			}

			JObject ship = new()
			{
				{ "data", ResourceShipDataId },
				{ "count", spec.Score },
				{ "cap", spec.Seed },
				{ "rewardtype", 2 },
				{ "level", spec.XpLevel },
				{ "coop", spec.CoopMultiplierPercent },
				{ "x", spec.X },
				{ "y", spec.Y }
			};
			if (spec.AllianceId != 0)
			{
				ship["allianceId"] = spec.AllianceId;
			}
			if (spec.MissionId >= 0)
			{
				ship["missionId"] = spec.MissionId;
			}

			try
			{
				ships.Add(ship);
				PersistCurrentState(level);
			}
			catch
			{
				level.homeBaseManager.jsonObject = homeBefore;
				RestoreSessionIndex(level.Client, rollbackIndex);
				throw;
			}
			LogShipPreview(level, spec);
			// Keep IDs of the currently published home valid until the next full
			// home payload. The appended ship is not client-addressable yet.
			return ship;
		}
	}

	// The client regenerates the same three cards deterministically from the
	// ship token, so this preview is exactly what the device will display.
	private static void LogShipPreview(Level level, CoopRewardShipSpec spec)
	{
		try
		{
			ClientAvatar avatar = level.Avatar;
			avatar.refreshResourceCapacity();
			List<string> trace = new();
			CoopRewardResult preview = ClientCoopRewardCalculator.Create(
				spec.Score,
				spec.Seed,
				spec.CoopMultiplierPercent,
				new CoopRewardUnlocks(avatar.Cap_Resource3, avatar.Cap_Resource4),
				ResolveClosestNpcLoot(spec.XpLevel),
				CoopRewardParameters.Version30125,
				trace);
			Logger.Write("[CoopReward] preview " + DescribeCards(
				avatar.UserID, -1, spec.Score, spec.Seed, spec.CoopMultiplierPercent, preview, trace));
		}
		catch (Exception ex)
		{
			Logger.WriteError($"CoopReward preview log failed: {ex.Message}");
		}
	}

	private static string DescribeCards(
		long playerId,
		int resourceShipObjectId,
		int score,
		int seed,
		int coopMultiplier,
		CoopRewardResult generated,
		IReadOnlyList<string> trace)
	{
		System.Text.StringBuilder text = new();
		text.Append($"player={playerId}");
		if (resourceShipObjectId >= 0)
		{
			text.Append($" ship={resourceShipObjectId}");
		}
		text.Append($" score={score} seed={seed} coop={coopMultiplier}% cards:");
		for (int i = 0; i < generated.Cards.Count; i++)
		{
			CoopRewardCard card = generated.Cards[i];
			text.Append(i > 0 ? "," : " ").Append(
				$"[{i}] {ClientCoopRewardCalculator.ResourceName(card.ResourceGlobalId)} x{card.Amount}");
		}
		foreach (string line in trace)
		{
			text.AppendLine().Append("  ").Append(line);
		}
		return text.ToString();
	}

	internal static int CreatePersistedSeed()
	{
		// RandomNumberGenerator.GetInt32 is .NET Core only; net48 needs the
		// byte-fill route. A seed of 0 would degenerate the client's RNG (its
		// iterate() maps 0 to -1, but 0 is also "no cap" in the ship JSON), so
		// force at least 1.
		byte[] bytes = new byte[4];
		using (RandomNumberGenerator rng = RandomNumberGenerator.Create())
		{
			rng.GetBytes(bytes);
		}
		int seed = BitConverter.ToInt32(bytes, 0);
		if (seed < 0)
		{
			seed = unchecked(-seed);
		}
		return seed < 1 ? 1 : seed;
	}

	private static CoopNpcLoot ResolveClosestNpcLoot(int xpLevel)
	{
		// The Boom 30.125 npcs.csv pinned in this HBS/client pair has Loot=0 for
		// every real row. If that CSV changes, replace this with the same closest-
		// ExpLevel lookup and loot-resource expansion used by the new client data.
		_ = xpLevel;
		return CoopNpcLoot.Zero;
	}

	private static void ApplyReward(ClientAvatar avatar, CoopRewardCard reward)
	{
		switch (reward.ResourceGlobalId)
		{
			case ClientCoopRewardCalculator.Diamonds:
				avatar.Resource_Diamonds = AddUncapped(avatar.Resource_Diamonds, reward.Amount);
				break;
			case ClientCoopRewardCalculator.Gold:
				avatar.Resource_Resource1 = AddCapped(
					avatar.Resource_Resource1, avatar.Cap_Resource1, reward.Amount);
				break;
			case ClientCoopRewardCalculator.Wood:
				avatar.Resource_Resource2 = AddCapped(
					avatar.Resource_Resource2, avatar.Cap_Resource2, reward.Amount);
				break;
			case ClientCoopRewardCalculator.Stone:
				avatar.Resource_Resource3 = AddCapped(
					avatar.Resource_Resource3, avatar.Cap_Resource3, reward.Amount);
				break;
			case ClientCoopRewardCalculator.Iron:
				avatar.Resource_Resource4 = AddCapped(
					avatar.Resource_Resource4, avatar.Cap_Resource4, reward.Amount);
				break;
			default:
				throw new InvalidOperationException(
					$"Unsupported co-op reward resource {reward.ResourceGlobalId}.");
		}
	}

	private static int AddUncapped(int current, int amount)
	{
		return (int)Math.Min(int.MaxValue, Math.Max(0L, (long)current + amount));
	}

	private static int AddCapped(int current, int capacity, int amount)
	{
		if (capacity <= 0 || current >= capacity)
		{
			return current;
		}
		long result = Math.Max(0L, (long)current + amount);
		return (int)Math.Min(capacity, result);
	}

	private static void PersistCurrentState(Level level)
	{
		// Credit and ship removal commit together, so a failed save cannot
		// leave a collectible ship paired with an already-credited avatar.
		GameStateStore.WritePlayer(level.Avatar.UserID, level.Avatar.SaveTOJSONHBVer,
			level.homeBaseManager.jsonObject.ToString(Formatting.None));
	}

	private sealed class ResourceShipSessionIndex
	{
		internal bool Initialized;
		internal Dictionary<int, JObject> ByObjectId { get; } = new();
	}

	private readonly struct AvatarResourceSnapshot
	{
		private readonly int diamonds;
		private readonly int gold;
		private readonly int wood;
		private readonly int stone;
		private readonly int iron;

		internal AvatarResourceSnapshot(ClientAvatar avatar)
		{
			diamonds = avatar.Resource_Diamonds;
			gold = avatar.Resource_Resource1;
			wood = avatar.Resource_Resource2;
			stone = avatar.Resource_Resource3;
			iron = avatar.Resource_Resource4;
		}

		internal void Restore(ClientAvatar avatar)
		{
			avatar.Resource_Diamonds = diamonds;
			avatar.Resource_Resource1 = gold;
			avatar.Resource_Resource2 = wood;
			avatar.Resource_Resource3 = stone;
			avatar.Resource_Resource4 = iron;
		}
	}
}

internal readonly record struct CoopRewardShipSpec(
	int Score,
	int Seed,
	int XpLevel,
	int CoopMultiplierPercent,
	long AllianceId = 0,
	int MissionId = -1,
	int X = 73,
	int Y = 62);
