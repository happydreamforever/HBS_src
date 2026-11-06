using System;
using System.Collections.Generic;
using System.IO;
using Newtonsoft.Json.Linq;
using UCS.Core;
using UCS.Files.CSV_Logic;
using UCS.Helpers;

namespace UCS.Logic.Manager;

public class NewBaseGenerator
{
	private const int TRY_LIMIT = 1000;

	private static Random rand;

	private Dictionary<string, int[,]> AllPatterns;

	private int[,] csvData;

	private int InitialGridCount;

	private JObject config;

	private JObject DefenseValueConfig;

	private string LevelLayout;

	private int InitialDefenseValue;

	private double Difficulty;

	private int HQLevel = 1;

	private int HQLevelOffset = 0;

	private double HQLevelBinomialP = 1.0;

	private int BlockingMask = 0;

	private int GridWidth = 44;

	private int GridHeight = 44;

	private bool ProceduralIsland = false;

	private int Seed = -1;

	private int BoostBuildingHP;

	private int BoostBuildingDamage;

	private JArray GameObjectList = new JArray();

	private JArray PreloadedGameObjects = new JArray();

	private JArray Patterns = new JArray();

	private JArray MustIncludedGameObjects = new JArray();

	private double MineDensity;

	private double BoomMineDensity;

	private double ShockMineDensity;

	private int SupplyCount;

	private int ObstacleCount;

	private double DefenseValuePatternPercentage;

	private double DefenseValueGameObjectPercentage;

	private JArray PatternPool = new JArray();

	private JArray GameObjectPool = new JArray();

	private static ValueProvider VProvider;

	private JObject __temp = new JObject();

	private int DefenseValuePattern => (int)((double)InitialDefenseValue * DefenseValuePatternPercentage);

	private int DefenseValueGameObject => (int)((double)InitialDefenseValue * DefenseValueGameObjectPercentage);

	public int AvailableGridCount
	{
		get
		{
			int num = 0;
			for (int i = 0; i < csvData.GetLength(0); i++)
			{
				for (int j = 0; j < csvData.GetLength(1); j++)
				{
					if (checkGridAvailable(j, i))
					{
						num++;
					}
				}
			}
			return num;
		}
	}

	public NewBaseGenerator(string configJSON, double Difficulty = double.NaN, int Seed = -1)
	{
		config = string.IsNullOrEmpty(configJSON) ? DefaultConfig((double.IsNaN(Difficulty) ? 1.0 : Difficulty), 1) : JObject.Parse(configJSON);
		LevelLayout = config.Value<string>("LevelLayout");
		DefenseValueConfig = config.Value<JObject>("DefenseValueConfig");
		GridWidth = config.Value<int?>("GridWidth") ?? 44;
		GridHeight = config.Value<int?>("GridHeight") ?? 44;
		ProceduralIsland = config.Value<bool?>("ProceduralIsland") ?? false;
		this.Seed = config.Value<int>("Seed");
		if (this.Seed < 0)
		{
			int num = new Random().Next();
			Logger.WriteDebug_BaseGenerator($"种子 {this.Seed} 不合法，已经改为随机种子 {num}。");
			this.Seed = num;
		}
		rand = new Random(this.Seed);
		VProvider = new ValueProvider(rand);
		VProvider.EvalParam_C = this.Seed;
		VProvider.EvalParam_P = Math.PI;
		VProvider.EvalParam_E = Math.E;
		VProvider.EvalParam_B = LoadcsvData("Config/maps/" + LevelLayout + ".csv");
		AllPatterns = new Dictionary<string, int[,]>();
		loadAllPatterns();
		this.Difficulty = (double.IsNaN(Difficulty) ? config.Value<double>("Difficulty") : Difficulty);
		VProvider.EvalParam_D = this.Difficulty;
		InitialDefenseValue = (int)VProvider.GetValue(config["InitialDefenseValue"]);
		VProvider.EvalParam_A = InitialDefenseValue;
		if (config.Property("HQLevel") != null)
		{
			HQLevel = (int)VProvider.GetValue(config["HQLevel"]);
		}
		VProvider.EvalParam_H = HQLevel;
		if (config.Property("HQLevelOffset") != null)
		{
			HQLevelOffset = (int)VProvider.GetValue(config["HQLevelOffset"]);
		}
		if (config.Property("HQLevelBinomialP") != null)
		{
			HQLevelBinomialP = VProvider.GetValue(config["HQLevelBinomialP"]);
		}
		if (config.Property("BlockingMask") != null)
		{
			BlockingMask = config.Value<int>("BlockingMask");
		}
		BoostBuildingHP = (int)VProvider.GetValue(config["BoostBuildingHP"]);
		VProvider.EvalParam_I = BoostBuildingHP;
		BoostBuildingDamage = (int)VProvider.GetValue(config["BoostBuildingDamage"]);
		VProvider.EvalParam_J = BoostBuildingDamage;
		PreloadedGameObjects = config.Value<JArray>("PreloadedGameObjects") ?? new JArray();
		Patterns = config.Value<JArray>("Patterns") ?? new JArray();
		MustIncludedGameObjects = config.Value<JArray>("MustIncludedGameObjects") ?? new JArray();
		MineDensity = VProvider.GetValue(config["MineDensity"]);
		BoomMineDensity = VProvider.GetValue(config["BoomMineDensity"]);
		ShockMineDensity = VProvider.GetValue(config["ShockMineDensity"]);
		SupplyCount = (int)VProvider.GetValue(config["SupplyCount"]);
		ObstacleCount = (int)VProvider.GetValue(config["ObstacleCount"]);
		DefenseValuePatternPercentage = config.Value<double>("DefenseValuePatternPercentage");
		DefenseValueGameObjectPercentage = config.Value<double>("DefenseValueGameObjectPercentage");
		PatternPool = config.Value<JArray>("PatternPool") ?? new JArray();
		GameObjectPool = config.Value<JArray>("GameObjectPool") ?? new JArray();
		GameObjectList = new JArray();
	}

