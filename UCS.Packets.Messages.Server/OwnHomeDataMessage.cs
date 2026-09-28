using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using Newtonsoft.Json.Linq;
using UCS.Core;
using UCS.Helpers.List;
using UCS.Files.CSV_Logic;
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
		long previousSaveStamp = Device.Player.homeBaseManager.jsonObject.Value<long?>("hbLastSave") ?? 0L;
		Device.Player.homeBaseManager.ProcessHomeBase();
		LogResSyncDiagnostics(previousSaveStamp);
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

	// [ResSync] diagnostics: one console line per 24101 with exactly the numbers the
	// client rebuilds its production timers from. Compare the line BEFORE a battle
	// with the one AFTER it: every res_time must drop by (roughly) the wall-clock
	// seconds between the two sends. If it does but the device still snaps back, the
	// device runs a stale client/apk; if it does not, the tick is not running in
	// this server build. Producers whose res_time field is missing are counted
	// separately — the client seeds those as EMPTY (libg 0x30b030: absent key ->
	// remaining = maxTime), so they must never be credited as full.
	private void LogResSyncDiagnostics(long previousSaveStamp)
	{
		ClientAvatar avatar = Device.Player.Avatar;
		StringBuilder line = new StringBuilder();
		line.Append("[ResSync] 24101 uid=").Append(avatar.UserID)
			.Append(" tick=").Append(TimeManager.getLocalTimeStamp() - previousSaveStamp).Append('s')
			.Append(" wallet=")
			.Append(avatar.Resource_Resource1).Append('/')
			.Append(avatar.Resource_Resource2).Append('/')
			.Append(avatar.Resource_Resource3).Append('/')
			.Append(avatar.Resource_Resource4)
			.Append(" res_time:");
		int missing = 0;
		foreach (JToken token in Device.Player.homeBaseManager.jsonObject["buildings"]!)
		{
			if (token is not JObject building)
			{
				continue;
			}
			int? resTime = building.Value<int?>("res_time");
			if (resTime != null)
			{
				line.Append(' ').Append(building.Value<int>("data"))
					.Append("/L").Append(building.Value<int?>("lvl") ?? 0)
					.Append(':').Append(resTime.Value);
				continue;
			}
			Buildings row = CSVManager.Tables.GetWithGlobalID(building.Value<int>("data")) as Buildings;
			if (row != null && row.IsResourceProduction())
			{
				missing++;
			}
		}
		if (missing > 0)
		{
			line.Append(" | missing=").Append(missing);
		}
		Logger.Write(line.ToString());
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
