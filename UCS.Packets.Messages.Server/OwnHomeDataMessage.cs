using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using Newtonsoft.Json.Linq;
using UCS.Core;
using UCS.Files.CSV_Logic;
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
		long previousSaveStamp = Device.Player.homeBaseManager.jsonObject.Value<long?>("hbLastSave") ?? 0L;
		Dictionary<string, string> producersBeforeTick = SnapshotProducerTimers();
		Device.Player.homeBaseManager.ProcessHomeBase();
		LogResSyncDiagnostics(previousSaveStamp, producersBeforeTick);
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

	// Res-sync diagnostics: ONE console line per 24101 (login and every
	// battle return). Shows how many seconds the tick just applied, the wallet
	// compared to the PREVIOUS 24101 (battle loot / collects / spending show
	// up there), and every producer's res_time countdown before->after the
	// tick. Value<int?>("res_time") returns null when the key is absent —
	// logged as "no-res_time". The only write is the in-memory last-seen
	// wallet used for the prev->after comparison.
	private static readonly ConcurrentDictionary<long, int[]> LastSeenWallet = new ConcurrentDictionary<long, int[]>();

	private void LogResSyncDiagnostics(long previousSaveStamp, Dictionary<string, string> producersBeforeTick)
	{
		try
		{
			var avatar = Device.Player.Avatar;
			JObject home = Device.Player.homeBaseManager.jsonObject;
			long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
			long saveStamp = home.Value<long?>("hbLastSave") ?? 0L;

			List<string> producers = new List<string>();
			int missing = 0;
			JArray buildings = home["buildings"] as JArray;
			if (buildings != null)
			{
				for (int i = 0; i < buildings.Count; i++)
				{
					JObject building = buildings[i] as JObject;
					int globalId = building?.Value<int?>("data") ?? 0;
					Buildings data = CSVManager.Tables.GetWithGlobalID(globalId) as Buildings;
					if (data == null || !data.IsResourceProduction())
					{
						continue;
					}
					int level = building.Value<int?>("lvl") ?? 0;
					string beforeText = producersBeforeTick.TryGetValue(i + ":" + globalId, out string beforeValue) ? beforeValue : "?";
					int? remaining = building.Value<int?>("res_time");
					string afterText;
					if (remaining.HasValue)
					{
						afterText = remaining.Value.ToString();
					}
					else
					{
						missing++;
						afterText = "no-res_time";
					}
					producers.Add($"#{i}:gid{globalId}/L{level}:{beforeText}->{afterText}");
				}
			}

			int[] wallet = { avatar.Resource_Resource1, avatar.Resource_Resource2, avatar.Resource_Resource3, avatar.Resource_Resource4 };
			string walletText;
			if (LastSeenWallet.TryGetValue(avatar.UserID, out int[] previousWallet))
			{
				walletText = string.Format("R1:{0}->{1}({2:+0;-0;0})/R2:{3}->{4}({5:+0;-0;0})/R3:{6}->{7}({8:+0;-0;0})/R4:{9}->{10}({11:+0;-0;0})",
					previousWallet[0], wallet[0], wallet[0] - previousWallet[0],
					previousWallet[1], wallet[1], wallet[1] - previousWallet[1],
					previousWallet[2], wallet[2], wallet[2] - previousWallet[2],
					previousWallet[3], wallet[3], wallet[3] - previousWallet[3]);
			}
			else
			{
				walletText = $"R1:{wallet[0]}/R2:{wallet[1]}/R3:{wallet[2]}/R4:{wallet[3]}(first 24101)";
			}
			LastSeenWallet[avatar.UserID] = wallet;

			Logger.Write($"[ResSync] 24101 uid={avatar.UserID} ticked={now - previousSaveStamp}s hbLastSave={previousSaveStamp}->{saveStamp} wallet(vs last 24101)={walletText} producers={producers.Count}(missing={missing}) {string.Join(" ", producers)}");
		}
		catch (Exception)
		{
			// Diagnostics must never break the login message.
		}
	}

	private Dictionary<string, string> SnapshotProducerTimers()
	{
		Dictionary<string, string> snapshot = new Dictionary<string, string>();
		JArray buildings = Device.Player.homeBaseManager.jsonObject["buildings"] as JArray;
		if (buildings == null)
		{
			return snapshot;
		}
		for (int i = 0; i < buildings.Count; i++)
		{
			JObject building = buildings[i] as JObject;
			int globalId = building?.Value<int?>("data") ?? 0;
			Buildings data = CSVManager.Tables.GetWithGlobalID(globalId) as Buildings;
			if (data == null || !data.IsResourceProduction())
			{
				continue;
			}
			int? remaining = building.Value<int?>("res_time");
			snapshot[i + ":" + globalId] = remaining.HasValue ? remaining.Value.ToString() : "no-res_time";
		}
		return snapshot;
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