	public static JObject DefaultConfig(double difficulty, int hqLevel)
	{
		return new JObject
		{
			{ "LevelLayout", "" },
			{ "Difficulty", difficulty },
			{ "HQLevel", Math.Max(1, hqLevel) },
			{ "HQLevelOffset", 0 },
			{ "HQLevelBinomialP", 1.0 },
			{ "BlockingMask", 0 },
			{ "InitialDefenseValue", ComputeDefenseValue(difficulty, hqLevel) },
			{ "DefenseValueConfig", null },
			{ "BoostBuildingHP", 0 },
			{ "BoostBuildingDamage", 0 },
			{ "GridWidth", 44 },
			{ "GridHeight", 44 },
			{ "ProceduralIsland", false },
			{ "MineDensity", 0.0 },
			{ "BoomMineDensity", 0.0 },
			{ "ShockMineDensity", 0.0 },
			{ "ObstacleCount", 0 },
			{ "SupplyCount", 0 },
			{ "DefenseValuePatternPercentage", 0.0 },
			{ "DefenseValueGameObjectPercentage", 1.0 },
			{ "PreloadedGameObjects", BuildDefaultPreloaded(hqLevel) },
			{ "Patterns", new JArray() },
			{ "MustIncludedGameObjects", new JArray() },
			{ "PatternPool", new JArray() },
			{ "GameObjectPool", BuildDefaultGameObjectPool(hqLevel) },
			{ "Seed", -1 }
		};
	}

	public static int ComputeDefenseValue(double difficulty, int hqLevel)
	{
		int level = Math.Max(1, (int)Math.Round(difficulty));
		int hq = Math.Max(1, Math.Min(20, hqLevel));
		return 120 + level * 20 + hq * 30;
	}

	private static JArray BuildDefaultPreloaded(int hqLevel)
	{
		string[] names = new string[]
		{
			"HQ", "Housing", "Woodcutters Hut", "Stone Quarry", "Metal Mine",
			"Gold Storage", "Wood Storage", "Stone Storage", "Metal Storage",
			"Map Room", "Artifact Workshop", "Gunboat", "Laboratory"
		};
		JArray arr = new JArray();
		for (int i = 0; i < names.Length; i++)
		{
			Buildings b = CSVManager.Tables.GetBuildingsWithName(names[i]);
			if (b == null)
			{
				continue;
			}
			int id = b.GetGlobalID();
			arr.Add(new JObject
			{
				{ "data", id },
				{ "lvl", MaxLevelForHQ(id, hqLevel) }
			});
		}
		return arr;
	}

	private static JArray BuildDefaultGameObjectPool(int hqLevel)
	{
		int[] defenseIds = new int[] { 1000020, 1000021, 1000022, 1000023, 1000024, 1000026 };
		JArray pool = new JArray();
		for (int i = 0; i < defenseIds.Length; i++)
		{
			int id = defenseIds[i];
			int level = MaxLevelForHQ(id, hqLevel);
			int defense = getDefenseValueDefault(id, level);
			if (defense <= 0)
			{
				continue;
			}
			pool.Add(new JObject
			{
				{ "Id", id },
				{ "MaxCount", Math.Max(2, (int)Math.Ceiling(defense * 1.5)) },
				{ "Weight", 100 },
				{ "Level", level }
			});
		}
		return pool;
	}

	public static int MaxLevelForHQ(int global_id, int hqLevel)
	{
		int levelCount = CSVManager.Tables.GetWithGlobalID(global_id).LevelCount;
		if (levelCount <= 1)
		{
			return 0;
		}
		int maxIdx = Math.Max(0, levelCount - 1);
		int[] townHall = ((Buildings)CSVManager.Tables.GetWithGlobalID(global_id)).TownHallLevel;
		for (int i = 0; i < townHall.Length && i < levelCount; i++)
		{
			if (townHall[i] > hqLevel)
			{
				maxIdx = Math.Max(0, i - 1);
				break;
			}
		}
		bool allZero = true;
		for (int i = 0; i < townHall.Length && i < levelCount; i++)
		{
			if (townHall[i] != 0)
			{
				allZero = false;
				break;
			}
		}
		if (allZero)
		{
			maxIdx = Math.Min(maxIdx, Math.Max(0, hqLevel - 1));
		}
		return Math.Min(maxIdx, levelCount - 1);
	}

