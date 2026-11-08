using UCS.Core.Distribution.Native;
using System;
using System.Collections.Generic;
using System.Linq;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using UCS.Core;
using UCS.Database;
using UCS.Helpers.Binary;
using UCS.Helpers;
using UCS.Logic;
using UCS.Logic.Clan;
using UCS.Logic.Clan.StreamEntry.Entries;
using UCS.Logic.DataSlots;
using UCS.Logic.StreamEntry;
using UCS.Packets;

namespace UCS.Logic.Manager;

// Coop (Task Force) battle replays: records what the client plays against a
// coop base, persists it server-side, and hands every alliance member a
// battle-log entry whose Watch button loads the recording.
//
// The whole chain reuses live-proven shapes:
//   - capture: ExecuteCommandsMessage relays the raw battle-command payloads
//     the same way HammermanLiveDefence.Capture does for the defence waves;
//   - broadcast: the type-30 CoopAttackStreamEntry itself (24412, Battle Log
//     stream 0) with the replay id attached to its BattleReport tail - the
//     exact gate the View battle button reads. Live taps of the enabled
//     button send 14114 HomeBattleReplayMessage (the generic battle-log
//     watch flow, TryLoadReplay below); the 14366 CoopBattleReplayMessage
//     handler stays for the coop-map watch path. Both are answered with the
//     same 24114 replay-data message the ActivityReplay harness live-proved
//     end-to-end;
//   - payload: the replay JSON shape of Config/activity_replay*.json
//     ({level, attacker, defender, cmd[], base_level, end_tick, seed, ...}),
//     where cmd entries are {ct, c:{base:{t}, d, i?, x, y}} for exactly the
//     three battle command types the fixtures carry (604 spell, 605 deploy,
//     606 hero ability). Unknown command types are skipped rather than
//     guessed - a wrong ct shape desyncs the client's replay command loop.
//
// Persistence uses the MongoDB logical key Saves/coop_replays.json. Database
// failures are reported to the caller; no local replay file is authoritative.
internal static class CoopReplayManager
{
	private const int MaxStoredReplaysPerAlliance = 30;
	private const int MaxPendingEntriesPerMember = 10;
	// Stock spells.csv has 11 named rows (26000000-26000010). The pre-swap
	// extended table's 26000016 (SpeedSerum) no longer resolves client-side
	// and would abort the replay loader; Stun (Stun Serum prototype ammo) is
	// the closest stock spell.
	private const int ExtraSpellDefault = 26000003;

	// Use the native coop terrain unless this deployment overrides it for a
	// client patch that lacks the coop layout assets.
	private const string CoopBaseLevelDefault = "layout/harbor.level";

	private static readonly object Lock = new object();

	private static string StorePath => "Saves/coop_replays.json";

	internal sealed class Recording
	{
		public long AllianceId;
		public int MissionId;
		public int BaseId;
		public int TileIndex;
		public string BaseName = "";
		public string LevelJson = "";
		public string BaseLevelFile = "";
		public JObject AttackerJson;
		public int AttackerScore;
		public int AttackerTownHall;
		public int LastSubTick;
		public List<JObject> Commands = new List<JObject>();
	}

	// ---------------------------------------------------------------- capture

	// AttackCoopBaseMessage arms the recorder with everything the replay needs
	// from the pre-battle state: the base's level JSON, the attacker's army
	// (boats, upgrade levels, hero) and identity fields.
	internal static void Begin(Device device, Alliance alliance, CoopBase coopBase)
	{
		if (device?.Player?.Avatar == null || alliance == null || coopBase == null)
		{
			return;
		}
		ClientAvatar avatar = device.Player.Avatar;
		string levelJson = string.IsNullOrEmpty(coopBase.LevelJson) ? CoopMissionCatalog.GetLevelJson(coopBase) : coopBase.LevelJson;
		Recording recording = new Recording
		{
			AllianceId = alliance.AllianceId,
			MissionId = alliance.CoopMission?.MissionId ?? -1,
			BaseId = coopBase.BaseId,
			TileIndex = coopBase.TileIndex,
			BaseName = coopBase.Name ?? "",
			LevelJson = levelJson ?? "",
			BaseLevelFile = CoopMissionCatalog.GetBaseLevelFile(coopBase),
			AttackerJson = BuildAttackerJson(avatar, device.Player.homeBaseManager?.jsonObject?["buildings"] as JArray),
			AttackerScore = avatar.m_vScore,
			AttackerTownHall = avatar.HQLevel
		};
		// The in-flight recording lives on the Device (like the PendingBattle*
		// fields), NOT in a static ConditionalWeakTable: a live coop battle
		// lost its CWA entry between AttackCoopBase and GoHome on .NET 4.8
		// while the Device instance itself demonstrably survived the same
		// messages, so the recording must ride the same field it does.
		device.PendingCoopRecording = recording;
	}

