using System;
using System.Collections.Generic;
using Newtonsoft.Json.Linq;
using UCS.Core;
using UCS.Helpers.List;
using UCS.Logic;
using UCS.Logic.Enums;
using UCS.Logic.Manager;

namespace UCS.Packets.Messages.Server;

internal class OwnHomeDataMessage : Message
{
	private const long HammermanTestPlayerId = 100026L;

	private const int HeadquartersGlobalId = 1000000;

	private const int MinimumHammermanHeadquartersLevel = 14;

	private const int MinimumHammermanCommanderLevel = 37;

	private const int WeaponLabGlobalId = 1000066;

	private const int WeaponLabX = 4;

	private const int WeaponLabY = 18;

	private const int HeroBoatGlobalId = 1000102;

	// The Hero Boat's canonical tile, straight out of Gamefiles/level/starting_home.json.
	private const int HeroBoatX = 54;

	private const int HeroBoatY = 8;

	private const int ResourceShipGlobalId = 35000000;

	// LogicTraderManager::refresh spawns the buoy into slot 4 and the submarine into
	// slot 3, and LogicGameObjectManager::getResourceShip (0x2ded00) reads
	// begin[index] without checking the list size first, so a home needs at least
	// five slots before a visit may exist.
	private const int ResourceShipSlots = 5;

	public OwnHomeDataMessage(Device client)
		: base(client)
	{
		Identifier = 24101;
	}

	internal override void Encode()
	{
		EnsureHammermanTestPlayerEligibility();
		EnsureTraderEligibility();
		Device.Player.homeBaseManager.ProcessHomeBase();
		EnsureCoopRewardShip();
		// The client addresses resource ships by runtime allocation object id
		// (509000000 + index, LogicCollectResourceShipCommand::execute 0x2af6c2),
		// so rebuild only at this full-home snapshot boundary, from the final
		// array sent to the client. Scouting, removals, appends and save rollback
		// must not independently renumber an already-loaded home.
		CoopRewardShipService.RebuildSessionIndex(Device, Device.Player.homeBaseManager.jsonObject);
		Data.AddInt(0);
		Device.Player.Avatar.CalculateAvatarExp();
		Device.Player.Avatar.refreshBoatUnitDisplay();
		Device.Player.Avatar.refreshResourceCapacity();
		Device.Player.Avatar.refreshTrapLevel();
		List<byte> list = new List<byte>();
		list.AddLong(DateTime.UtcNow.Ticks);
		list.AddString(Device.Player.Avatar.Layout);
		list.AddCompressed(Device.Player.homeBaseManager.jsonObject.ToString());
		Data.AddRange(list);
		Data.AddRange(Device.Player.Avatar.Encode);
		Data.AddInt(-1);
		Data.AddInt(0);
		int clientUnixTime = ClientTimeManager.GetClientUnixTime(Device.Player.Avatar.UserID);
		PinSculptorClock(clientUnixTime);
		Data.AddInt(clientUnixTime);
		Data.AddInt(0);
		Data.AddInt(0);
		Data.AddString(null);
		Data.AddString(null);
		Device.PlayerState = State.LOGGED;
	}

	// The Trader state is a server command, and it has to arrive after the home and
	// the avatar: command 18 only tells the client when the visit is, while the visit
	// counters travel inside the avatar's commodity list (17000024..17000031).
	internal override void AfterSend()
	{
		TraderService.SendState(Device);
	}