	public void loadAllPatterns()
	{
		if (!Directory.Exists("Config\\patterns"))
		{
			Logger.WriteDebug_BaseGenerator("Config/patterns 目录不存在，跳过pattern加载。");
			return;
		}
		string[] files = Directory.GetFiles("Config\\patterns");
		for (int i = 0; i < files.Length; i++)
		{
			string fileNameWithoutExtension = Path.GetFileNameWithoutExtension(files[i]);
			AllPatterns.Add(fileNameWithoutExtension, readCSV(files[i]));
			Logger.WriteDebug_BaseGenerator("已加载 pattern: " + fileNameWithoutExtension);
		}
	}

	public int AddIntToTemp(string key, int add)
	{
		if (__temp.Property(key) == null)
		{
			__temp[key] = add;
		}
		else
		{
			__temp[key] = __temp.Value<int>(key) + add;
		}
		return add;
	}

	public string Generate()
	{
		Logger.WriteDebug($"已设种子为 {Seed}");
		try
		{
			loadBlockingMask();
		}
		catch (Exception ex)
		{
			Logger.WriteDebug("【异常类型】 " + ex.ToString());
			Logger.WriteDebug("【异常来源】 " + ex.Message);
			Logger.WriteDebug("【错误源】 " + ex.Source);
			Logger.WriteDebug("【堆栈信息】 " + ex.StackTrace);
		}
		GameObjectList = new JArray();
		__temp = new JObject();
		if (BoostBuildingHP > 0)
		{
			PreloadedGameObjects.Add(new JObject
			{
				{ "data", 1000041 },
				{ "lvl", 1 },
				{
					"artifact",
					new JObject
					{
						{ "a", 5 },
						{ "b", BoostBuildingHP },
						{ "s", -1 }
					}
				}
			});
		}
		if (BoostBuildingDamage > 0)
		{
			PreloadedGameObjects.Add(new JObject
			{
				{ "data", 1000041 },
				{ "lvl", 1 },
				{
					"artifact",
					new JObject
					{
						{ "a", 7 },
						{ "b", BoostBuildingDamage },
						{ "s", -1 }
					}
				}
			});
		}
		addStaticGameObjects(PreloadedGameObjects);
		for (int i = 0; i < Patterns.Count; i++)
		{
			string pattern_name = Patterns[i].Value<string>("Name");
			addPattern(pattern_name, Patterns[i]["Overrides"]);
		}
		VProvider.EvalParam_M = 0.0;
		VProvider.EvalParam_N = 0.0;
		addStaticGameObjects(MustIncludedGameObjects);
		int initialDefenseValue = InitialDefenseValue;
		Logger.WriteDebug_BaseGenerator($"随机Pattern用{DefenseValuePattern}分，占{DefenseValuePatternPercentage * 100.0}%");
		JObject jObject = new JObject();
		for (int j = 0; j < PatternPool.Count; j++)
		{
			__temp[$"pattern_pool__name_{j}"] = PatternPool[j].Value<string>("Name");
			VProvider.EvalParam_M = getSizeData_Pattern_width(PatternPool[j].Value<string>("Name"));
			VProvider.EvalParam_N = getSizeData_Pattern_height(PatternPool[j].Value<string>("Name"));
			__temp[$"pattern_pool__max_count_{j}"] = VProvider.GetValue(PatternPool[j]["MaxCount"]);
			jObject[$"{j}"] = VProvider.GetValue(PatternPool[j]["Weight"]);
		}
		VProvider.EvalParam_M = 0.0;
		VProvider.EvalParam_N = 0.0;
		int num = 0;
		int num2 = 0;
		while (num2 < DefenseValuePattern && jObject.Count > 0)
		{
			int num3 = Convert.ToInt32(weightRandom(jObject, rand));
			string pattern_name2 = (string)__temp[$"pattern_pool__name_{num3}"];
			JToken numOverrides = PatternPool[num3]["Overrides"];
			double num4 = (double)__temp[$"pattern_pool__max_count_{num3}"];
			VProvider.EvalParam_G = num4;
			if ((double)__temp.Value<int>($"pattern_counter_{num3}") >= num4)
			{
				jObject.Remove($"{num3}");
				continue;
			}
			int num5 = addPattern(pattern_name2, numOverrides);
			if (num5 >= 0)
			{
				AddIntToTemp($"pattern_counter_{num3}", 1);
				num2 += num5;
				Logger.WriteDebug_BaseGenerator($"抽到PatternPool[{num3}], 消耗{num5}分。");
			}
			else
			{
				num++;
			}
			if (num >= 100)
			{
				Logger.WriteDebug_BaseGenerator("失败了太多次，已停止抽取pattern！");
				break;
			}
			VProvider.EvalParam_G = 0.0;
		}
		initialDefenseValue -= num2;
		Logger.WriteDebug_BaseGenerator($"__temp: {__temp}");
		Logger.WriteDebug_BaseGenerator($"已在pattern池消耗了{num2}分，余{initialDefenseValue}分。");
		Logger.WriteDebug_BaseGenerator($"随机GameObject用{DefenseValueGameObject}分，占{DefenseValueGameObjectPercentage * 100.0}%");
		JObject jObject2 = new JObject();
		for (int k = 0; k < GameObjectPool.Count; k++)
		{
			__temp[$"obj_pool__id_{k}"] = GameObjectPool[k].Value<int>("Id");
			__temp[$"obj_pool__max_count_{k}"] = VProvider.GetValue(GameObjectPool[k]["MaxCount"]);
			VProvider.EvalParam_M = getSizeData_width(GameObjectPool[k].Value<int>("Id"));
			VProvider.EvalParam_N = getSizeData_height(GameObjectPool[k].Value<int>("Id"));
			VProvider.EvalParam_K = CSVManager.Tables.GetWithGlobalID(GameObjectPool[k].Value<int>("Id")).LevelCount;
			VProvider.EvalParam_G = (double)__temp[$"obj_pool__max_count_{k}"];
			jObject2[$"{k}"] = VProvider.GetValue(GameObjectPool[k]["Weight"]);
		}
		num = 0;
		int num6 = 0;
		while (num6 < DefenseValueGameObject && jObject2.Count > 0)
		{
			if (num >= 100)
			{
				Logger.WriteDebug_BaseGenerator("失败了太多次，已停止抽取game object！");
				break;
			}
			int num7 = Convert.ToInt32(weightRandom(jObject2, rand));
			int num8 = (int)__temp[$"obj_pool__id_{num7}"];
			double num9 = (double)__temp[$"obj_pool__max_count_{num7}"];
			int sizeData_width = getSizeData_width(num8);
			int sizeData_height = getSizeData_height(num8);
			VProvider.EvalParam_M = sizeData_width;
			VProvider.EvalParam_N = sizeData_height;
			VProvider.EvalParam_K = CSVManager.Tables.GetWithGlobalID(num8).LevelCount;
			VProvider.EvalParam_G = num9;
			int num10 = (int)VProvider.GetValue(GameObjectPool[num7]["Level"]);
			int defenseValue = getDefenseValue(num8, num10);
			if ((double)__temp.Value<int>($"obj_counter_{num7}") >= num9)
			{
				jObject2.Remove($"{num7}");
				continue;
			}
			if (defenseValue + num6 > DefenseValueGameObject)
			{
				Logger.WriteDebug_BaseGenerator($"因为GameObject的防御分数({defenseValue})太高，若添加会使总分数({defenseValue + num6})超过限定值({DefenseValueGameObject})，已跳过。");
				num++;
				continue;
			}
			int[] randomAvailablePosition = getRandomAvailablePosition(sizeData_width, sizeData_height);
			if (randomAvailablePosition != null && defenseValue >= 0)
			{
				GameObjectList.Add(new JObject
				{
					{
						"x",
						randomAvailablePosition[0]
					},
					{
						"y",
						randomAvailablePosition[1]
					},
					{ "data", num8 },
					{ "lvl", num10 }
				});
				occupyPosition(randomAvailablePosition[0], randomAvailablePosition[1], sizeData_width, sizeData_height);
				AddIntToTemp($"obj_counter_{num7}", 1);
				num6 += defenseValue;
				Logger.WriteDebug_BaseGenerator($"抽到GameObjectPool[{num7}], 消耗{defenseValue}分。");
			}
			else
			{
				num++;
			}
		}
		VProvider.EvalParam_M = 0.0;
		VProvider.EvalParam_N = 0.0;
		VProvider.EvalParam_K = 0.0;
		VProvider.EvalParam_G = 0.0;
		initialDefenseValue -= num6;
		Logger.WriteDebug_BaseGenerator($"__temp: {__temp}");
		Logger.WriteDebug_BaseGenerator($"已在game object池消耗了{num6}分，余{initialDefenseValue}分。");
		if (config.Property("SupplyID") != null)
		{
			addGameObjectsByCount(SupplyCount, config["SupplyID"]);
		}
		if (config.Property("ObstacleID") != null)
		{
			addGameObjectsByCount(ObstacleCount, config["ObstacleID"]);
		}
		int availableGridCount = AvailableGridCount;
		double num11 = MineDensity + BoomMineDensity + ShockMineDensity;
		if (num11 > 1.0)
		{
			Logger.WriteDebug_BaseGenerator($"地雷总密度 {num11} > 1，故跳过地雷生成！");
		}
		else
		{
			int mine_count = (int)Math.Floor((double)availableGridCount * MineDensity);
			int mine_count2 = (int)Math.Floor((double)availableGridCount * BoomMineDensity);
			int mine_count3 = (int)Math.Floor((double)availableGridCount * ShockMineDensity);
			addMines(12000000, mine_count);
			addMines(12000001, mine_count2);
			addMines(12000002, mine_count3);
		}
		int num12 = 0;
		Logger.WriteDebug_BaseGenerator($"开始将GameObjects分门别类，共 {GameObjectList.Count} 个...");
		JObject jObject3 = new JObject
		{
			{ "blocking_mask", BlockingMask },
			{
				"buildings",
				new JArray()
			},
			{
				"traps",
				new JArray()
			},
			{
				"obstacles",
				new JArray()
			},
			{
				"decos",
				new JArray()
			},
			{
				// Every level home the stock client loads carries this key —
				// tutorial4.json etc. ship it as an empty array. The generated
				// base was the only home without it, and attacking the base it
				// produced crashed the client during the level load.
				"resource_ships",
				new JArray()
			}
		};
		for (int l = 0; l < GameObjectList.Count; l++)
		{
			int num13 = GameObjectList[l].Value<int>("data");
			int level = GameObjectList[l].Value<int>("lvl");
			num12 += getDefenseValue(num13, level);
			switch (num13 / 1000000)
			{
			case 1:
				if (((Buildings)CSVManager.Tables.GetWithGlobalID(num13)).ProducesResource != null)
				{
					GameObjectList[l]["res_time"] = 0;
				}
				if (((Buildings)CSVManager.Tables.GetWithGlobalID(num13)).BuildingClass.Equals("Artifact") && ((JObject)GameObjectList[l]).Property("artifact") == null)
				{
					Logger.WriteDebug_BaseGenerator("检测到无 artifact 的神像，已跳过。");
				}
				else
				{
					((JArray)jObject3["buildings"]).Add(GameObjectList[l]);
				}
				break;
			case 12:
				((JArray)jObject3["traps"]).Add(GameObjectList[l]);
				break;
			case 8:
				((JArray)jObject3["obstacles"]).Add(GameObjectList[l]);
				break;
			case 18:
				((JArray)jObject3["decos"]).Add(GameObjectList[l]);
				break;
			default:
				throw new Exception($"Unknown GameObject Id {num13}");
			}
		}
		Logger.WriteDebug_BaseGenerator("GameObjects分类完成！");
		Logger.WriteDebug_BaseGenerator(string.Format("共有 {0} 个建筑。", ((JArray)jObject3["buildings"]).Count));
		Logger.WriteDebug_BaseGenerator(string.Format("共有 {0} 个陷阱。", ((JArray)jObject3["traps"]).Count));
		Logger.WriteDebug_BaseGenerator(string.Format("共有 {0} 个障碍物。", ((JArray)jObject3["obstacles"]).Count));
		Logger.WriteDebug_BaseGenerator(string.Format("共有 {0} 个装饰物。", ((JArray)jObject3["decos"]).Count));
		Logger.WriteDebug_BaseGenerator($"实际防御分数: {num12}");
		return jObject3.ToString();
	}