	// Mirrors the HammermanLiveDefence capture point in
	// ExecuteCommandsMessage: raw command payload (id already consumed),
	// decoded here against the known wire shapes.
	internal static void Capture(Device device, int subTick, int commandType, byte[] payload)
	{
		Recording recording = device?.PendingCoopRecording;
		if (recording == null)
		{
			return;
		}
		if (subTick > recording.LastSubTick)
		{
			recording.LastSubTick = subTick;
		}
		JObject command = BuildCommandJson(commandType, payload);
		if (command != null)
		{
			recording.Commands.Add(command);
		}
		else if (commandType != 603)
		{
			Logger.WriteDebug($"[CoopReplay] skipped unrecordable command {commandType} (len={payload?.Length ?? 0})");
		}
	}

	// Transcodes one raw battle command into the replay cmd JSON. Wire shapes
	// (fields the 30.125 client sends, matching the activity_replay fixtures):
	//   605 DeployLandingShip [x][y][gid][boatIndex][subTick]  (20 bytes)
	//   604 CastSpell         [x][y][spellGid][subTick]        (16 bytes)
	//   606 UseHeroAbility    [subTick]                         (4 bytes)
	// 603 EndCombat is deliberately not recorded: the battle end is carried
	// by end_tick, and its cmd JSON shape is unverified.
	internal static JObject BuildCommandJson(int commandType, byte[] payload)
	{
		try
		{
			switch (commandType)
			{
				case 605:
				{
					if (payload == null || payload.Length != 20) return null;
					Reader reader = new Reader(payload);
					int x = reader.ReadInt32();
					int y = reader.ReadInt32();
					int gid = reader.ReadInt32();
					int boat = reader.ReadInt32();
					int sub = reader.ReadInt32();
					return CommandJson(605, sub, c =>
					{
						c["d"] = gid;
						c["i"] = boat;
						c["x"] = x;
						c["y"] = y;
					});
				}
				case 604:
				{
					if (payload == null || payload.Length != 16) return null;
					Reader reader = new Reader(payload);
					int x = reader.ReadInt32();
					int y = reader.ReadInt32();
					int gid = reader.ReadInt32();
					int sub = reader.ReadInt32();
					return CommandJson(604, sub, c =>
					{
						c["d"] = gid;
						c["x"] = x;
						c["y"] = y;
					});
				}
				case 606:
				{
					if (payload == null || payload.Length != 4) return null;
					return CommandJson(606, new Reader(payload).ReadInt32(), null);
				}
				default:
					return null;
			}
		}
		catch (Exception)
		{
			return null;
		}
	}

	private static JObject CommandJson(int ct, int subTick, Action<JObject> fill)
	{
		JObject body = new JObject { ["base"] = new JObject { ["t"] = subTick } };
		fill?.Invoke(body);
		return new JObject { ["ct"] = ct, ["c"] = body };
	}

	// ---------------------------------------------------------------- finish

