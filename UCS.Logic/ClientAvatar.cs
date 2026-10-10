using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using UCS.Core;
using UCS.Files.CSV_Logic;
using UCS.Helpers;
using UCS.Helpers.List;
using UCS.Logic.Clan;
using UCS.Logic.DataSlots;
using UCS.Logic.Manager;

namespace UCS.Logic;

internal class ClientAvatar : Avatar
{
	internal const long HammermanTestPlayerId = 100026L;

	internal const int HammermanEventIndex = 7;

	internal const int HammermanEventProgress = 1;

	// Hammerman Strikes Back is a 7 wave event: clearing a wave unlocks the next
	// one, and the client reads the current wave from the event commodity
	// (17000005) and from the archipelago defence_event node.
	internal const int HammermanMaxStage = 7;

	internal const int HammermanEventSeed = 522;

	// Dr. T (the tropical-island stage event). The client resolves its whole
	// event state from commodity 17000004: value 8 is this build's events.csv
	// row "DR_T_0" (TID_EVENT_1, region 23 node 0, 7 stages, DummyNpc
	// dummy_small_b); value 9 would be the volcano island "DR_T_Volcano_0"
	// (region 33 node 1). While 8 is stated, LogicPlayerMap::fixEvents leaves
	// the Dr. T stage node alone, the map badge is derived from the row's
	// defense curve and handleEventLevel scales the attacked island by the
	// stage — see PlayerMapState.EncodeActiveDrTEventNode.
	internal const int DrTEventIndex = 8;

	internal const int DrTFirstStage = 1;

	// NumLevels of the DR_T event rows.
	internal const int DrTMaxStage = 7;

	// The two Dr. T islands' composite tiles (region << 8 | node) — the
	// AttackTileMessage/NpcDataMessage LevelID each island attacks with.
	internal const int DrTTropicalTile = 5888;

	internal const int DrTVolcanoTile = 8449;

	// Gearheart's War Factory (the "gear base", region 111 node 0 — regions.csv
	// row 111 has exactly this one node). Unlike Dr. T it keeps the stock
	// type-8 unique_npc encoding: fixEventNode leaves type-8 nodes alone on
	// every refresh, so it never fights Dr. T for the single "current event"
	// slot (17000004 stays DrTEventIndex). The stage travels in the node's own
	// 0x54 field, which the patched client reads for type 8 — see
	// PlayerMapState.EncodeActiveGearheartNode.
	internal const int GearheartTile = 28416;

	internal const int GearheartFirstStage = 1;

	// The war factory is played as a 7-stage cycle here, matching the Dr. T
	// and Hammerman events.
	internal const int GearheartMaxStage = 7;

	private const int CurrentEventCommodityGlobalId = 17000004;

	private const int CurrentEventProgressCommodityGlobalId = 17000005;

	private const int CurrentEventSeedCommodityGlobalId = 17000008;

	private const int CurrentEventAttacksCommodityGlobalId = 17000020;

	// Trader visit counters. The client keeps them as ordinary commodity slots and
	// LogicTraderManager::checkOfferTime only re-initializes them when the stored
	// offer time is older than the visit's start, so what the server encodes here
	// stays authoritative for the whole visit. 17000032..17000051 hold the per
	// category reward history, which this server does not use.
	internal const int TraderPendingSeedCommodityGlobalId = 17000024;

	internal const int TraderPendingCostCommodityGlobalId = 17000025;

	internal const int TraderFreeRewardCommodityGlobalId = 17000026;

	internal const int TraderOfferTimeCommodityGlobalId = 17000027;

	internal const int TraderSlotPurchaseCommodityGlobalId = 17000028;

	internal const int TraderOfferHqLevelCommodityGlobalId = 17000031;

	internal bool AccountBanned = false;

	internal long AccountBanTime = 0L;

	internal string AccountBanReason = "";

	internal byte AccountPrivileges = 0;

	internal long AllianceId = 0L;

	internal string AvatarName;

	internal long CurrentHomeId;

	internal string FacebookId;

	internal string FacebookToken;

	internal string GoogleId;

	internal string GoogleToken;

	internal HomeBaseManager homeBaseManager;

	internal int HighID;

	internal string IPAddress;

	internal DateTime LastTickSaved;

	internal int LowID;

	internal DateTime m_vAccountCreationDate;

	internal int m_vActiveLayout;

	internal int HQLevel;

	internal bool NameSetByUser;

	internal int CumulativePurchasedDiamonds;

	internal int NumberOnePosCounter;

	internal int Commodity_SelectedHero;

	internal int Resource_Resource1;

	internal int Resource_Resource2;

	internal int Resource_Resource3;

	internal int Resource_Resource4;

	internal int Resource_CommonPiece;

	internal int Resource_RarePiece;

	internal int Resource_EpicPiece;

	internal int Resource_CommonPieceIce;

	internal int Resource_RarePieceIce;

	internal int Resource_EpicPieceIce;

	internal int Resource_CommonPieceFire;

	internal int Resource_RarePieceFire;

	internal int Resource_EpicPieceFire;

	internal int Resource_CommonPieceDark;

	internal int Resource_RarePieceDark;

	internal int Resource_EpicPieceDark;

	internal int Resource_PowerStone;

	internal int Resource_ProtoPart1;

	internal int Resource_ProtoPart2;

	internal int Resource_ProtoPart3;

	internal int Resource_ProtoPart4;

	internal int Resource_Scrap;

	internal int Resource_Ticket;

	internal int Cap_Resource1;

	internal int Cap_Resource2;

	internal int Cap_Resource3;

	internal int Cap_Resource4;

	internal List<DataSlot> BoatsInfo;

	internal List<DataSlot> CharacterLevel;

	internal List<DataSlot> SpellLevel;

	internal List<DataSlot> HeroAbilityLevel;

	internal List<DataSlot> TrapLevel;

	internal List<DataSlot> BoatLevel;

	internal List<DataSlot> ArtifactBoosts;

	internal List<DataSlot> HeroSelectedAbilities;

	internal bool m_vAndroid;

	internal bool EnableAlliance;

	internal string AllianceName;

	internal int AllianceRole;

	internal int AllianceBadge;

	internal string Layout;

	internal bool IsAdmin = false;

	internal string LastHBCheatCommand;

	internal int AvatarLevel;

	internal int AvatarExp;

	internal int WarFactoryArtifactType;