	// The Trader world objects are resource ships, and LogicTraderManager::refresh
	// only spawns them when isHeroBoatReady() passes: the Hero Boat has to exist and
	// its building level has to be greater than 1 (level 2 is the repaired one).
	// Nothing else is needed to keep the Trader hidden, which is why a home without a
	// hero boat never showed a Trader at all.
	private void EnsureTraderEligibility()
	{
		JObject homeJson = Device.Player.homeBaseManager.jsonObject;
		if (homeJson == null)
		{
			return;
		}

		bool homeChanged = false;

		JArray buildings = homeJson["buildings"] as JArray;
		if (buildings == null)
		{
			buildings = new JArray();
			homeJson["buildings"] = buildings;
		}
		if (FindBuilding(buildings, HeroBoatGlobalId) == null)
		{
			buildings.Add(new JObject
			{
				{ "data", HeroBoatGlobalId },
				{ "lvl", 1 },
				{ "x", HeroBoatX },
				{ "y", HeroBoatY }
			});
			homeChanged = true;
			Logger.Write($"Trader: added the Hero Boat (level 2) at ({HeroBoatX},{HeroBoatY}) to player " +
				$"{Device.Player.Avatar.UserID}'s home; it is the gate LogicTraderManager::refresh checks before " +
				"it spawns the Trader.");
		}

		// A player who already owns a Hero Boat at level 0 has an unrepaired boat: the
		// Trader stays hidden there, exactly as it does in the real game.
		JArray ships = homeJson["resource_ships"] as JArray;
		if (ships == null)
		{
			ships = new JArray();
			homeJson["resource_ships"] = ships;
		}
		while (ships.Count < ResourceShipSlots)
		{
			ships.Add(CreateResourceShipSlot(ships.Count));
			homeChanged = true;
			Logger.Write($"Trader: added resource ship slot {ships.Count - 1} to player " +
				$"{Device.Player.Avatar.UserID}'s home (the Trader uses slots 3 and 4).");
		}

		// The daily reward ship: converts a cargo slot once per calendar day.
		DailyRewardShipService.EnsureDailyShipToken(ships, Device.Player.Avatar.UserID, ref homeChanged);

		if (homeChanged)
		{
			PlayerSaveMysqlMirror.Save(Device.Player);
		}
	}

	// The shapes mirror Gamefiles/level/empty.json: slots 0..2 are cargo ships and
	// slot 4 is the Trader buoy (reward type 4). Slot 3, which empty.json uses for a
	// cargo ship, holds the Trader submarine (reward type 3) here. Every slot starts
	// empty (count 0), so nothing is drawn until LogicTraderManager::refresh spawns the
	// object for the state the timestamps produce.
	private static JObject CreateResourceShipSlot(int index)
	{
		if (index == 4)
		{
			return new JObject
			{
				{ "data", ResourceShipGlobalId },
				{ "count", 0 },
				{ "cap", 0 },
				{ "rewardtype", 4 },
				{ "level", 0 },
				{ "coop", 0 },
				{ "x", 70 },
				{ "y", 17 }
			};
		}

		if (index == 3)
		{
			return new JObject
			{
				{ "data", ResourceShipGlobalId },
				{ "count", 0 },
				{ "cap", 0 },
				{ "rewardtype", 3 },
				{ "level", 0 },
				{ "coop", 0 },
				{ "x", 67 },
				{ "y", 12 }
			};
		}

		return new JObject
		{
			{ "data", ResourceShipGlobalId },
			{ "resource", 3000001 + index },
			{ "count", 0 },
			{ "cap", 0 },
			{ "rewardtype", 0 },
			{ "level", 0 },
			{ "coop", 0 },
			{ "x", 73 },
			{ "y", 42 + 4 * index }
		};
	}

	// The cooperation reward ship is a rewardtype=2 resource ship: the client
	// builds the three-card CoopRewardScreen entirely from the ship's own JSON
	// fields (LogicResourceShip::collect dispatches on +0xd4 == 2), so seeding
	// the token is all the server has to do for the ship to appear. Collecting
	// removes it; the next login seeds a fresh one for the test player.
	private void EnsureCoopRewardShip()
	{
		if (Device.Player.Avatar.UserID != HammermanTestPlayerId)
		{
			return;
		}

		JArray ships = Device.Player.homeBaseManager.jsonObject?["resource_ships"] as JArray;
		if (ships == null)
		{
			return;
		}
		foreach (JToken ship in ships)
		{
			if ((ship.Value<int?>("rewardtype") ?? 0) == 2)
			{
				return;
			}
		}

		CoopRewardShipService.AddAndPersist(Device.Player, new CoopRewardShipSpec(
			Score: 170,
			Seed: CoopRewardShipService.CreatePersistedSeed(),
			XpLevel: Device.Player.Avatar.AvatarLevel,
			CoopMultiplierPercent: 100));
		Logger.Write($"CoopReward: seeded a cooperation reward ship (score 170, multiplier 100%) " +
			$"for player {Device.Player.Avatar.UserID}.");
	}