	public static bool[] IntToBoolArray(int value)
	{
		int num = 32;
		bool[] array = new bool[num];
		for (int i = 0; i < num; i++)
		{
			bool flag = ((value >> i) & 1) == 1;
			array[i] = flag;
		}
		return array;
	}

	public void loadBlockingMask()
	{
		bool[] array = IntToBoolArray(BlockingMask);
		JArray jArray = new JArray();
		for (int i = 0; i < array.Length; i++)
		{
			if (!array[i])
			{
				jArray.Add(new JObject
				{
					{
						"From",
						-10 - i
					},
					{ "To", 1 }
				});
			}
		}
		overrideIntArray(ref csvData, jArray);
	}

	public void addStaticGameObjects(JArray objs)
	{
		for (int i = 0; i < objs.Count; i++)
		{
			int num = (int)VProvider.GetValue(objs[i]["data"]);
			objs[i]["data"] = num;
			int sizeData_width = getSizeData_width(num);
			int sizeData_height = getSizeData_height(num);
			VProvider.EvalParam_M = sizeData_width;
			VProvider.EvalParam_N = sizeData_height;
			int num2 = getDefaultLevel(num);
			int[] randomAvailablePosition = getRandomAvailablePosition(sizeData_width, sizeData_height);
			if (randomAvailablePosition == null)
			{
				Logger.WriteDebug_BaseGenerator("添加固定建筑时找不到随机位子，已终止！");
				break;
			}
			int[] array = randomAvailablePosition;
			GameObjectList.Add(objs[i]);
			getDefenseValue(num, num2);
			if (((JObject)objs[i]).Property("x") != null)
			{
				array[0] = objs[i].Value<int>("x");
			}
			if (((JObject)objs[i]).Property("y") != null)
			{
				array[1] = objs[i].Value<int>("y");
			}
			if (((JObject)objs[i]).Property("lvl") != null)
			{
				num2 = (int)VProvider.GetValue(objs[i]["lvl"]);
			}
			GameObjectList.Last["x"] = array[0];
			GameObjectList.Last["y"] = array[1];
			GameObjectList.Last["lvl"] = num2;
			occupyPosition(array[0], array[1], sizeData_width, sizeData_height);
			Logger.WriteDebug_BaseGenerator($"在 ({array[0]},{array[1]}) 添加了 {num2} 级的 {num}");
		}
		VProvider.EvalParam_M = 0.0;
		VProvider.EvalParam_N = 0.0;
	}