	internal int Resource_Diamonds;

	internal byte m_vNameChangingLeft = 2;

	internal byte m_vnameChosenByUser = 0;

	internal int m_vScore;

	internal int MegabaseCompletedStageCount;

	// Current Hammerman Strikes Back wave (1..HammermanMaxStage). Persisted so a
	// defended wave stays cleared across sessions; advanced only after a
	// confirmed native live-battle result in HammermanLiveDefence.Finish.
	internal int HammermanStage = HammermanEventProgress;
	internal bool HammermanEventCompleted;
	// Battle snapshots must describe Hammerman's event, rather than the Dr. T
	// event selected for the combined test archipelago. Never persisted.
	private bool hammermanBattleSnapshot;

	// A defence the player has started but whose result the server has not
	// settled yet (0 = nothing pending). The patched 30.125 client appends its
	// native battle-log outcome to GoHomeMessage. Login clears an interrupted
	// battle without granting progress. Persisted to distinguish interruptions.
	internal int HammermanPendingStage = 0;

	// Legacy save field; live battles never use a predeclared replay outcome.
	internal bool HammermanPendingWins = false;

	// Current Dr. T stage (1..DrTMaxStage). Everything the client shows or
	// scales — the map badge number, the "Dr. T Stage <n>" name and the level
	// generateDrTerrorLevel builds — comes from the stage node's -(stage+3)
	// subtype, which is built from this number, so it is the only Dr. T state
	// the server owns. Advanced by AttackResultMessage when a stage's
	// headquarters falls; wraps back to stage 1 after stage 7.
	internal int DrTStage = DrTFirstStage;

	// Current War Factory stage (1..GearheartMaxStage), the same server-owned
	// state as DrTStage. The map badge and the in-battle header both read the
	// node's 0x54 field, which EncodeActiveGearheartNode fills from this
	// number. Advanced by AttackResultMessage when the factory's headquarters
	// falls; wraps back to stage 1 after stage 7.
	internal int GearheartStage = GearheartFirstStage;

	// Composite megabase ranking score, the same format the 30.125 client uses
	// (LogicLevel::calculateMegabaseScore): 1000000*level + 1000*destroyed + total.
	internal int MegabaseScore;

	internal long RegistrationTime;

	internal string Region;

	internal int ReportedTimes = 0;

	internal uint TutorialStepsCount = 10u;

	internal long UserID;

	internal string UserToken;

	internal string PPFilePath;

	internal PlayerMapState PlayerMap;

	// The Trader visit the player is currently on (see TraderService). The client
	// holds only the parts it can derive from command 18 plus its own commodity
	// copy, so the server owns the record: start/end, the offer set, the per-slot
	// purchase counters and an unfinished crate opening. Persisted with the save so
	// a restart cannot reroll the shop.
	internal TraderVisit Trader;

	public List<DataSlot> MissionCompleted { get; set; }

	public List<DataSlot> AchievementProgresses { get; set; }

	public List<DataSlot> AchievementClaimed { get; set; }

	public byte[] Encode
	{
		get
		{
			if (homeBaseManager == null)
			{
				Logger.WriteDebug("ClientAvatar.homeBaseManager == null !!!");
			}
			List<byte> list = new List<byte>();
			list.AddLong(UserID);
			list.AddLong(UserID);
			if (EnableAlliance)
			{
				list.AddBool(_Value: true);
				list.AddLong(AllianceId);
				list.AddString(AllianceName);
				list.AddInt(AllianceBadge);
				list.AddInt(AllianceRole);
			}
			else
			{
				list.AddBool(_Value: false);
			}
			list.AddInt(HQLevel);
			list.AddString(AvatarName);
			list.AddString(null);
			list.AddInt(AvatarLevel);
			list.AddInt(AvatarExp);
			list.AddInt(Resource_Diamonds);
			list.AddInt(Resource_Diamonds);
			list.AddInt(0);
			list.AddInt(0);
			list.AddInt(m_vScore);
			list.AddBool(NameSetByUser);
			list.AddInt(CumulativePurchasedDiamonds);
			list.AddInt(NumberOnePosCounter);
			list.AddInt(4);
			list.AddInt(3000001);
			list.AddInt(Cap_Resource1);
			list.AddInt(3000002);
			list.AddInt(Cap_Resource2);
			list.AddInt(3000003);
			list.AddInt(Cap_Resource3);
			list.AddInt(3000004);
			list.AddInt(Cap_Resource4);
			list.AddInt(23);
			list.AddInt(3000001);
			list.AddInt(Resource_Resource1);
			list.AddInt(3000002);
			list.AddInt(Resource_Resource2);
			list.AddInt(3000003);
			list.AddInt(Resource_Resource3);
			list.AddInt(3000004);
			list.AddInt(Resource_Resource4);
			list.AddInt(3000005);
			list.AddInt(Resource_CommonPiece);
			list.AddInt(3000006);
			list.AddInt(Resource_RarePiece);
			list.AddInt(3000007);
			list.AddInt(Resource_EpicPiece);
			list.AddInt(3000008);
			list.AddInt(Resource_CommonPieceIce);
			list.AddInt(3000009);
			list.AddInt(Resource_RarePieceIce);
			list.AddInt(3000010);
			list.AddInt(Resource_EpicPieceIce);
			list.AddInt(3000011);
			list.AddInt(Resource_CommonPieceFire);
			list.AddInt(3000012);
			list.AddInt(Resource_RarePieceFire);
			list.AddInt(3000013);
			list.AddInt(Resource_EpicPieceFire);
			list.AddInt(3000014);
			list.AddInt(Resource_CommonPieceDark);
			list.AddInt(3000015);
			list.AddInt(Resource_RarePieceDark);
			list.AddInt(3000016);
			list.AddInt(Resource_EpicPieceDark);
			list.AddInt(3000017);
			list.AddInt(Resource_PowerStone);
			list.AddInt(3000018);
			list.AddInt(Resource_ProtoPart1);
			list.AddInt(3000019);
			list.AddInt(Resource_ProtoPart2);
			list.AddInt(3000020);
			list.AddInt(Resource_ProtoPart3);
			list.AddInt(3000021);
			list.AddInt(Resource_ProtoPart4);
			list.AddInt(3000022);
			list.AddInt(Resource_Scrap);
			list.AddInt(3000023);
			list.AddInt(Resource_Ticket);
			bool isHammermanTestPlayer = UserID == HammermanTestPlayerId || hammermanBattleSnapshot;
			list.AddRange(BoatsInfo.EncodeDataSlotList());
			list.AddRange(CharacterLevel.EncodeDataSlotList());
			list.AddRange(SpellLevel.EncodeDataSlotList());
			list.AddRange(HeroAbilityLevel.EncodeDataSlotList());
			JObject jObject = JObject.Parse(File.ReadAllText("Config/test_values.json"));
			if (isHammermanTestPlayer)
			{
				// LogicClientAvatar::decode expects a counted list here. Keep the
				// Weapon Lab building-level list at its native field offset even if
				// an old or empty runtime test_values.json is present.
				list.AddInt(0);
			}
			else
			{
				foreach (JToken item in (IEnumerable<JToken>)jObject["OwnHomeDataMessage_test1"])
				{
					int value = (int)item;
					list.AddInt(value);
				}
			}
			list.AddRange(TrapLevel.EncodeDataSlotList());
			JArray home_buildings = homeBaseManager.jsonObject.Value<JArray>("buildings");
			list.AddRange(encodeNecessaryBuildings(home_buildings));
			list.AddRange(ArtifactBoosts.EncodeDataSlotList());
			list.AddRange(BoatLevel.EncodeDataSlotList());
			list.AddInt(0);
			list.AddRange(MissionCompleted.EncodeDataSlotListKeyOnly());
			list.AddRange(AchievementClaimed.EncodeDataSlotListKeyOnly());
			list.AddRange(AchievementProgresses.EncodeDataSlotList());
			if (isHammermanTestPlayer)
			{
				List<byte> configuredAvatarLists = TestValueManager.ReadJToken(jObject["OwnHomeDataMessage_test2A"]);
				if (configuredAvatarLists.Count > 0)
				{
					list.AddRange(configuredAvatarLists);
				}
				else
				{
					// Subscription-expiration and hero-status are separate counted
					// lists in the 30.125 client.
					list.AddInt(0);
					list.AddInt(0);
				}
			}
			else
			{
				list.AddRange(TestValueManager.ReadJToken(jObject["OwnHomeDataMessage_test2A"]));
			}
			list.AddRange(HeroSelectedAbilities.EncodeDataSlotList());
			// The Trader counters are commodities in this same list (17000024..17000031)
			// and the runtime config ships stale ones: a positive pending seed locks the
			// crate button for good, and the purchase counters and the HQ snapshot would
			// describe another player's visit. Every player therefore gets them patched
			// from the visit the server announces with command 18 right after this
			// message. Only the event commodities stay limited to the test player.
			list.AddRange(EncodeCommodityTestValues(jObject["OwnHomeDataMessage_test2B"],
				TraderService.GetCommoditySnapshot(this), isHammermanTestPlayer));
			list.AddInt(17000014);
			list.AddInt(m_vScore);
			list.AddInt(17000022);
			list.AddInt(Commodity_SelectedHero);
			list.AddRange(EnsurePlayerMapState().Encode(this));
			// PlayerMapState already encodes the native map trailer. Historical
			// runtime configs contain the same trailer in ClientAvatar_end; adding
			// it twice shifts the next avatar and EnemyHomeData's routing fields.
			return list.ToArray();
		}
	}