	// GoHomeMessage calls this while the pending-battle fields are still set.
	// A visit without a single recorded battle action (scout-out, abort)
	// records nothing. Any recorded action stores - spells-only barrages are
	// core coop play (softening a base for teammates) and replay fine: the
	// level re-simulates the spell damage from the command stream.
	// Returns the battle-log entry that was broadcast, or null when nothing
	// was stored.
	internal static AvatarStreamEntry Finish(Device device, bool won)
	{
		Recording recording = device?.PendingCoopRecording;
		if (recording == null)
		{
			return null;
		}
		if (recording.Commands.Count == 0)
		{
			device.PendingCoopRecording = null;
			Logger.Write($"[CoopReplay] coop visit by alliance={recording.AllianceId} base={recording.BaseId} had no battle actions - no replay stored");
			return null;
		}

		long replayId = DateTime.UtcNow.Ticks;
		JObject replay = BuildReplayJson(recording);
		CoopAttackStreamEntry entry = BuildLogEntry(recording, device, replayId, won);

        if (NativeSharedRpc.IsRemote)
        {
            NativeSharedRpc.Invoke("CoopReplayStore", "Store", new object[] { recording, replayId, replay, entry.SaveToJObject.ToString(Formatting.None) });
            device.PendingCoopRecording = null;
            return entry;
        }

		List<Level> onlineMembers;
		lock (Lock)
		{
			JObject store = LoadStore();
			StoreReplay(store, recording, replayId, replay);
			onlineMembers = QueueOfflineEntries(store, recording, entry);
			SaveStore(store);
		}
		// A Watch button must only reference an acknowledged replay. Keep the
		// recording until persistence returns successfully.
		device.PendingCoopRecording = null;
		BroadcastEntry(onlineMembers, entry);
		Logger.Write($"[CoopReplay] stored replay {replayId}: alliance={recording.AllianceId} mission={recording.MissionId} " +
			$"base={recording.BaseId} ('{recording.BaseName}') commands={recording.Commands.Count} endTick={recording.LastSubTick}");
		return entry;
	}

	internal static string ResolveReplayBaseLevel(string nativeBaseLevel)
	{
		string configured = Utils.ParseConfigString("coopReplayBaseLevel", "").Trim();
		return configured.Length > 0 ? configured :
			(string.IsNullOrEmpty(nativeBaseLevel) ? CoopBaseLevelDefault : nativeBaseLevel);
	}

	internal static JObject BuildReplayJson(Recording recording)
	{
		return BuildReplayJsonCore(recording, includeCommands: true);
	}

	internal static JObject BuildLiveReplayJson(Recording recording)
	{
		return BuildReplayJsonCore(recording, includeCommands: false);
	}

	private static JObject BuildReplayJsonCore(Recording recording, bool includeCommands)
	{
		JObject levelSource = ParseOrEmpty(recording.LevelJson);
		int seed = levelSource.Value<int?>("seed") ?? 0;
		JObject replay = new JObject
		{
			["base_level"] = ResolveReplayBaseLevel(recording.BaseLevelFile),
			["vp"] = recording.AttackerScore,
			["er"] = false,
			["gear"] = false,
			["merc"] = false,
			["ham"] = false,
			["level"] = new JObject
			{
				["buildings"] = levelSource["buildings"]?.DeepClone() ?? new JArray(),
				["obstacles"] = levelSource["obstacles"]?.DeepClone() ?? new JArray(),
				["traps"] = levelSource["traps"]?.DeepClone() ?? new JArray(),
				["decos"] = levelSource["decos"]?.DeepClone() ?? new JArray(),
				["seed"] = seed,
				["match_type"] = 1,
				["extraSpell"] = ExtraSpellDefault
			},
			["attacker"] = recording.AttackerJson ?? BuildEmptyAvatar(),
			["defender"] = BuildDefenderJson(levelSource, recording.BaseName),
			// Playback framing: end_tick gets slack past the last command like
			// the fixtures (last cmd t=4836 vs end_tick=5209); prep_skip is the
			// fixtures' constant.
			["end_tick"] = recording.LastSubTick + 400,
			["seed"] = seed,
			["prep_skip"] = 37,
			["hid"] = recording.AttackerJson?.Value<long?>("hid") ?? 0L,
			["cmd"] = includeCommands ? new JArray(recording.Commands) : new JArray()
		};
		return replay;
	}