	public static string weightRandom(JObject dic, Random randomizer)
	{
		int num = 0;
		JObject jObject = new JObject();
		JArray jArray = new JArray { 0 };
		foreach (JProperty item in dic.Properties())
		{
			string name = item.Name;
			num += dic.Value<int>(name);
			jObject[name] = num;
			jArray.Add(num);
		}
		int num2 = randomizer.Next(0, jArray.Value<int>(jArray.Count - 1));
		int num3 = -1;
		for (int i = 0; i < jArray.Count - 1; i++)
		{
			if (num2 >= jArray.Value<int>(i) && num2 < jArray.Value<int>(i + 1))
			{
				num3 = jArray.Value<int>(i + 1);
				break;
			}
		}
		foreach (JProperty item2 in jObject.Properties())
		{
			string name2 = item2.Name;
			if (jObject.Value<int>(name2) == num3)
			{
				return name2;
			}
		}
		throw new BaseGeneratingException("在加权随机时随机出了寂寞。");
	}

	public static int[,] readCSV(string filename)
	{
		string[] array = File.ReadAllLines(filename);
		int num = array.Length;
		int num2 = array[0].Split(',').Length;
		int[,] array2 = new int[num, num2];
		for (int i = 0; i < num; i++)
		{
			string[] array3 = array[i].Split(',');
			for (int j = 0; j < num2; j++)
			{
				array2[i, j] = Convert.ToInt32(array3[j]);
			}
		}
		return array2;
	}