	// Isolate the battle event and visitor fleet from the persistent owner
	// avatar and the combined test archipelago's Dr. T event.
	internal byte[] EncodeHammermanBattleAvatar(HammermanArmyPredictor.Fleet fleet = null)
	{
		var snapshot = (ClientAvatar)MemberwiseClone();
		snapshot.hammermanBattleSnapshot = true;
		if (fleet != null)
		{
			// Hammerman owns the visitor army. The player's selected hero must
			// not become an enemy troop or an available attacker control.
			snapshot.Commodity_SelectedHero = 0;
			snapshot.HeroSelectedAbilities = new List<DataSlot>();
			// Supply the fleet before native loadingFinished / replay recording.
			// The native helper refines this snapshot, but a zero placeholder
			// fleet must never reach the ordinary attack end check during loading.
			snapshot.BoatsInfo = new List<DataSlot>();
			snapshot.BoatLevel = new List<DataSlot>();
			snapshot.CharacterLevel = new List<DataSlot>();
			for (int i = 0; i < fleet.BoatCount; i++)
			{
				snapshot.BoatsInfo.Add(new DataSlot(4000000, 0));
				snapshot.BoatLevel.Add(new DataSlot(28000000, 19));
			}
			foreach (var boat in fleet.Boats)
			{
				snapshot.BoatsInfo[boat.BoatIndex] = new DataSlot(boat.UnitGlobalId, boat.Count);
				if (!snapshot.CharacterLevel.Any(slot => slot.Data == boat.UnitGlobalId))
					snapshot.CharacterLevel.Add(new DataSlot(boat.UnitGlobalId, boat.Level));
			}
		}
		return snapshot.Encode;
	}