	// The attacker avatar the client's replay loader needs: a full
	// LogicClientAvatar-shaped object. Built from the live avatar's slot lists
	// (BoatsInfo IS the per-boat units array of the fixtures) - replacing it
	// with a few identity fields leaves null lists and crashes the loader.
	internal static JObject BuildAttackerJson(ClientAvatar avatar, JArray homeBuildings)
	{
		return new JObject
		{
			["name"] = avatar.AvatarName ?? "",
			["badge_id"] = avatar.AllianceBadge,
			["townhall_level"] = avatar.HQLevel,
			["hero"] = avatar.Commodity_SelectedHero,
			["units"] = DataSlots(avatar.BoatsInfo),
			["landing_boat_levels"] = DataSlots(avatar.BoatLevel),
			["unit_upgrades"] = DataSlots(avatar.CharacterLevel),
			["spell_upgrades"] = DataSlots(avatar.SpellLevel),
			["hero_ability_upgrades"] = DataSlots(avatar.HeroAbilityLevel),
			["hero_selected_ability"] = DataSlots(avatar.HeroSelectedAbilities),
			["building_level"] = BuildBuildingLevels(homeBuildings),
			["artifact_bonuses"] = DataSlots(avatar.ArtifactBoosts),
			["resources"] = new JArray
			{
				ReplayDataSlot(3000001, avatar.Resource_Resource1),
				ReplayDataSlot(3000002, avatar.Resource_Resource2),
				ReplayDataSlot(3000003, avatar.Resource_Resource3),
				ReplayDataSlot(3000004, avatar.Resource_Resource4)
			},
			["hid"] = avatar.UserID
		};
	}

	private static JObject BuildDefenderJson(JObject levelSource, string baseName)
	{
		int townHall = 1;
		foreach (JToken building in levelSource["buildings"] as JArray ?? new JArray())
		{
			int level = (building.Value<int?>("lvl") ?? 0) + 1;
			if (level > townHall)
			{
				townHall = Math.Min(65, level);
			}
		}
		return new JObject
		{
			["name"] = string.IsNullOrEmpty(baseName) ? "Coop base" : baseName,
			["badge_id"] = 0,
			["townhall_level"] = townHall,
			["trap_upgrades"] = new JArray(),
			["building_level"] = BuildBuildingLevels(levelSource["buildings"] as JArray),
			["artifact_bonuses"] = new JArray(),
			["resources"] = new JArray
			{
				ReplayDataSlot(3000001, 0),
				ReplayDataSlot(3000002, 0),
				ReplayDataSlot(3000003, 0),
				ReplayDataSlot(3000004, 0)
			}
		};
	}

	// The battle-log entry members see: the type-30 coop attack entry itself,
	// carrying the replay. libg gates the View battle button on the entry's
	// BattleReport tail (BattleLogPopover::isReplayEnabled 0x229ea8): the
	// wire's [bool hasReplay][long replayId] pair fills AttackReplayId
	// (+0x14), and a zero id is exactly the disabled "View battle not
	// available" state. Live taps of the enabled button send 14114
	// HomeBattleReplayMessage with that id (the generic battle-log watch
	// flow - the sidebar's coop marking does not redirect the request), which
	// the server answers through the 24114 replay-data path; the 14366
	// CoopBattleReplayMessage handler covers the coop-map watch path.
	// Field1..3 are the client-version ints isReplayEnabled also checks
	// (major must be 30, content must equal the client's own).
	internal static CoopAttackStreamEntry BuildLogEntry(Recording recording, Device device, long replayId, bool won)
	{
		return new CoopAttackStreamEntry
		{
			EntryID = replayId,
			CreationTimeStamp = TimeManager.getLocalTimeStamp(),
			HasEntryId = true,
			IsRemoved = false,
			IsNew = true,
			BaseId = recording.BaseId,
			TileIndex = recording.TileIndex,
			MissionId = recording.MissionId,
			AttackerAvatarID = recording.AttackerJson?.Value<long?>("hid") ?? 0L,
			AttackerName = recording.AttackerJson?.Value<string>("name") ?? "?",
			AttackerLevel = recording.AttackerTownHall,
			AttackerScore = recording.AttackerScore,
			BattleReport = new BattleReportData
			{
				// The report key IS the coop tile for type 30
				// (BattleLogSideBarItem::getTileIndexForStreamEntry groups by
				// it), so it must repeat TileIndex, not the 1024/2563 report
				// keys the home entries use.
				ReportKey = recording.TileIndex,
				ReportJson = "{\"l2\":[],\"st\":{\"o\":false,\"td\":" + (won ? "true" : "false") + ",\"h\":false,\"evp\":true},\"un\":[],\"l\":[],\"su\":[]}",
				Field1 = device?.ClientMajorVersion ?? 30,
				Field2 = device?.ClientBuild ?? 125,
				Field3 = device?.ClientContentVersion ?? 0,
				HasReplay = true,
				ReplayId = replayId
			}
		};
	}

