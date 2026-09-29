using System;
using System.Collections.Generic;
using System.IO;
using Newtonsoft.Json.Linq;
using UCS.Core;
using UCS.Helpers.List;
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

	// Monday 2026-09-14 12:00:00 UTC. The installed client OBB runs
	// Hammerman Strikes Back for one day every Monday.
	private const int HammermanTestUnixTime = 1789387200;

	public OwnHomeDataMessage(Device client)
		: base(client)
	{
		Identifier = 24101;
	}

	internal override void Encode()
	{
		EnsureHammermanTestPlayerEligibility();
		Device.Player.homeBaseManager.ProcessHomeBase();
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
		Data.AddInt(GetClientUnixTime());
		Data.AddInt(0);
		Data.AddInt(0);
		Data.AddString(null);
		Data.AddString(null);
		Device.PlayerState = State.LOGGED;
	}

	private int GetClientUnixTime()
	{
		if (Device.Player.Avatar.UserID == HammermanTestPlayerId)
		{
			return HammermanTestUnixTime;
		}
		return checked((int)DateTimeOffset.UtcNow.ToUnixTimeSeconds());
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

		if (homeChanged)
		{
			Device.Player.homeBaseManager.SaveHomeBase();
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
			File.WriteAllText(Device.Player.Avatar.PPFilePath, Device.Player.Avatar.SaveTOJSONHBVer);
			Logger.WriteDebug("Hammerman Strikes Back: persisted HQ 15, commander level 37, Weapon Lab level 1, and player map for player 100026.");
		}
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