	private List<byte> EncodeCommodityTestValues(JToken configuredValues, TraderCommoditySnapshot trader, bool patchEvents)
	{
		if (configuredValues is JArray configuredArray && configuredArray.Count > 0)
		{
			JArray patchedArray = (JArray)configuredArray.DeepClone();
			bool traderPatched = PatchTraderCommodityValues(patchedArray, trader);

			bool eventsPatched = true;
			if (patchEvents)
			{
				// Home selects Dr. T for the combined test archipelago's attack
				// nodes. Battle snapshots select Hammerman so the native helper
				// and event AI use its defence curve and gunboat parameters.
				bool currentEventPatched = PatchCommodityValue(patchedArray, CurrentEventCommodityGlobalId,
					hammermanBattleSnapshot ? HammermanEventIndex : DrTEventIndex);
				bool progressPatched = PatchCommodityValue(patchedArray, CurrentEventProgressCommodityGlobalId, HammermanStage);
				bool seedPatched = PatchCommodityValue(patchedArray, CurrentEventSeedCommodityGlobalId, HammermanEventSeed);
				bool attacksPatched = PatchCommodityValue(patchedArray, CurrentEventAttacksCommodityGlobalId, 0);
				eventsPatched = currentEventPatched && progressPatched && seedPatched && attacksPatched;
			}

			if (eventsPatched)
			{
				if (patchEvents)
				{
					LogToldEventState(patchedArray);
				}
				// The copied runtime config contains an old event seed. An active
				// event with a mismatched positive seed is ended by
				// LogicEventManager::tick before it can replace the type-15 map
				// placeholder with Hammerman's type-14 fleet.
				if (!traderPatched)
				{
					Logger.WriteWarning($"Trader: the runtime test-values array has no Trader commodity (17000024..17000031) " +
						$"for player {UserID}, so the crate and the shop counters keep the values it ships with.");
				}
				return TestValueManager.ReadJToken(patchedArray);
			}
		}

		// A clean checkout has empty test-value arrays, and a config without the event
		// commodities cannot describe the active event. Build the same shape from
		// scratch: two empty hero lists, then the counted custom-commodity list.
		// Encode appends the OldScore and SelectedHero pairs after the ones added
		// here, so the count has to include those two.
		List<int> pairs = new List<int>();
		if (patchEvents)
		{
			pairs.Add(CurrentEventCommodityGlobalId);
			pairs.Add(hammermanBattleSnapshot ? HammermanEventIndex : DrTEventIndex);
			pairs.Add(CurrentEventProgressCommodityGlobalId);
			pairs.Add(HammermanStage);
			pairs.Add(CurrentEventSeedCommodityGlobalId);
			pairs.Add(HammermanEventSeed);
			pairs.Add(CurrentEventAttacksCommodityGlobalId);
			pairs.Add(0);
		}
		AddTraderCommodityPairs(pairs, trader);

		if (patchEvents)
		{
			// The runtime config had no slot for at least one event commodity, so
			// this list is the whole event state the client is about to receive.
			LogToldEventState(new JArray(pairs));
		}

		List<byte> fallback = new List<byte>();
		fallback.AddInt(0);
		fallback.AddInt(0);
		fallback.AddInt(pairs.Count / 2 + 2);
		for (int i = 0; i < pairs.Count; i++)
		{
			fallback.AddInt(pairs[i]);
		}
		return fallback;
	}

	private static bool PatchTraderCommodityValues(JArray values, TraderCommoditySnapshot trader)
	{
		TraderCommoditySnapshot snapshot = trader ?? new TraderCommoditySnapshot();
		bool applied = PatchCommodityValue(values, TraderPendingSeedCommodityGlobalId, (int)snapshot.PendingSeed);
		applied &= PatchCommodityValue(values, TraderPendingCostCommodityGlobalId, snapshot.PendingCost);
		applied &= PatchCommodityValue(values, TraderFreeRewardCommodityGlobalId, snapshot.FreeRolls);
		applied &= PatchCommodityValue(values, TraderOfferTimeCommodityGlobalId, (int)snapshot.OfferTime);
		applied &= PatchCommodityValue(values, TraderSlotPurchaseCommodityGlobalId, snapshot.Purchases0);
		applied &= PatchCommodityValue(values, TraderSlotPurchaseCommodityGlobalId + 1, snapshot.Purchases1);
		applied &= PatchCommodityValue(values, TraderSlotPurchaseCommodityGlobalId + 2, snapshot.Purchases2);
		applied &= PatchCommodityValue(values, TraderOfferHqLevelCommodityGlobalId, snapshot.HqLevel);
		return applied;
	}

	private static void AddTraderCommodityPairs(List<int> pairs, TraderCommoditySnapshot trader)
	{
		TraderCommoditySnapshot snapshot = trader ?? new TraderCommoditySnapshot();
		pairs.Add(TraderPendingSeedCommodityGlobalId);
		pairs.Add((int)snapshot.PendingSeed);
		pairs.Add(TraderPendingCostCommodityGlobalId);
		pairs.Add(snapshot.PendingCost);
		pairs.Add(TraderFreeRewardCommodityGlobalId);
		pairs.Add(snapshot.FreeRolls);
		pairs.Add(TraderOfferTimeCommodityGlobalId);
		pairs.Add((int)snapshot.OfferTime);
		pairs.Add(TraderSlotPurchaseCommodityGlobalId);
		pairs.Add(snapshot.Purchases0);
		pairs.Add(TraderSlotPurchaseCommodityGlobalId + 1);
		pairs.Add(snapshot.Purchases1);
		pairs.Add(TraderSlotPurchaseCommodityGlobalId + 2);
		pairs.Add(snapshot.Purchases2);
		pairs.Add(TraderOfferHqLevelCommodityGlobalId);
		pairs.Add(snapshot.HqLevel);
	}

	// Called when the player survives a Hammerman Strikes Back wave. Waves are
	// cleared in order, so the next defence starts one wave higher.
	internal void AdvanceHammermanStage()
	{
		if (HammermanStage < HammermanMaxStage)
		{
			HammermanStage++;
		}
		else
		{
			HammermanEventCompleted = true;
		}
	}

	// Called when a Dr. T stage is cleared (its headquarters fell). The event is
	// a 7-stage cycle, so stage 7 wraps back to stage 1.
	internal void AdvanceDrTStage()
	{
		DrTStage = DrTStage >= DrTMaxStage ? DrTFirstStage : DrTStage + 1;
	}

	// Called when a War Factory stage is cleared (the factory's headquarters
	// fell). Played as the same 7-stage cycle as Dr. T.
	internal void AdvanceGearheartStage()
	{
		GearheartStage = GearheartStage >= GearheartMaxStage ? GearheartFirstStage : GearheartStage + 1;
	}

	// The wave a client draws is commodity 17000005 and nothing else carries it:
	// LogicHammermanAttackHelper (the Defend panel's fleet) and
	// PlayerMapItem::updateFrame (the map badge) both read the event progress out
	// of the avatar this blob fills. Print the pairs that are going out, read back
	// from the list that is actually encoded, so a panel showing the wrong wave
	// can be told apart from a server that never sent that wave.
	private void LogToldEventState(JArray values)
	{
		Logger.Write($"[Hammerman] telling client {UserID}: " +
			$"event {ReportCommodityValue(values, CurrentEventCommodityGlobalId)} (commodity {CurrentEventCommodityGlobalId}), " +
			$"wave {ReportCommodityValue(values, CurrentEventProgressCommodityGlobalId)} (commodity {CurrentEventProgressCommodityGlobalId}, the wave the fleet panel draws), " +
			$"seed {ReportCommodityValue(values, CurrentEventSeedCommodityGlobalId)} (commodity {CurrentEventSeedCommodityGlobalId}), " +
			$"attacks {ReportCommodityValue(values, CurrentEventAttacksCommodityGlobalId)} (commodity {CurrentEventAttacksCommodityGlobalId}).");
	}