	// ---------------------------------------------------------------- store

	private static JObject ParseOrEmpty(string json)
	{
		try
		{
			return string.IsNullOrEmpty(json) ? new JObject() : JObject.Parse(json);
		}
		catch (Exception ex)
		{
			Logger.WriteError("[CoopReplay] level json unreadable, replaying an empty level: " + ex.Message);
			return new JObject();
		}
	}

	private static JObject LoadStore()
	{
		return GameStateStore.TryReadAllText(StorePath, out string json)
			? JObject.Parse(json)
			: new JObject { ["replays"] = new JObject(), ["pending"] = new JObject() };
	}

	private static void SaveStore(JObject store)
	{
		GameStateStore.WriteAllText(StorePath, store.ToString(Formatting.None));
	}

	private static void StoreReplay(JObject store, Recording recording, long replayId, JObject replay)
	{
		// Only re-point the property when it is missing: assigning a token that
		// already IS the property's value makes Json.NET deep-clone it on
		// re-attach, and every later write to the local reference then lands on
		// the orphaned original (replays would vanish from the store silently).
		if (!(store["replays"] is JObject replays))
		{
			replays = new JObject();
			store["replays"] = replays;
		}
		replays[replayId.ToString()] = new JObject
		{
			["allianceId"] = recording.AllianceId,
			["missionId"] = recording.MissionId,
			["baseId"] = recording.BaseId,
			["tileIndex"] = recording.TileIndex,
			["createdAt"] = TimeManager.getLocalTimeStamp(),
			["json"] = replay.DeepClone()
		};
		// Prune oldest-first, per alliance, and drop the pending references of
		// anything pruned so a member never receives an unwatchable entry.
		List<string> mine = replays.Properties()
			.Where((JProperty p) => p.Value.Value<long?>("allianceId") == recording.AllianceId)
			.OrderBy((JProperty p) => p.Value.Value<long?>("createdAt") ?? 0L)
			.Select((JProperty p) => p.Name)
			.ToList();
		HashSet<string> pruned = new HashSet<string>();
		while (mine.Count > MaxStoredReplaysPerAlliance)
		{
			string oldest = mine[0];
			mine.RemoveAt(0);
			replays.Remove(oldest);
			pruned.Add(oldest);
		}
		if (pruned.Count > 0)
		{
			RemovePending(store, pruned);
		}
	}

	private static List<Level> QueueOfflineEntries(JObject store, Recording recording, AvatarStreamEntry entry)
	{
		string entryJson = null; // serialized lazily; only needed when someone is offline
		HashSet<long> online = new HashSet<long>();
		List<Level> onlineMembers = ResourcesManager.GetOnlineAllianceMembers(recording.AllianceId);
		foreach (Level member in onlineMembers)
		{
			long id = member.Avatar?.UserID ?? 0L;
			if (id != 0L)
			{
				online.Add(id);
			}
		}
		Alliance alliance = AllianceManager.Get(recording.AllianceId);
		if (alliance?.Members == null)
		{
			return onlineMembers;
		}
		foreach (AllianceMember member in alliance.Members)
		{
			if (online.Contains(member.AvatarId))
			{
				continue;
			}
			entryJson ??= entry.SaveToJObject.ToString(Formatting.None);
			QueuePending(store, member.AvatarId, entryJson);
		}
		return onlineMembers;
	}