	public int LoadcsvData(string filename)
	{
		string path = filename;
		if (string.IsNullOrEmpty(filename) || !filename.StartsWith("Config/maps/", StringComparison.Ordinal))
		{
			path = "Config/maps/" + filename + ".csv";
		}
		else if (!filename.EndsWith(".csv", StringComparison.Ordinal))
		{
			path = filename + ".csv";
		}
		if (string.IsNullOrEmpty(filename) || !File.Exists(path))
		{
			if (!string.IsNullOrEmpty(filename))
			{
				Logger.WriteDebug_BaseGenerator($"找不到布局文件 {path}，将使用程序化网格 {GridWidth}x{GridHeight}。");
			}
			csvData = GenerateProceduralGrid();
			InitialGridCount = 0;
			for (int i = 0; i < csvData.GetLength(0); i++)
			{
				for (int j = 0; j < csvData.GetLength(1); j++)
				{
					if (csvData[i, j] > 0)
					{
						InitialGridCount++;
					}
				}
			}
			return InitialGridCount;
		}
		csvData = readCSV(path);
		InitialGridCount = 0;
		for (int i = 0; i < csvData.GetLength(0); i++)
		{
			for (int j = 0; j < csvData.GetLength(1); j++)
			{
				if (csvData[i, j] > 0)
				{
					InitialGridCount++;
				}
			}
		}
		return InitialGridCount;
	}

	private int[,] GenerateProceduralGrid()
	{
		int w = Math.Max(GridWidth, 4);
		int h = Math.Max(GridHeight, 4);
		int[,] grid = new int[h, w];
		if (ProceduralIsland)
		{
			int cx = w / 2;
			int cy = h / 2;
			double baseRadius = Math.Min(w, h) * 0.44;
			for (int y = 0; y < h; y++)
			{
				for (int x = 0; x < w; x++)
				{
					double dx = x - cx;
					double dy = y - cy;
					double dist = Math.Sqrt(dx * dx + dy * dy);
					double wobble = 0.8 + 0.4 * ProceduralNoise(x, y);
					grid[y, x] = (dist <= baseRadius * wobble) ? 1 : 0;
				}
			}
		}
		else
		{
			for (int y = 0; y < h; y++)
			{
				for (int x = 0; x < w; x++)
				{
					grid[y, x] = 1;
				}
			}
		}
		return grid;
	}

	private static double ProceduralNoise(int x, int y)
	{
		double v = Math.Sin(x * 12.9898 + y * 78.233) * 43758.5453;
		return v - Math.Floor(v);
	}

	public GridState getGridState(int x, int y)
	{
		if (csvData[y, x] > 0 && csvData[y, x] < 100)
		{
			return GridState.AVAILABLE;
		}
		if (csvData[y, x] >= -41 && csvData[y, x] <= -10)
		{
			return GridState.BLOCKING_MASK;
		}
		return GridState.UNAVAILABLE;
	}

	public bool checkGridAvailable(int x, int y)
	{
		if (csvData[y, x] > 0 && csvData[y, x] < 100)
		{
			return true;
		}
		return false;
	}

	public bool checkPositionAvailable(int x, int y, int width, int height)
	{
		// Reject out-of-bounds candidates before the footprint scan. Throwing an
		// exception for each edge candidate is expensive in a placement loop.
		if (x < 0 || y < 0 || width <= 0 || height <= 0 ||
			x >= csvData.GetLength(1) || y >= csvData.GetLength(0) ||
			width > csvData.GetLength(1) - x || height > csvData.GetLength(0) - y)
			return false;
		for (int i = y; i < y + height; i++)
		{
			for (int j = x; j < x + width; j++)
			{
				if (!checkGridAvailable(j, i)) return false;
			}
		}
		return true;
	}

	public void occupyPosition(int x, int y, int width, int height)
	{
		try
		{
			for (int i = y; i < y + height; i++)
			{
				for (int j = x; j < x + width; j++)
				{
					csvData[i, j] = -1;
				}
			}
		}
		catch (IndexOutOfRangeException)
		{
			Logger.WriteDebug_BaseGenerator("NewBaseGenerator.occupyPosition出现IndexOutOfRangeException异常！");
		}
	}

	public int getDefenseValue(int global_id, int level = 0)
	{
		if (DefenseValueConfig != null)
		{
			JArray jArray = DefenseValueConfig.Value<JArray>($"{global_id}");
			if (jArray != null && level >= 0 && level < jArray.Count)
			{
				Logger.WriteDebug_BaseGenerator("已读取DefenseValueOverride里的防御分数数据之一，而不是csv中的。");
				return jArray.Value<int>(level);
			}
			Logger.WriteDebug_BaseGenerator($"DefenseValueOverride里找不到配置: global_id={global_id}, level={level}");
			return 0;
		}
		return getDefenseValueDefault(global_id, level);
	}