	private static string ReportCommodityValue(JArray values, int commodityGlobalId)
	{
		for (int i = 0; i < values.Count - 1; i++)
		{
			if (values[i].Type != JTokenType.Integer || values[i].Value<int>() != commodityGlobalId)
			{
				continue;
			}

			for (int j = i + 1; j < values.Count; j++)
			{
				if (values[j].Type == JTokenType.Integer)
				{
					return values[j].ToString();
				}
			}
		}
		return "<absent>";
	}

	private static bool PatchCommodityValue(JArray values, int commodityGlobalId, int value)
	{
		for (int i = 0; i < values.Count - 1; i++)
		{
			if (values[i].Type != JTokenType.Integer || values[i].Value<int>() != commodityGlobalId)
			{
				continue;
			}

			for (int j = i + 1; j < values.Count; j++)
			{
				if (values[j].Type == JTokenType.Integer)
				{
					values[j] = value;
					return true;
				}
			}
		}
		return false;
	}

	public string SaveToJSON
	{
		get
		{
			JObject value = new JObject
			{
				{ "avatar_id", UserID },
				{ "avatar_name", AvatarName },
				{ "gems", Resource_Diamonds },
				{ "avatar_level", AvatarLevel },
				{ "avatar_trophies", m_vScore }
			};
			return JsonConvert.SerializeObject(value, Formatting.Indented);
		}
	}

	public string SaveTOJSONHBVer
	{
		get
		{
			JObject jObject = new JObject
			{
				{ "PlayerID", UserID },
				{ "PlayerName", AvatarName },
				{ "AccountBanned", AccountBanned },
				{ "AccountBanTime", AccountBanTime },
				{ "AccountBanReason", AccountBanReason },
				{ "IsAdmin", IsAdmin },
				{ "HQLevel", HQLevel },
				{ "Level", AvatarLevel },
				{ "Exp", AvatarExp },
				{ "WarFactoryArtifactType", WarFactoryArtifactType },
				{ "VictoryPoint", m_vScore },
				{ "NameSetByUser", NameSetByUser },
				{ "CumulativePurchasedDiamonds", CumulativePurchasedDiamonds },
				{ "NumberOnePosCounter", NumberOnePosCounter },
				{ "MegabaseCompletedStageCount", MegabaseCompletedStageCount },
				{ "MegabaseScore", MegabaseScore },
				{ "HammermanStage", HammermanStage },
				{ "HammermanEventCompleted", HammermanEventCompleted },
				{ "HammermanPendingStage", HammermanPendingStage },
				{ "HammermanPendingWins", HammermanPendingWins },
				{ "DrTStage", DrTStage },
				{ "GearheartStage", GearheartStage },
				{ "Trader", (Trader ?? new TraderVisit()).Save() },
				{ "RegistrationTime", RegistrationTime },
				{ "Layout", Layout },
				{ "LastHBCheatCommand", LastHBCheatCommand },
				{ "Commodity_SelectedHero", Commodity_SelectedHero },
				{ "EnableAlliance", EnableAlliance },
				{ "AllianceId", AllianceId },
				{ "AllianceName", AllianceName },
				{ "AllianceRole", AllianceRole },
				{ "AllianceBadge", AllianceBadge },
				{
					"Boats",
					BoatsInfo.SaveDataSlotList()
				},
				{
					"BoatLevel",
					BoatLevel.SaveDataSlotList()
				},
				{
					"MissionCompleted",
					MissionCompleted.SaveDataSlotList()
				},
				{
					"CharacterLevel",
					CharacterLevel.SaveDataSlotList()
				},
				{
					"SpellLevel",
					SpellLevel.SaveDataSlotList()
				},
				{
					"HeroAbilityLevel",
					HeroAbilityLevel.SaveDataSlotList()
				},
				{
					"TrapLevel",
					TrapLevel.SaveDataSlotList()
				},
				{
					"ArtifactBoosts",
					ArtifactBoosts.SaveDataSlotList()
				},
				{
					"HeroSelectedAbilities",
					HeroSelectedAbilities.SaveDataSlotList()
				},
				{
					"Resources",
					new JObject
					{
						{ "Diamond", Resource_Diamonds },
						{ "Gold", Resource_Resource1 },
						{ "Wood", Resource_Resource2 },
						{ "Stone", Resource_Resource3 },
						{ "Iron", Resource_Resource4 },
						{ "CommonPiece", Resource_CommonPiece },
						{ "RarePiece", Resource_RarePiece },
						{ "EpicPiece", Resource_EpicPiece },
						{ "CommonPieceIce", Resource_CommonPieceIce },
						{ "RarePieceIce", Resource_RarePieceIce },
						{ "EpicPieceIce", Resource_EpicPieceIce },
						{ "CommonPieceFire", Resource_CommonPieceFire },
						{ "RarePieceFire", Resource_RarePieceFire },
						{ "EpicPieceFire", Resource_EpicPieceFire },
						{ "CommonPieceDark", Resource_CommonPieceDark },
						{ "RarePieceDark", Resource_RarePieceDark },
						{ "EpicPieceDark", Resource_EpicPieceDark },
						{ "PowerStone", Resource_PowerStone },
						{ "ProtoPart1", Resource_ProtoPart1 },
						{ "ProtoPart2", Resource_ProtoPart2 },
						{ "ProtoPart3", Resource_ProtoPart3 },
						{ "ProtoPart4", Resource_ProtoPart4 },
						{ "Scrap", Resource_Scrap },
						{ "Ticket", Resource_Ticket }
					}
				},
				{
					"ResourceCaps",
					new JObject
					{
						{ "Gold", Cap_Resource1 },
						{ "Wood", Cap_Resource2 },
						{ "Stone", Cap_Resource3 },
						{ "Iron", Cap_Resource4 }
					}
				},
				{
					"PlayerMap",
					EnsurePlayerMapState().Save()
				}
			};
			return jObject.ToString();
		}
	}

	public ClientAvatar()
	{
		AchievementProgresses = new List<DataSlot>();
		AchievementClaimed = new List<DataSlot>();
	}