	private static void BroadcastEntry(List<Level> members, AvatarStreamEntry entry)
	{
		foreach (Level member in members)
		{
			try
			{
				member.Client?.SendAvatarStreamEntry(entry, 0);
			}
			catch (Exception ex)
			{
				Logger.WriteError($"[CoopReplay] live push to {member.Avatar?.UserID ?? 0L} failed: {ex.Message}");
			}
		}
	}

	private static void QueuePending(JObject store, long memberId, string entryJson)
	{
		// Same re-attach law as StoreReplay: assign only freshly created tokens,
		// never one that is already in place.
		if (!(store["pending"] is JObject pending))
		{
			pending = new JObject();
			store["pending"] = pending;
		}
		if (!(pending[memberId.ToString()] is JArray queue))
		{
			queue = new JArray();
			pending[memberId.ToString()] = queue;
		}
		queue.Add(entryJson);
		while (queue.Count > MaxPendingEntriesPerMember)
		{
			queue.RemoveAt(0);
		}
	}

	private static void RemovePending(JObject store, HashSet<string> replayIds)
	{
		if (store["pending"] is JObject pending)
		{
			foreach (JProperty member in pending.Properties().ToList())
			{
				if (member.Value is JArray queue)
				{
					List<string> keep = new List<string>();
					foreach (JToken item in queue)
					{
						string json = item.Value<string>();
						bool drop = false;
						try
						{
							drop = replayIds.Contains(JObject.Parse(json).Value<long?>("EntryID")?.ToString() ?? "");
						}
						catch
						{
							drop = true;
						}
						if (!drop)
						{
							keep.Add(json);
						}
					}
					pending[member.Name] = new JArray(keep);
				}
			}
		}
	}

	// ---------------------------------------------------------------- serving

	// HomeBattleReplayMessage (14114) resolves a Watch tap here first; the
	// ActivityReplay fixtures answer the ids they own.
#if HBS_NATIVE
    internal static void StoreSharedReplay(Recording recording, long replayId, JObject replay, string entryJson)
    {
        List<long> recipients = new List<long>();
        lock (Lock)
        {
            JObject store = LoadStore();
            StoreReplay(store, recording, replayId, replay);
            Alliance alliance = AllianceManager.Get(recording.AllianceId);
            if (alliance?.Members != null)
                foreach (AllianceMember member in alliance.Members)
                {
                    QueuePending(store, member.AvatarId, entryJson);
                    recipients.Add(member.AvatarId);
                }
            SaveStore(store);
        }
        foreach (long recipient in recipients)
            NativeFrameContext.EnqueuePlayerEffect(recipient, "coop.pending", new JObject());
    }

    internal static List<string> TakeSharedPendingEntries(long playerId)
    {
        lock (Lock)
        {
            JObject store = LoadStore();
            if (!(store["pending"] is JObject pending) || !(pending[playerId.ToString()] is JArray queue))
                return new List<string>();
            var result = queue.Select(value => value.Value<string>()).ToList();
            pending.Remove(playerId.ToString());
            SaveStore(store);
            return result;
        }
    }
#endif

	internal static bool TryLoadReplay(long replayId, out string replayJson)
	{
        if (NativeSharedRpc.IsRemote)
        {
            replayJson = NativeSharedRpc.Invoke<string>("CoopReplayStore", "Load", new object[] { replayId });
            return replayJson != null;
        }
		replayJson = null;
		lock (Lock)
		{
			if (!(LoadStore()["replays"] is JObject replays) || !(replays[replayId.ToString()] is JObject record))
			{
				return false;
			}
			if (record["json"] is JObject replay)
			{
				replay["base_level"] = ResolveReplayBaseLevel(replay.Value<string>("base_level"));
				replayJson = replay.ToString(Formatting.None);
			}
			return replayJson != null;
		}
	}

