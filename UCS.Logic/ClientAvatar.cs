using System;
using System.Collections.Generic;
using System.IO;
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
	private const long HammermanTestPlayerId = 100026L;

	// internal: the Hammerman replay machinery (HammermanArmyPredictor /
	// HammermanEventManager) resolves the same events.csv row the panel is
	// generated from.
	internal const int HammermanEventIndex = 7;

	private const int HammermanEventProgress = 1;

	private const int HammermanEventSeed = 522;

	private const int CurrentEventCommodityGlobalId = 17000004;

	private const int CurrentEventProgressCommodityGlobalId = 17000005;

	private const int CurrentEventSeedCommodityGlobalId = 17000008;

	private const int CurrentEventAttacksCommodityGlobalId = 17000020;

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

	// Hammerman Strikes Back live defence: the current wave (1..7, commodity
	// 17000005 and the event map node's progress) and whether an armed,
	// unsettled defence is outstanding (armed on Defend, settled on the next
	// GoHome / login / Defend press — 30.125 reports no battle result).
	internal int HammermanStage = HammermanEventProgress;

	internal bool HammermanAttackArmed;

	internal long RegistrationTime;

	internal string Region;

	internal int ReportedTimes = 0;

	internal uint TutorialStepsCount = 10u;

	internal long UserID;

	internal string UserToken;

	internal string PPFilePath;

	internal PlayerMapState PlayerMap;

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
			bool isHammermanTestPlayer = UserID == HammermanTestPlayerId;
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
			// (gid, value) pairs like DataSlot encode, but the value is clamped
			// to the tier target from achievements.csv (see Achievements.cs).
			list.AddRange(Achievements.EncodeProgress(AchievementProgresses));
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
			if (isHammermanTestPlayer)
			{
				list.AddRange(EncodeHammermanEventTestValues(jObject["OwnHomeDataMessage_test2B"]));
			}
			else
			{
				list.AddRange(TestValueManager.ReadJToken(jObject["OwnHomeDataMessage_test2B"]));
			}
			list.AddInt(17000014);
			list.AddInt(m_vScore);
			list.AddInt(17000022);
			list.AddInt(Commodity_SelectedHero);
			if (isHammermanTestPlayer)
			{
				Logger.WriteDebug($"Hammerman Strikes Back: encoded active Monday event 7, stage {HammermanStage}, and recurrence seed 522 for player 100026.");
			}
			list.AddRange(EnsurePlayerMapState().Encode(this));
			list.AddRange(TestValueManager.ReadJToken(jObject["ClientAvatar_end"]));
			return list.ToArray();
		}
	}

	// The attacker of the LIVE Hammerman defence (24107, HammermanDefendHomeDataMessage).
	// The client patch patchLibgHammermanLiveBattle keys on this id: when
	// loadDirectAttackState loads an attacker whose LogicLong id has BOTH halves
	// 0x48414Dxx (equal halves, so the check is word-order-free), the byte xx is a
	// MODE: bit 0 runs
	// LogicHammermanAttackHelper::setHammermanAttackDataToAvatar on the attacker,
	// bit 1 starts the event AI (LogicGameMode::startHammermanAttack); every step
	// is logged to logcat (tag HBSLIVE). A real player is never attacked by an
	// avatar with this id.
	internal static long HammermanAttackerIdFor(int mode)
	{
		uint half = (uint)(0x48414D00 | (mode & 0xFF));
		return ((long)half << 32) | half;
	}

	private const int HammermanLandingShipDataId = 28000000;

	private const int HammermanLandingShipLevel = 19;

	private const int HammermanEmptyBoatUnitId = 4000000;

	// A shallow copy of this avatar encoded as Hammerman: the magic id, his name,
	// no alliance, and the predicted fleet in the three boat lists. The boat
	// lists hold EXACTLY fleet.BoatCount slots because setHammermanAttackDataToAvatar
	// rewrites them by index (commodityCountSetHelperBoatTroops(i, unit, count),
	// setCommodityBoatLevelHelper(i, 19)) and must find every slot it writes;
	// pre-filling them with the predicted fleet (the same LogicHammermanAttackHelper
	// math, panel-verified) also keeps the attacker sane if the helper ever skips.
	internal byte[] EncodeHammermanAttacker(HammermanArmyPredictor.Fleet fleet, int mode)
	{
		var boats = new List<DataSlot>();
		var boatLevels = new List<DataSlot>();
		var levels = new List<DataSlot>();
		int next = 0;
		for (int i = 0; i < fleet.BoatCount; i++)
		{
			HammermanArmyPredictor.FleetBoat boat = null;
			if (next < fleet.Boats.Count && fleet.Boats[next].BoatIndex == i)
			{
				boat = fleet.Boats[next++];
			}
			boats.Add(new DataSlot(boat != null ? boat.UnitGlobalId : HammermanEmptyBoatUnitId, boat != null ? boat.Count : 0));
			boatLevels.Add(new DataSlot(HammermanLandingShipDataId, HammermanLandingShipLevel));
			if (boat != null && !levels.Exists(slot => slot.Data == boat.UnitGlobalId))
			{
				levels.Add(new DataSlot(boat.UnitGlobalId, boat.Level));
			}
		}

		var attacker = (ClientAvatar)MemberwiseClone();
		attacker.UserID = HammermanAttackerIdFor(mode);
		attacker.AvatarName = "Lt. Hammerman";
		attacker.EnableAlliance = false;
		attacker.BoatsInfo = boats;
		attacker.BoatLevel = boatLevels;
		attacker.CharacterLevel = levels;
		return attacker.Encode;
	}

	private List<byte> EncodeHammermanEventTestValues(JToken configuredValues)
	{
		if (configuredValues is JArray configuredArray)
		{
			JArray patchedArray = (JArray)configuredArray.DeepClone();
			bool currentEventPatched = PatchCommodityValue(patchedArray, CurrentEventCommodityGlobalId, HammermanEventIndex);
			bool progressPatched = PatchCommodityValue(patchedArray, CurrentEventProgressCommodityGlobalId, HammermanStage);
			bool seedPatched = PatchCommodityValue(patchedArray, CurrentEventSeedCommodityGlobalId, HammermanEventSeed);
			bool attacksPatched = PatchCommodityValue(patchedArray, CurrentEventAttacksCommodityGlobalId, 0);
			if (currentEventPatched && progressPatched && seedPatched && attacksPatched)
			{
				// The copied runtime config contains an old event seed. An active
				// event with a mismatched positive seed is ended by
				// LogicEventManager::tick before it can replace the type-15 map
				// placeholder with Hammerman's type-14 fleet.
				return TestValueManager.ReadJToken(patchedArray);
			}
		}

		// A clean checkout has empty test-value arrays. Emit two empty hero
		// lists and a six-entry custom-commodity list. Encode appends the
		// OldScore and SelectedHero entries after these first four pairs.
		List<byte> fallback = new List<byte>();
		fallback.AddInt(0);
		fallback.AddInt(0);
		fallback.AddInt(6);
		fallback.AddInt(CurrentEventCommodityGlobalId);
		fallback.AddInt(HammermanEventIndex);
		fallback.AddInt(CurrentEventProgressCommodityGlobalId);
		fallback.AddInt(HammermanStage);
		fallback.AddInt(CurrentEventSeedCommodityGlobalId);
		fallback.AddInt(HammermanEventSeed);
		fallback.AddInt(CurrentEventAttacksCommodityGlobalId);
		fallback.AddInt(0);
		return fallback;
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
				{ "HammermanStage", HammermanStage },
				{ "HammermanAttackArmed", HammermanAttackArmed },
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
					"AchievementClaimed",
					AchievementClaimed.SaveDataSlotList()
				},
				{
					"AchievementProgresses",
					AchievementProgresses.SaveDataSlotList()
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
				{ "value", 1 }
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
		// Live-defence stage: clamp into 1..7 so a hand-edited or stale save
		// can't push the event node subtype out of the client's table.
		int savedHammermanStage = jObject.Value<int?>("HammermanStage") ?? HammermanEventProgress;
		HammermanStage = Math.Max(HammermanEventProgress, Math.Min(HammermanDefence.MaxStage, savedHammermanStage));
		HammermanAttackArmed = jObject.Value<bool?>("HammermanAttackArmed") ?? false;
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
		AchievementClaimed = DataSlotList.LoadDataSlotList(jObject.Value<JArray>("AchievementClaimed"));
		AchievementProgresses = DataSlotList.LoadDataSlotList(jObject.Value<JArray>("AchievementProgresses"));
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
		PlayerMap = PlayerMapState.LoadOrCreate(jObject, homeBaseManager);
	}

	internal PlayerMapState EnsurePlayerMapState()
	{
		if (PlayerMap == null)
		{
			PlayerMap = PlayerMapState.LoadOrCreate(new JObject(), homeBaseManager);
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