	public ClientAvatar(long id, string token, HomeBaseManager homeBaseManager)
		: this()
	{
		Random random = new Random();
		this.homeBaseManager = homeBaseManager;
		UserID = id;
		HighID = (int)(id >> 32);
		LowID = (int)(id & 0xFFFFFFFFu);
		UserToken = token;
		CurrentHomeId = id;
		AvatarLevel = Convert.ToInt32(ConfigurationManager.AppSettings["startingLevel"]);
		AvatarExp = Convert.ToInt32(ConfigurationManager.AppSettings["startingExp"]);
		Resource_Diamonds = Convert.ToInt32(ConfigurationManager.AppSettings["startingGems"]);
		m_vScore = ((ConfigurationManager.AppSettings["startingTrophies"] == "random") ? random.Next(1500, 2000) : Convert.ToInt32(ConfigurationManager.AppSettings["startingTrophies"]));
		AvatarName = ConfigurationManager.AppSettings["startingName"];
	}

	public int refreshBoatLevel()
	{
		JArray jArray = homeBaseManager.jsonObject.Value<JArray>("buildings");
		int num = 0;
		for (int i = 0; i < jArray.Count; i++)
		{
			if (jArray[i].Value<int>("data") == 1000017)
			{
				int num2 = jArray[i].Value<int>("lvl");
				int index = jArray[i].Value<int>("boat_index");
				Logger.WriteDebug($"找到登陆艇在home_buildings，level = {num2}");
				BoatLevel[index].Value = num2;
				num++;
			}
		}
		Logger.WriteDebug("已经刷新登陆艇等级，与homeBaseManager同步");
		return num;
	}

	public int refreshHQLevel()
	{
		JArray jArray = homeBaseManager.jsonObject.Value<JArray>("buildings");
		for (int i = 0; i < jArray.Count; i++)
		{
			if (jArray[i].Value<int>("data") == 1000000)
			{
				HQLevel = jArray[i].Value<int>("lvl");
			}
		}
		Logger.WriteDebug($"已经刷新司令部等级，与homeBaseManager同步，当前 HQLevel = {HQLevel}。");
		return HQLevel;
	}

	public void refreshArtifactBoosts()
	{
		ArtifactBoosts = new List<DataSlot>();
		JArray jArray = homeBaseManager.jsonObject.Value<JArray>("buildings");
		int[] array = new int[12]
		{
			1000012, 1000013, 1000014, 1000039, 1000040, 1000041, 1000042, 1000043, 1000044, 1000045,
			1000046, 1000047
		};
		for (int i = 0; i < jArray.Count; i++)
		{
			if (jArray[i]["artifact"] != null)
			{
				int global_id = 30000000 + jArray[i]["artifact"].Value<int>("a");
				int num = jArray[i]["artifact"].Value<int>("b");
				bool flag = jArray[i]["artifact"].Value<int>("t") > 0;
				ArtifactBoosts.SetValueByGlobalID(global_id, ArtifactBoosts.GetValueByGlobalID(global_id) + num * ((!flag) ? 1 : 2));
			}
		}
		Logger.WriteDebug(ArtifactBoosts.StringInfo());
	}

	public void refreshBoatUnitDisplay()
	{
		JArray jArray = homeBaseManager.jsonObject.Value<JArray>("buildings");
		for (int i = 0; i < jArray.Count; i++)
		{
			if (jArray[i].Value<int>("data") == 1000017)
			{
				int index = jArray[i].Value<int>("boat_index");
				jArray[i]["units"] = new JArray
				{
					new JArray
					{
						BoatsInfo[index].Data,
						BoatsInfo[index].Value
					}
				};
			}
		}
		Logger.WriteDebug("已将 home的登陆艇的units 和 pp的BoatsInfo同步。");
	}

	public void refreshResourceCapacity()
	{
		int[] resourceCapacity = homeBaseManager.getResourceCapacity();
		Logger.WriteDebug("已将pp里的Cap和home里的同步。");
		Logger.WriteDebug($"Caps: [{resourceCapacity[0]},{resourceCapacity[1]},{resourceCapacity[2]},{resourceCapacity[3]},{resourceCapacity[4]}]");
		Cap_Resource1 = resourceCapacity[1];
		Cap_Resource2 = resourceCapacity[2];
		Cap_Resource3 = resourceCapacity[3];
		Cap_Resource4 = resourceCapacity[4];
	}

	public void refreshTrapLevel()
	{
		JArray jArray = (JArray)homeBaseManager.jsonObject["traps"];
		for (int i = 0; i < jArray.Count; i++)
		{
			jArray[i]["lvl"] = TrapLevel.GetValueByGlobalID(jArray[i].Value<int>("data"));
		}
	}

	public static List<byte> encodeNecessaryBuildings(JArray home_buildings)
	{
		List<byte> list = new List<byte>();
		JArray jArray = new JArray
		{
			new JObject
			{
				{ "global_id", 1000066 },
				{ "value", 0 }
			},
			new JObject
			{
				{ "global_id", 1000102 },
				// Hero Boat. LogicHeroManager::isHeroBoatReady requires
				// getBuildingLevel(heroBoat) > 1, i.e. a repaired boat, and the Trader
				// never spawns without it. A player who has no hero-boat row at all is
				// treated as repaired here; the login fix in OwnHomeDataMessage puts
				// the real building (level 1 -> value 2) into the home as well.
				{ "value", 2 }
			},
			new JObject
			{
				{ "global_id", 1000015 },
				{ "value", 1 }
			},
			new JObject
			{
				{ "global_id", 1000011 },
				{ "value", 0 }
			},
			new JObject
			{
				{ "global_id", 1000010 },
				{ "value", 1 }
			}
		};
		List<byte> list2 = new List<byte>();
		for (int i = 0; i < home_buildings.Count; i++)
		{
			int num = home_buildings[i].Value<int>("data");
			int num2 = home_buildings[i].Value<int>("lvl") + 1;
			for (int j = 0; j < jArray.Count; j++)
			{
				if (jArray[j].Value<int>("global_id") == num)
				{
					jArray[j]["value"] = num2;
				}
			}
		}
		list.AddRange(DataSlotList.LoadDataSlotList(jArray).EncodeDataSlotList());
		return list;
	}

