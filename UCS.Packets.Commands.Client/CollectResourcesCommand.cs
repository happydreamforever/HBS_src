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
		long nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
		long stampMs = building.Value<long?>("res_stamp_ms") ?? 0L;
		long pinRemain = building.Value<long?>("res_pin") ?? -1L;
		long pinBase = building.Value<long?>("res_pin_sub") ?? -1L;
		long sub = CommandEndValue;

		// EXACT client pipeline, disassembled from libg 30.125 (try_16):
		// getResourceCount @0x30abd2 + LogicTimer::getRemainingSeconds @0x2f8f16.
		// The timer counts 1/60 s subticks; remaining seconds = max(1,
		// ceil(remSub/60)); remSub < 1 means FULL (returns max). Effective
		// elapsed = maxTime - remainingSeconds (= floor of true elapsed), then
		// the SPLIT truncation:
		//   count = rate*(e/3600) + rate*((e%3600)/60)/60 + rate*((e%3600)%60)/3600
		// with every division truncating — this, not a single floor(rate*t/3600),
		// is what the client grants and displays.
		//
		// TIME BASE (try_17, subtick mirror): CommandEndValue is the client's
		// ExecuteSubTick — subticks (1/60 s) elapsed in the LogicTimer of the
		// home level the command ran in, 0 at level load. The SAME LogicTimer
		// drives the production countdown, and the client re-seeds that
		// countdown from the integer res_time when the level finishes loading,
		// so at client subtick s its remaining is exactly res_pin - (s -
		// res_pin_sub), where the pin pair was written at the last 24101
		// (res_pin = res_time*60, res_pin_sub = 0) or at the previous collect.
		// Mirroring at the command's own subtick reproduces the client's number
		// with no wall clocks at all — immune to server/client clock skew and
		// to the pin-at-send vs client-load gap the res_stamp_ms round still
		// had. The wall-clock stamp math stays as a FALLBACK for pre-fix saves
		// and for sessions where the guards below reject the subtick base.
		long subSincePin = (pinRemain >= 0L && pinBase >= 0L) ? sub - pinBase : -1L;
		long remSub = pinRemain - subSincePin;
		bool pinUsable = subSincePin >= 0L
			&& subSincePin <= MaxPlausibleSubTicks(stampMs, nowMs)
			&& Math.Abs(remSub - (long)remaining * 60L) <= StalePinSubTolerance;
		bool hadPin = pinRemain >= 0L && pinBase >= 0L;
		if (hadPin && !pinUsable)
		{
			Logger.Write($"[Collect] Player {Device.Player.Avatar.UserID} building #{index}: subtick pin rejected (sub={sub} sincePin={subSincePin} remSub={remSub} res_time={remaining}s stampAge={(nowMs - stampMs) / 1000L}s) — wall-clock fallback");
		}
		int stored;
		string countSource;
		if (pinUsable)
		{
			if (remSub < 1L)
			{
				stored = max;
			}
			else
			{
				int remS = (int)Math.Min(int.MaxValue, (remSub + 59L) / 60L);
				if (remS < 1)
				{
					remS = 1;
				}
				int elapsed = Math.Max(0, maxTime - remS);
				stored = rate * (elapsed / 3600) + rate * ((elapsed % 3600) / 60) / 60 + rate * ((elapsed % 3600) % 60) / 3600;
				if (stored > max)
				{
					stored = max;
				}
			}
			countSource = $"sub {sub} ({subSincePin / 60}s since pin, wall {(nowMs - stampMs) / 1000L}s)";
		}
		else if (stampMs > 0L)
		{
			long wallSub = (nowMs - stampMs) * 3L / 50L;
			long wallRemSub = (long)remaining * 60L - wallSub;
			if (wallRemSub < 1L)
			{
				stored = max;
			}
			else
			{
				int remS = (int)((wallRemSub + 59L) / 60L);
				if (remS < 1)
				{
					remS = 1;
				}
				int elapsed = Math.Max(0, maxTime - remS);
				stored = rate * (elapsed / 3600) + rate * ((elapsed % 3600) / 60) / 60 + rate * ((elapsed % 3600) % 60) / 3600;
				if (stored > max)
				{
					stored = max;
				}
			}
			countSource = "stamp";
		}
		else
		{
			stored = (int)((long)rate * (maxTime - remaining) / 3600L);
			countSource = "res_time";
		}

		// collectResources @0x30ae50 returns before decreaseResources when
		// count < 1: nothing produced yet, the mine's timer keeps running.
		if (stored < 1)
		{
			Logger.Write($"[Collect] Player {Device.Player.Avatar.UserID} tapped building #{index} with nothing produced yet (count=0) — untouched");
			return;
		}

		// collectResources: free storage first. When the avatar has no room the
		// client bails BEFORE decreaseResources ("storage full" via the game
		// listener) and the mine keeps its timer — mirror that: no credit, no
		// write-back at all.
		ClientAvatar avatar = Device.Player.Avatar;
		int current = GetResource(avatar, slot);
		int cap = GetCap(avatar, slot);
		int available = Math.Max(0, cap - current);
		if (available == 0)
		{
			Logger.Write($"[Collect] Player {avatar.UserID} storage full ({data.ProducesResource} {current}/{cap}) — mine untouched (client behaviour)");
			return;
		}
		int amount = Math.Min(stored, available);
		if (amount > 0)
		{
			SetResource(avatar, slot, current + amount);
		}

		// decreaseResources @0x30ada4: the KEPT production is converted back to
		// seconds and the timer restarted at maxTime - secondsFor(kept), so a
		// clamped (partial) collect leaves the mine part-full — it is NOT
		// emptied. secondsFor (exact inverse of the split above):
		//   3600*(keep/rate) + 60*((keep%rate)*60/rate)
		//     + ((keep%rate - ((keep%rate)*60/rate)*rate/60)*3600)/rate
		// SaveHomeBase, not ProcessAndSave: hbLastSave was refreshed by the
		// ProcessHomeBase() above, so a trailing tick would only nibble the
		// freshly written value.
		int keep = stored - amount;
		int newResTime;
		if (keep == 0)
		{
			newResTime = maxTime;
		}
		else
		{
			int a = keep / rate;
			int rem1 = keep % rate;
			int b = rem1 * 60 / rate;
			int c = b * rate / 60;
			int rem2 = rem1 - c;
			int d = (int)((long)rem2 * 3600L / rate);
			newResTime = Math.Max(0, maxTime - (3600 * a + 60 * b + d));
		}
		building["res_time"] = newResTime;
		building["res_stamp_ms"] = nowMs;
		if (pinUsable)
		{
			// The client restarted its countdown at ITS subtick `sub` with the
			// integer newResTime seconds — pin the mirror to exactly that. The
			// next collect computes remaining = res_pin - (s2 - res_pin_sub),
			// which is precisely the client's own restarted timer.
			building["res_pin"] = (long)newResTime * 60L;
			building["res_pin_sub"] = sub;
		}
		else
		{
			// No trustworthy subtick base for this collect; drop the pin so the
			// next collect also uses the wall-clock fallback until the next
			// 24101 re-pins.
			building.Remove("res_pin");
			building.Remove("res_pin_sub");
		}
		Device.Player.homeBaseManager.SaveHomeBase();
		Logger.Write($"[Collect] Player {avatar.UserID} collected {amount}/{stored} {data.ProducesResource} from building #{index} (gid {globalId}, lvl {level}) | rate={rate}/h max={max} maxTime={maxTime}s res_time={remaining}s->{newResTime}s count={stored}({countSource}) keep={keep} wallet={current}->{current + amount}(cap {cap})");
	}

	// 60 subticks/s = 3/50 per ms. The client's LogicTimer reaches subtick 0
	// when the home level finishes loading — 1-2 s AFTER the 24101 send (the
	// stamp), plus network latency — so allow generous slack. A since-pin
	// subtick count beyond wall+slack means the time-base assumption is wrong
	// for this session (e.g. the client never restarted its timer at load);
	// fall back to the wall-clock path instead of mis-crediting.
	private const long SubTickWallSlack = 6000L; // 100 s in subticks

	private static long MaxPlausibleSubTicks(long stampMs, long nowMs)
	{
		if (stampMs <= 0L)
		{
			return long.MaxValue;
		}
		return (nowMs - stampMs) * 3L / 50L + SubTickWallSlack;
	}

	// 5 s of disagreement between the subtick mirror (remSub) and the integer
	// res_time (tick-accumulated wall seconds) before the pin is considered
	// stale. Normal drift is only the client's load gap plus tick truncation;
	// a bigger mismatch means something else rewrote res_time (layout editor,
	// generator) or the two clocks truly diverged.
	private const long StalePinSubTolerance = 300L;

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