	public static int getDefenseValueDefault(int global_id, int level = 0)
	{
		int[] array = new int[5];
		if (global_id / 1000000 == 1)
		{
			array = ((Buildings)CSVManager.Tables.GetWithGlobalID(global_id)).DefenseValue;
		}
		else if (global_id / 1000000 == 12)
		{
			array = ((Traps)CSVManager.Tables.GetWithGlobalID(global_id)).DefenseValue;
		}
		try
		{
			return array[level];
		}
		catch (IndexOutOfRangeException)
		{
			return array[array.Length - 1];
		}
	}

	public int getDefaultLevel(int global_id)
	{
		int num = 0;
		if (HQLevel <= 0)
		{
			return 0;
		}
		int[] array;
		if (global_id / 1000000 == 1)
		{
			array = ((Buildings)CSVManager.Tables.GetWithGlobalID(global_id)).TownHallLevel;
		}
		else
		{
			if (global_id / 1000000 != 12)
			{
				return 0;
			}
			array = ((Traps)CSVManager.Tables.GetWithGlobalID(global_id)).UpgradeHouseLevel;
		}
		int num2 = array.Length;
		for (int i = 0; i < array.Length; i++)
		{
			if (array[i] > HQLevel)
			{
				num2 = Math.Max(1, i);
				break;
			}
		}
		return getRandomBinomial(num2 - 1 + HQLevelOffset, HQLevelBinomialP, rand);
	}

	public static int getSizeData_width(int global_id)
	{
		int num = 0;
		if (global_id / 1000000 == 1)
		{
			return ((Buildings)CSVManager.Tables.GetWithGlobalID(global_id)).Width[0];
		}
		if (global_id / 1000000 == 12)
		{
			return ((Traps)CSVManager.Tables.GetWithGlobalID(global_id)).Width[0];
		}
		if (global_id / 1000000 == 8)
		{
			return ((Obstacles)CSVManager.Tables.GetWithGlobalID(global_id)).Width;
		}
		if (global_id / 1000000 == 18)
		{
			return ((Decos)CSVManager.Tables.GetWithGlobalID(global_id)).Width;
		}
		return 0;
	}

	public static int getSizeData_height(int global_id)
	{
		int num = 0;
		if (global_id / 1000000 == 1)
		{
			return ((Buildings)CSVManager.Tables.GetWithGlobalID(global_id)).Height[0];
		}
		if (global_id / 1000000 == 12)
		{
			return ((Traps)CSVManager.Tables.GetWithGlobalID(global_id)).Height[0];
		}
		if (global_id / 1000000 == 8)
		{
			return ((Obstacles)CSVManager.Tables.GetWithGlobalID(global_id)).Height;
		}
		if (global_id / 1000000 == 18)
		{
			return ((Decos)CSVManager.Tables.GetWithGlobalID(global_id)).Height;
		}
		return 0;
	}

	public static int getSizeData_Pattern_width(string pattern_name)
	{
		int[,] array;
		try
		{
			array = readCSV("Config/patterns/" + pattern_name + ".csv");
		}
		catch (FileNotFoundException)
		{
			Logger.WriteDebug_BaseGenerator("找不到pattern文件: Config/patterns/" + pattern_name + ".csv");
			return -1;
		}
		catch (DirectoryNotFoundException)
		{
			Logger.WriteDebug_BaseGenerator("找不到pattern文件路径: Config/patterns/" + pattern_name + ".csv");
			return -1;
		}
		return array.GetLength(1);
	}

	public static int getSizeData_Pattern_height(string pattern_name)
	{
		int[,] array;
		try
		{
			array = readCSV("Config/patterns/" + pattern_name + ".csv");
		}
		catch (FileNotFoundException)
		{
			Logger.WriteDebug_BaseGenerator("找不到pattern文件: Config/patterns/" + pattern_name + ".csv");
			return -1;
		}
		catch (DirectoryNotFoundException)
		{
			Logger.WriteDebug_BaseGenerator("找不到pattern文件路径: Config/patterns/" + pattern_name + ".csv");
			return -1;
		}
		return array.GetLength(0);
	}

	public int[] getRandomAvailablePosition(int width, int height)
	{
		int rows = csvData.GetLength(0), columns = csvData.GetLength(1);
		if (width <= 0 || height <= 0 || width > columns || height > rows) return null;
		// Count EVERY trial. Previously a blocked origin did not advance the
		// counter, so an exhausted map could spin forever on one CPU core.
		for (int attempt = 0; attempt < TRY_LIMIT; attempt++)
		{
			int y = rand.Next(0, rows);
			int x = rand.Next(0, columns);
			if (checkPositionAvailable(x, y, width, height))
			{
				return new int[2] { x, y };
			}
		}
		// A bounded scan avoids missing a scarce valid position simply because
		// all random candidates hit blocked cells. Successful random trials keep
		// their original ordering/coordinates.
		for (int y = 0; y <= rows - height; y++)
			for (int x = 0; x <= columns - width; x++)
				if (checkPositionAvailable(x, y, width, height)) return new[] { x, y };
		Logger.WriteWarning("警告: getRandomAvailablePosition 时找不到位置，于是返回了null！");
		return null;
	}