	public void LoadFromJSON(string jsonString)
	{
		JObject jObject = JObject.Parse(jsonString);
		UserID = jObject["avatar_id"].ToObject<long>();
		AvatarName = jObject["avatar_name"].ToObject<string>();
		AvatarLevel = jObject["avatar_level"].ToObject<int>();
		m_vScore = jObject["avatar_trophies"].ToObject<int>();
		Resource_Diamonds = jObject["gems"].ToObject<int>();
	}

	public void LoadFromJSONHBSimple(long id, string token)
	{
		PPFilePath = $"Saves/pp/{id}.json";
		JObject jObject;
		try
		{
			string json = File.ReadAllText(PPFilePath);
			jObject = JObject.Parse(json);
		}
		catch (JsonReaderException)
		{
			string json = File.ReadAllText("Gamefiles/starting_pp.json");
			jObject = JObject.Parse(json);
			jObject["AccountBanned"] = true;
			jObject["AccountBanTime"] = 0;
			jObject["AccountBanReason"] = "账号文件已损坏！";
		}
		catch (FileNotFoundException)
		{
			string json = File.ReadAllText("Gamefiles/starting_pp.json");
			jObject = JObject.Parse(json);
			jObject["AccountBanned"] = true;
			jObject["AccountBanTime"] = 0;
			jObject["AccountBanReason"] = "";
		}
		UserID = jObject.Value<long>("PlayerID");
		AvatarName = jObject.Value<string>("PlayerName");
		AccountBanned = jObject.Value<bool>("AccountBanned");
		AccountBanTime = jObject.Value<long>("AccountBanTime");
		AccountBanReason = jObject.Value<string>("AccountBanReason");
		IsAdmin = jObject.Value<bool>("IsAdmin");
		HQLevel = jObject.Value<int>("HQLevel");
		AvatarLevel = jObject.Value<int>("Level");
		AvatarExp = jObject.Value<int>("Exp");
		WarFactoryArtifactType = jObject.Value<int>("WarFactoryArtifactType");
		m_vScore = jObject.Value<int>("VictoryPoint");
		NameSetByUser = jObject.Value<bool>("NameSetByUser");
		CumulativePurchasedDiamonds = jObject.Value<int>("CumulativePurchasedDiamonds");
		NumberOnePosCounter = jObject.Value<int>("NumberOnePosCounter");
		MegabaseCompletedStageCount = jObject.Value<int>("MegabaseCompletedStageCount");
		// Older saves have no MegabaseScore — derive one from the completed stage
		// count so they still appear in the megabase rankings with a sane value.
		MegabaseScore = jObject.Value<int?>("MegabaseScore")
			?? Level.calculateMegabaseScore(MegabaseCompletedStageCount, 0, 0);
		// Saves written before Hammerman Strikes Back progression existed start on
		// wave 1, which is what the event commodity used to be hardcoded to.
		HammermanStage = jObject.Value<int?>("HammermanStage") ?? HammermanEventProgress;
		HammermanEventCompleted = jObject.Value<bool?>("HammermanEventCompleted") ?? false;
		if (HammermanStage < HammermanEventProgress || HammermanStage > HammermanMaxStage)
		{
			HammermanStage = HammermanEventProgress;
		}
		// Defence that was in flight when the save was last written. Anything
		// outside the current wave is stale and gets dropped.
		HammermanPendingStage = jObject.Value<int?>("HammermanPendingStage") ?? 0;
		if (HammermanPendingStage < HammermanEventProgress || HammermanPendingStage > HammermanMaxStage)
		{
			HammermanPendingStage = 0;
		}
		HammermanPendingWins = HammermanPendingStage > 0 && (jObject.Value<bool?>("HammermanPendingWins") ?? false);
		// Saves written before Dr. T progression existed start on stage 1, which
		// is what the stage node's subtype is otherwise hardcoded to.
		DrTStage = jObject.Value<int?>("DrTStage") ?? DrTFirstStage;
		if (DrTStage < DrTFirstStage || DrTStage > DrTMaxStage)
		{
			DrTStage = DrTFirstStage;
		}
		// Same defaulting for the War Factory as for Dr. T above.
		GearheartStage = jObject.Value<int?>("GearheartStage") ?? GearheartFirstStage;
		if (GearheartStage < GearheartFirstStage || GearheartStage > GearheartMaxStage)
		{
			GearheartStage = GearheartFirstStage;
		}
		// The wave is the whole event state a player can see: the fleet panel and
		// the map badge are both drawn from commodity 17000005, so a save whose
		// value the server did not pick up is indistinguishable from a client that
		// ignored it. Say which file was read and what it held.
		if (UserID == HammermanTestPlayerId)
		{
			Logger.Write($"[Hammerman] {PPFilePath}: loaded wave {HammermanStage} for player {UserID} " +
				$"(pending wave {HammermanPendingStage}, declared {(HammermanPendingWins ? "held" : "lost")}).");
			Logger.Write($"[DrT] {PPFilePath}: loaded stage {DrTStage} for player {UserID}.");
			Logger.Write($"[Gearheart] {PPFilePath}: loaded stage {GearheartStage} for player {UserID}.");
		}
		// Saves written before the Trader existed have no visit; EnsureVisit rolls one
		// on the next login.
		Trader = TraderVisit.Load(jObject["Trader"]);
		RegistrationTime = jObject.Value<long>("RegistrationTime");
		Layout = jObject.Value<string>("Layout");
		LastHBCheatCommand = jObject.Value<string>("LastHBCheatCommand");
		Commodity_SelectedHero = jObject.Value<int>("Commodity_SelectedHero");
		EnableAlliance = jObject.Value<bool>("EnableAlliance");
		AllianceId = jObject.Value<long>("AllianceId");
		AllianceName = jObject.Value<string>("AllianceName");
		AllianceRole = jObject.Value<int>("AllianceRole");
		AllianceBadge = jObject.Value<int>("AllianceBadge");
		// Reconcile membership against the authoritative roster (alliances.json): the
		// saved fields can be stale (kicked / promoted / disbanded while offline) and
		// AllianceId historically wasn't persisted, leaving it 0 for real members — which
		// made Leave/Edit/Kick/Role no-op (they look up Get(av.AllianceId)).
		Alliance reconciledAlliance = AllianceManager.FindByMember(UserID);
		if (reconciledAlliance != null)
		{
			AllianceMember reconciledMember = reconciledAlliance.GetMember(UserID);
			AllianceId = reconciledAlliance.AllianceId;
			AllianceName = reconciledAlliance.AllianceName;
			AllianceBadge = reconciledAlliance.AllianceBadge;
			AllianceRole = reconciledMember.Role;
			EnableAlliance = true;
		}
		else
		{
			AllianceId = 0L;
			AllianceName = null;
			AllianceRole = 0;
			EnableAlliance = false;
		}
		BoatsInfo = DataSlotList.LoadDataSlotList(jObject.Value<JArray>("Boats"));
		BoatLevel = DataSlotList.LoadDataSlotList(jObject.Value<JArray>("BoatLevel"));
		MissionCompleted = DataSlotList.LoadDataSlotList(jObject.Value<JArray>("MissionCompleted"));
		CharacterLevel = DataSlotList.LoadDataSlotList(jObject.Value<JArray>("CharacterLevel"));
		SpellLevel = DataSlotList.LoadDataSlotList(jObject.Value<JArray>("SpellLevel"));
		HeroAbilityLevel = DataSlotList.LoadDataSlotList(jObject.Value<JArray>("HeroAbilityLevel"));
		TrapLevel = DataSlotList.LoadDataSlotList(jObject.Value<JArray>("TrapLevel"));
		ArtifactBoosts = DataSlotList.LoadDataSlotList(jObject.Value<JArray>("ArtifactBoosts"));
		HeroSelectedAbilities = DataSlotList.LoadDataSlotList(jObject.Value<JArray>("HeroSelectedAbilities"));
		Resource_Diamonds = jObject["Resources"].Value<int>("Diamond");
		Resource_Resource1 = jObject["Resources"].Value<int>("Gold");
		Resource_Resource2 = jObject["Resources"].Value<int>("Wood");
		Resource_Resource3 = jObject["Resources"].Value<int>("Stone");
		Resource_Resource4 = jObject["Resources"].Value<int>("Iron");
		Resource_CommonPiece = jObject["Resources"].Value<int>("CommonPiece");
		Resource_RarePiece = jObject["Resources"].Value<int>("RarePiece");
		Resource_EpicPiece = jObject["Resources"].Value<int>("EpicPiece");
		Resource_CommonPieceIce = jObject["Resources"].Value<int>("CommonPieceIce");
		Resource_RarePieceIce = jObject["Resources"].Value<int>("RarePieceIce");
		Resource_EpicPieceIce = jObject["Resources"].Value<int>("EpicPieceIce");
		Resource_CommonPieceFire = jObject["Resources"].Value<int>("CommonPieceFire");
		Resource_RarePieceFire = jObject["Resources"].Value<int>("RarePieceFire");
		Resource_EpicPieceFire = jObject["Resources"].Value<int>("EpicPieceFire");
		Resource_CommonPieceDark = jObject["Resources"].Value<int>("CommonPieceDark");
		Resource_RarePieceDark = jObject["Resources"].Value<int>("RarePieceDark");
		Resource_EpicPieceDark = jObject["Resources"].Value<int>("EpicPieceDark");
		Resource_PowerStone = jObject["Resources"].Value<int>("PowerStone");
		Resource_ProtoPart1 = jObject["Resources"].Value<int>("ProtoPart1");
		Resource_ProtoPart2 = jObject["Resources"].Value<int>("ProtoPart2");
		Resource_ProtoPart3 = jObject["Resources"].Value<int>("ProtoPart3");
		Resource_ProtoPart4 = jObject["Resources"].Value<int>("ProtoPart4");
		Resource_Scrap = jObject["Resources"].Value<int>("Scrap");
		Resource_Ticket = jObject["Resources"].Value<int>("Ticket");
		if (jObject.Property("ResourceCaps") == null)
		{
			Cap_Resource1 = 0;
			Cap_Resource2 = 0;
			Cap_Resource3 = 0;
			Cap_Resource4 = 0;
		}
		else
		{
			Cap_Resource1 = jObject["ResourceCaps"].Value<int>("Gold");
			Cap_Resource2 = jObject["ResourceCaps"].Value<int>("Wood");
			Cap_Resource3 = jObject["ResourceCaps"].Value<int>("Stone");
			Cap_Resource4 = jObject["ResourceCaps"].Value<int>("Iron");
		}
		if (BoatsInfo.Count != 8)
		{
			Logger.WriteWarning("在从JSON加载ClientAvatar时，检测到BoatsInfo长度不为8！");
		}
		PlayerMap = PlayerMapState.LoadOrCreate(jObject, homeBaseManager, UserID);
	}

