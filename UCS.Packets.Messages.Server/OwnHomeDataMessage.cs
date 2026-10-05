using System;
using System.Collections.Generic;
using System.IO;
using Newtonsoft.Json.Linq;
using UCS.Core;
using UCS.Files.CSV_Logic;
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
		PinProducerStamps();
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
		LogAchievementProgress();
		Data.AddInt(-1);
		Data.AddInt(0);
		int clientUnixTime = GetClientUnixTime();
		PinSculptorClock(clientUnixTime);
		Data.AddInt(clientUnixTime);
		Data.AddInt(0);
		Data.AddInt(0);
		Data.AddString(null);
		Data.AddString(null);
		Device.PlayerState = State.LOGGED;
	}

	private int GetClientUnixTime()
	{
		return ClientUnixTimeFor(Device.Player.Avatar.UserID);
	}

	// The level start time a loaded level runs on. Shared with the live Hammerman
	// defence (24107), whose battle level must keep the same Monday clock.
	internal static int ClientUnixTimeFor(long userId)
	{
		if (userId == HammermanTestPlayerId)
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

	// Res-sync diagnostics: ONE read-only console line per 24101 (login and
	// every battle return). Shows how many seconds the tick just applied, the
	// wallet, and every producer's res_time countdown together with the stored
	// amount it represents (what the mine shows on screen). Nothing here
	// modifies state. Reading a value with Value<int?>("res_time")
	// returns null when the key is absent — logged as "no-res_time".
	private void LogResSyncDiagnostics(long previousSaveStamp)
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
					int? remaining = building.Value<int?>("res_time");

					// Same math as CollectResourcesCommand: maxTime = 3600*max/rate,
					// stored = rate*(maxTime-remaining)/3600. Absent res_time reads
					// as 0 there (= full mine), so the amount shown mirrors what a
					// collect would credit right now.
					string timerText = remaining.HasValue ? remaining.Value + "s" : "no-res_time";
					string amountText = "-";
					int levelCount = Math.Min(data.ResourcePerHour.Length, data.ResourceMax.Length);
					if (levelCount > 0)
					{
						int clampedLevel = Math.Min(level, levelCount - 1);
						int rate = data.ResourcePerHour[clampedLevel];
						int max = data.ResourceMax[clampedLevel];
						if (rate > 0 && max > 0)
						{
							int maxTime = (int)((long)max * 3600L / rate);
							int rem = Math.Max(0, Math.Min(remaining ?? 0, maxTime));
							int stored = (int)((long)rate * (maxTime - rem) / 3600L);
							amountText = stored + "/" + max;
						}
					}
					if (!remaining.HasValue)
					{
						missing++;
					}
					producers.Add($"#{i}:gid{globalId}/L{level}:t={timerText} a={amountText}");
				}
			}

			Logger.Write($"[ResSync] 24101 uid={avatar.UserID} ticked={now - previousSaveStamp}s hbLastSave={previousSaveStamp}->{saveStamp} wallet=R1:{avatar.Resource_Resource1}/R2:{avatar.Resource_Resource2}/R3:{avatar.Resource_Resource3}/R4:{avatar.Resource_Resource4} producers={producers.Count}(missing={missing}) {string.Join(" ", producers)}");
		}
		catch (Exception)
		{
			// Diagnostics must never break the login message.
		}
	}

	// Achievement diagnostics: one console line per 24101 showing what the
	// progress list just shipped (login AND every battle return). Read-only.
	private void LogAchievementProgress()
	{
		try
		{
			var avatar = Device.Player.Avatar;
			Logger.Write($"[Achievement] 24101 uid={avatar.UserID} progress {avatar.AchievementProgresses?.Count ?? 0}: {Achievements.Describe(avatar.AchievementProgresses)} claimed {avatar.AchievementClaimed?.Count ?? 0}");
		}
		catch (Exception)
		{
			// Diagnostics must never break the login message.
		}
	}

	// The integer res_time serialized into this message is exactly true "now"
	// (ProcessHomeBase just ticked to now). Pin BOTH time bases so the precise
	// remaining stays recoverable afterwards:
	//   res_stamp_ms — wall-clock instant of this send (fallback base),
	//   res_pin / res_pin_sub — the SUBTICK mirror CollectResourcesCommand
	//     computes with: the client re-seeds its production countdown from this
	//     same integer res_time when the level finishes loading, and its
	//     LogicTimer (1/60 s subticks — the SAME timer that drives the
	//     countdown) restarts at 0 with the freshly loaded level. So at client
	//     subtick s its remaining is exactly res_time*60 - s: pin
	//     res_pin = res_time*60 subticks at base res_pin_sub = 0.
	// Only buildings that carry res_time (producers) get pinned. 0 res_time
	// (full mine) pins to res_pin = 0 — remSub < 1 reads as full, consistent.
	private void PinProducerStamps()
	{
		JArray buildings = Device.Player.homeBaseManager.jsonObject?["buildings"] as JArray;
		if (buildings == null)
		{
			return;
		}
		long nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
		for (int i = 0; i < buildings.Count; i++)
		{
			if (buildings[i] is JObject building && building["res_time"] != null)
			{
				building["res_stamp_ms"] = nowMs;
				building["res_pin"] = (long)building.Value<int>("res_time") * 60L;
				building["res_pin_sub"] = 0L;
			}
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