	private void EnsureHammermanTestPlayerEligibility()
	{
		if (Device.Player.Avatar.UserID != HammermanTestPlayerId)
		{
			return;
		}

		JObject homeJson = Device.Player.homeBaseManager.jsonObject;
		if (homeJson == null)
		{
			return;
		}
		JArray buildings = homeJson?["buildings"] as JArray;
		if (buildings == null)
		{
			buildings = new JArray();
			homeJson["buildings"] = buildings;
		}

		bool homeChanged = false;
		JObject headquarters = FindBuilding(buildings, HeadquartersGlobalId);
		if (headquarters != null && headquarters.Value<int?>("lvl").GetValueOrDefault() < MinimumHammermanHeadquartersLevel)
		{
			headquarters["lvl"] = MinimumHammermanHeadquartersLevel;
			homeChanged = true;
		}

		JObject weaponLab = FindBuilding(buildings, WeaponLabGlobalId);
		if (weaponLab == null)
		{
			weaponLab = new JObject
			{
				{ "data", WeaponLabGlobalId },
				{ "lvl", 0 },
				{ "x", WeaponLabX },
				{ "y", WeaponLabY },
				{ "proto_prod", new JObject() }
			};
			buildings.Add(weaponLab);
			homeChanged = true;
		}
		else
		{
			if (weaponLab.Value<int?>("lvl").GetValueOrDefault() < 0)
			{
				weaponLab["lvl"] = 0;
				homeChanged = true;
			}
			// Commit 71cc650 injected this land building at (54,8), which is in
			// the landing-craft area. Repair that exact placement on next login.
			if (weaponLab.Value<int?>("x") == 54 && weaponLab.Value<int?>("y") == 8)
			{
				weaponLab["x"] = WeaponLabX;
				weaponLab["y"] = WeaponLabY;
				homeChanged = true;
			}
			if (weaponLab["proto_prod"] is not JObject)
			{
				weaponLab["proto_prod"] = new JObject();
				homeChanged = true;
			}
		}

		bool avatarChanged = false;
		if (Device.Player.Avatar.AvatarLevel < MinimumHammermanCommanderLevel)
		{
			Device.Player.Avatar.AvatarLevel = MinimumHammermanCommanderLevel;
			avatarChanged = true;
		}

		int previousHeadquartersLevel = Device.Player.Avatar.HQLevel;
		Device.Player.Avatar.refreshHQLevel();
		avatarChanged |= Device.Player.Avatar.HQLevel != previousHeadquartersLevel;
		Device.Player.Avatar.EnsurePlayerMapState();

		if (homeChanged || avatarChanged)
		{
			PlayerSaveMysqlMirror.Save(Device.Player);
			Logger.WriteDebug("Hammerman Strikes Back: persisted HQ 15, commander level 37, Weapon Lab level 1, and player map for player 100026.");
		}
	}

	// The client reloads its level from this 24101: subticks restart at 0, the
	// sculptor's timer restarts from the JSON "t" (load @0x301f69 ->
	// startTimer(t) => end = t * 60), and the level's startTime is the unix
	// time sent below. Pin both for SculptorRandom / 523.
	private void PinSculptorClock(int clientUnixTime)
	{
		Device.HomeClientUnixTime = clientUnixTime;
		JObject prod = SculptorRandom.FindProduction(Device.Player.homeBaseManager.jsonObject);
		int? remaining = prod?.Value<int?>("t");
		Device.SculptorTimerEndSubtick = remaining.HasValue ? remaining.Value * 60 : -1;
	}

	private static JObject FindBuilding(JArray buildings, int globalId)
	{
		for (int i = 0; i < buildings.Count; i++)
		{
			if (buildings[i].Value<int?>("data") == globalId)
			{
				return buildings[i] as JObject;
			}
		}
		return null;
	}
}