	internal PlayerMapState EnsurePlayerMapState()
	{
		if (PlayerMap == null)
		{
			PlayerMap = PlayerMapState.LoadOrCreate(new JObject(), homeBaseManager, UserID);
		}
		return PlayerMap;
	}

	public void InitializeAccountCreationDate()
	{
		m_vAccountCreationDate = DateTime.Now;
		RegistrationTime = TimeManager.getLocalTimeStamp();
	}

	public void SetName(string name)
	{
		AvatarName = name;
		if (m_vnameChosenByUser == 1)
		{
			m_vNameChangingLeft = 1;
		}
		else
		{
			m_vNameChangingLeft = 2;
		}
		TutorialStepsCount = 13u;
	}

	public void CalculateAvatarExp()
	{
		while (AvatarExp >= ((ExperienceLevels)CSVManager.Tables.GetWithGlobalID(11000000 + AvatarLevel - 1)).ExpPoints)
		{
			AvatarExp -= ((ExperienceLevels)CSVManager.Tables.GetWithGlobalID(11000000 + AvatarLevel - 1)).ExpPoints;
			AvatarLevel++;
		}
	}

	public void BanPlayer(string reason = "")
	{
		AccountBanned = true;
		AccountBanTime = 0L;
		AccountBanReason = reason;
	}

	public void BanPlayer(int banSeconds, string reason = "")
	{
		AccountBanned = true;
		AccountBanTime = TimeManager.getLocalTimeStamp() + banSeconds;
		AccountBanReason = reason;
	}

	public void BanPlayer(DateTime banTime, string reason = "")
	{
		AccountBanned = true;
		AccountBanTime = TimeManager.getTimeStampByDateTime(banTime);
		AccountBanReason = reason;
	}

	public void UnbanPlayer()
	{
		AccountBanned = false;
		AccountBanTime = 0L;
		AccountBanReason = "";
	}
}