	public static void overrideIntArray(ref int[,] arr, JToken NumOverrides = null)
	{
		if (NumOverrides == null)
		{
			Logger.WriteDebug_BaseGenerator("在overrideIntArray: NumOverrides为null，无法覆盖。");
			return;
		}
		JArray jArray = (JArray)NumOverrides;
		for (int i = 0; i < jArray.Count; i++)
		{
			int num = jArray[i].Value<int>("From");
			int num2 = (int)VProvider.GetValue(jArray[i]["To"]);
			for (int j = 0; j < arr.GetLength(0); j++)
			{
				for (int k = 0; k < arr.GetLength(1); k++)
				{
					if (arr[j, k] == num)
					{
						arr[j, k] = num2;
					}
				}
			}
		}
	}

	public int addPattern(string pattern_name, JToken NumOverrides = null)
	{
		int[,] arr;
		try
		{
			arr = readCSV("Config/patterns/" + pattern_name + ".csv");
		}
		catch (FileNotFoundException)
		{
			Logger.WriteDebug_BaseGenerator("找不到pattern文件: Config/patterns/" + pattern_name + ".csv");
			return -1;
		}
		catch (DirectoryNotFoundException)
		{
			Logger.WriteDebug_BaseGenerator("找不到pattern文件路径: Config/patterns/" + pattern_name + ".csv");
			return -1;
		}
		int length = arr.GetLength(1);
		int length2 = arr.GetLength(0);
		int[] randomAvailablePosition = getRandomAvailablePosition(length, length2);
		if (randomAvailablePosition == null)
		{
			Logger.WriteDebug_BaseGenerator("添加 pattern: " + pattern_name + " 时找不到随机位置，已跳过！");
			return -1;
		}
		int[] array = randomAvailablePosition;
		int num = array[0];
		int num2 = array[1];
		VProvider.EvalParam_M = length;
		VProvider.EvalParam_N = length2;
		overrideIntArray(ref arr, NumOverrides);
		for (int i = 0; i < length2; i++)
		{
			for (int j = 0; j < length; j++)
			{
				csvData[num2 + i, num + j] = arr[i, j];
			}
		}
		int num3 = 0;
		for (int k = 0; k < length2; k++)
		{
			for (int l = 0; l < length; l++)
			{
				if (arr[k, l] >= 100)
				{
					int num4 = arr[k, l];
					int defaultLevel = getDefaultLevel(num4);
					GameObjectList.Add(new JObject
					{
						{ "data", num4 },
						{ "lvl", defaultLevel },
						{
							"x",
							num + l
						},
						{
							"y",
							num2 + k
						}
					});
					num3 += getDefenseValue(num4, defaultLevel);
				}
			}
		}
		Logger.WriteDebug_BaseGenerator($"添加的pattern({pattern_name})的防御点数: {num3}");
		return num3;
	}

	public void addGameObjectsByCount(int obj_count, JToken provider_token)
	{
		for (int i = 0; i < obj_count; i++)
		{
			int num = (int)VProvider.GetValue(provider_token);
			int sizeData_width = getSizeData_width(num);
			int sizeData_height = getSizeData_height(num);
			int[] randomAvailablePosition = getRandomAvailablePosition(sizeData_width, sizeData_height);
			if (randomAvailablePosition != null)
			{
				occupyPosition(randomAvailablePosition[0], randomAvailablePosition[1], sizeData_width, sizeData_height);
				GameObjectList.Add(new JObject
				{
					{
						"x",
						randomAvailablePosition[0]
					},
					{
						"y",
						randomAvailablePosition[1]
					},
					{ "lvl", 0 },
					{ "data", num }
				});
				continue;
			}
			Logger.WriteDebug_BaseGenerator($"为GameObject {num} 找不到一个合适的位置，所以终止生成。");
			break;
		}
	}

	public void addMines(int global_id, int mine_count)
	{
		int num = 0;
		for (int i = 0; i < mine_count; i++)
		{
			int[] randomAvailablePosition = getRandomAvailablePosition(1, 1);
			if (randomAvailablePosition == null)
			{
				Logger.WriteDebug_BaseGenerator("添加地雷时无法找到随机位子，已终止添加！");
				break;
			}
			int[] array = randomAvailablePosition;
			int defaultLevel = getDefaultLevel(global_id);
			GameObjectList.Add(new JObject
			{
				{ "data", global_id },
				{
					"x",
					array[0]
				},
				{
					"y",
					array[1]
				},
				{ "lvl", defaultLevel }
			});
			num += getDefenseValue(global_id, defaultLevel);
			occupyPosition(array[0], array[1], 1, 1);
		}
		Logger.WriteDebug_BaseGenerator($"已添加{mine_count}个地雷，防御点数{num}，地雷ID: {global_id}");
	}

	public static int getRandomBinomial(int n, double p, Random rand)
	{
		int num = 0;
		for (int i = 0; i < n; i++)
		{
			double num2 = rand.NextDouble();
			if (num2 < p)
			{
				num++;
			}
		}
		return num;
	}
}