	// Called from the client's first ExecuteCommandsMessage (same point the
	// ActivityReplay test entries use): pushes battle-log entries queued for
	// this member while they were offline, exactly once.
	internal static void SendPendingEntries(Device device)
	{
		ClientAvatar avatar = device?.Player?.Avatar;
		if (avatar == null)
		{
			return;
		}
        List<string> queued;
        if (NativeSharedRpc.IsRemote)
            queued = NativeSharedRpc.Invoke<List<string>>("CoopReplayStore", "TakePending", new object[] { avatar.UserID });
        else
        {
		lock (Lock)
		{
			JObject store = LoadStore();
			if (!(store["pending"] is JObject pending) || !(pending[avatar.UserID.ToString()] is JArray queue) || queue.Count == 0)
			{
				return;
			}
			queued = queue.Select((JToken t) => t.Value<string>()).ToList();
			pending.Remove(avatar.UserID.ToString());
			SaveStore(store);
		}
        }

		foreach (string json in queued)
		{
			try
			{
				AvatarStreamEntry entry = AvatarStreamEntryFactory.UniversalLoadAndCreate(JObject.Parse(json));
				if (entry is DefenseLogAvatarStreamEntry defense)
				{
					// Re-stamp the client-version ints, like
					// AvatarStreamMessage does for stored entries.
					defense.BattleReport.Field1 = device.ClientMajorVersion;
					defense.BattleReport.Field2 = device.ClientBuild;
					defense.BattleReport.Field3 = device.ClientContentVersion;
				}
				else if (entry is CoopAttackStreamEntry coopEntry)
				{
					// Same version-int re-stamp for the coop Watch entries -
					// the View battle gate rejects stale major/content
					// versions.
					coopEntry.BattleReport.Field1 = device.ClientMajorVersion;
					coopEntry.BattleReport.Field2 = device.ClientBuild;
					coopEntry.BattleReport.Field3 = device.ClientContentVersion;
				}
				device.SendAvatarStreamEntry(entry, 0);
			}
			catch (Exception ex)
			{
				Logger.WriteError("[CoopReplay] failed to deliver queued entry: " + ex.Message);
			}
		}
		if (queued.Count > 0)
		{
			Logger.Write($"[CoopReplay] delivered {queued.Count} queued coop battle entr(ies) to {avatar.UserID} after client load.");
		}
	}

	// ---------------------------------------------------------------- helpers

	private static JArray DataSlots(List<DataSlot> slots)
	{
		JArray result = new JArray();
		if (slots == null)
		{
			return result;
		}
		foreach (DataSlot slot in slots)
		{
			result.Add(ReplayDataSlot(slot.Data, slot.Value));
		}
		return result;
	}

	private static JArray BuildBuildingLevels(JArray buildings)
	{
		JArray result = new JArray();
		Dictionary<int, int> levels = new Dictionary<int, int>();
		if (buildings != null)
		{
			foreach (JToken building in buildings)
			{
				int id = building.Value<int?>("data") ?? 0;
				int level = (building.Value<int?>("lvl") ?? 0) + 1;
				if (id > 0 && (!levels.TryGetValue(id, out int current) || level > current))
				{
					levels[id] = level;
				}
			}
		}
		foreach (KeyValuePair<int, int> level in levels)
		{
			result.Add(ReplayDataSlot(level.Key, level.Value));
		}
		return result;
	}

	private static JObject ReplayDataSlot(int id, int count)
	{
		return new JObject
		{
			{ "id", id },
			{ "cnt", count }
		};
	}

	private static JObject BuildEmptyAvatar()
	{
		return new JObject
		{
			["name"] = "?",
			["badge_id"] = 0,
			["townhall_level"] = 1,
			["hero"] = 0,
			["units"] = new JArray(),
			["landing_boat_levels"] = new JArray(),
			["unit_upgrades"] = new JArray(),
			["spell_upgrades"] = new JArray(),
			["hero_ability_upgrades"] = new JArray(),
			["hero_selected_ability"] = new JArray(),
			["building_level"] = new JArray(),
			["artifact_bonuses"] = new JArray(),
			["resources"] = new JArray(),
			["hid"] = 0L
		};
	}
}
