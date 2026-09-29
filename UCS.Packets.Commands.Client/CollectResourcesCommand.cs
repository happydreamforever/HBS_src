using System;
using Newtonsoft.Json.Linq;
using UCS.Core;
using UCS.Files.CSV_Logic;
using UCS.Logic;
using UCS.Helpers.Binary;

namespace UCS.Packets.Commands.Client;

internal class CollectResourcesCommand : Command
{
	internal int GameObjectID;

	internal int CommandEndValue;

	public CollectResourcesCommand(Reader Reader, Device Device, int ID)
		: base(Reader, Device, ID)
	{
	}

	internal override void Decode()
	{
		GameObjectID = Reader.ReadInt32();
		CommandEndValue = Reader.ReadInt32();
	}

	// Client wire (libg LogicCollectResourcesCommand @0x2af758, type 506):
	// one int, the GameObject id resolved via
	// LogicGameObjectManager::getGameObjectByID. Home buildings use the same id
	// space as MoveBuildingCommand: 500000000 + index into
	// jsonObject["buildings"]. On collect the client grants the resources
	// locally and restarts the production timer (mine emptied, refills over
	// maxTime); the server must mirror both or the next 24101 un-collects.
	internal override void Process()
	{
		if (GameObjectID < 500000000 || GameObjectID >= 501000000)
		{
			Logger.Write($"[Collect] Bad GameObject id {GameObjectID}");
			return;
		}

		// Tick the home JSON to NOW before reading anything. The client's
		// production countdown runs continuously (60 subticks/s) from the value
		// seeded by the last 24101, but the server's res_time only advances when
		// ProcessHomeBase() happens to run (24101 sends and the 60 s SaveHBSimple
		// timer). Computing from the stale value made the credited amount trail
		// the client UI by rate*staleSeconds/3600 — 1 to 3 units right after a
		// tick. ProcessHomeBase also rebuilds the buildings array (prunes
		// hb_del), so resolve the index only after it has run.
		Device.Player.homeBaseManager.ProcessHomeBase();

		int index = GameObjectID - 500000000;
		JObject home = Device.Player.homeBaseManager.jsonObject;
		JArray buildings = (JArray)home["buildings"];
		if (index >= buildings.Count)
		{
			Logger.Write($"[Collect] GameObject id {GameObjectID} out of range ({buildings.Count} buildings)");
			return;
		}
		JObject building = (JObject)buildings[index];
		int globalId = building.Value<int>("data");
		Buildings data = CSVManager.Tables.GetWithGlobalID(globalId) as Buildings;
		if (data == null || !data.IsResourceProduction())
		{
			return;
		}

		int slot;
		switch (data.ProducesResource)
		{
			case "Resource1": slot = 1; break; // Gold
			case "Resource2": slot = 2; break; // Wood
			case "Resource3": slot = 3; break; // Stone
			case "Resource4": slot = 4; break; // Iron
			default: return;
		}

		int levelCount = Math.Min(data.ResourcePerHour.Length, data.ResourceMax.Length);
		if (levelCount == 0)
		{
			return;
		}
		int level = building.Value<int>("lvl");
		if (level >= levelCount)
		{
			level = levelCount - 1;
		}
		int rate = data.ResourcePerHour[level];
		int max = data.ResourceMax[level];
		if (rate <= 0 || max <= 0)
		{
			return;
		}

		// Client math (libg): maxTime = 3600*max/rate, stored amount =
		// rate*(maxTime-remaining)/3600 with remaining = res_time (now current,
		// after the tick above). Missing or 0 res_time means full storage.
		int maxTime = (int)((long)max * 3600L / rate);
		int remaining = Math.Max(0, Math.Min(building.Value<int?>("res_time") ?? 0, maxTime));

		// The integer res_time math overcounts elapsed by up to a second
		// (truncated hbLastSave stamps + whole-second decrements), while the
		// client counts continuously in subticks tap-to-tap — right after a
		// collect rate*elapsed sits on an integer boundary, so the floors
		// split by exactly 1 (device log 2026-09-29: server 10 / client 9).
		// res_stamp_ms pins the instant res_time was exact (written by
		// TickTimers, collects, and every 24101 send); with it the precise
		// remaining is res_time*1000 - (nowMs - stampMs). Fallback to the
		// integer math only when the stamp is absent (pre-fix saves).
		long nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
		long stampMs = building.Value<long?>("res_stamp_ms") ?? 0L;
		long producedMs;
		string producedSource;
		if (stampMs > 0L)
		{
			long remainingMs = Math.Max(0L, (long)remaining * 1000L - (nowMs - stampMs));
			producedMs = Math.Max(0L, (long)maxTime * 1000L - remainingMs);
			producedSource = "stamp";
		}
		else
		{
			producedMs = (long)(maxTime - remaining) * 1000L;
			producedSource = "res_time";
		}
		int stored = (int)((long)rate * producedMs / 3600000L);

		ClientAvatar avatar = Device.Player.Avatar;
		int current = GetResource(avatar, slot);
		int cap = GetCap(avatar, slot);
		int amount = stored;
		if (cap > 0 && current + amount > cap)
		{
			amount = Math.Max(0, cap - current);
		}
		if (amount > 0)
		{
			SetResource(avatar, slot, current + amount);
		}

		// Mine emptied, starts refilling — mirrors the client's restartTimer.
		// SaveHomeBase, not ProcessAndSave: hbLastSave was refreshed by the
		// ProcessHomeBase() above, so a trailing tick would only nibble the
		// fresh maxTime.
		building["res_time"] = maxTime;
		building["res_stamp_ms"] = nowMs;
		Device.Player.homeBaseManager.SaveHomeBase();
		Logger.Write($"[Collect] Player {avatar.UserID} collected {amount}/{stored} {data.ProducesResource} from building #{index} (gid {globalId}, lvl {level}) | rate={rate}/h max={max} maxTime={maxTime}s res_time={remaining}s->{maxTime}s producedMs={producedMs}({producedSource}) wallet={current}->{current + amount}(cap {cap})");
	}

	private static int GetResource(ClientAvatar avatar, int slot)
	{
		switch (slot)
		{
			case 1: return avatar.Resource_Resource1;
			case 2: return avatar.Resource_Resource2;
			case 3: return avatar.Resource_Resource3;
			default: return avatar.Resource_Resource4;
		}
	}

	private static int GetCap(ClientAvatar avatar, int slot)
	{
		switch (slot)
		{
			case 1: return avatar.Cap_Resource1;
			case 2: return avatar.Cap_Resource2;
			case 3: return avatar.Cap_Resource3;
			default: return avatar.Cap_Resource4;
		}
	}

	private static void SetResource(ClientAvatar avatar, int slot, int value)
	{
		switch (slot)
		{
			case 1: avatar.Resource_Resource1 = value; break;
			case 2: avatar.Resource_Resource2 = value; break;
			case 3: avatar.Resource_Resource3 = value; break;
			default: avatar.Resource_Resource4 = value; break;
		}
	}
}
