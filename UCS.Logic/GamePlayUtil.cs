using System;
using UCS.Core;
using UCS.Files.CSV_Logic;

namespace UCS.Logic;

// 资源/加速钻石定价 —— 30.125 libg.so 的精确移植。
//
// 之前这组公式有两个错误，客户端弹窗价格和服务器扣费对不上（钱包越多差得越大）：
//   1) 定价基准错了。客户端买资源收的是
//        LogicBuyResourceBundleCommand::execute (0x2ad15d):
//          missing_i = cost_i - wallet_i           (只收 >= 1 的缺口, 0x2ad1dc)
//          price     = calculateResourceDiamondCost(missing, cost)   (0x2ad232)
//        即每个资源 getResourceDiamondCost(gid, missing_i, cost_i) —— have 参数是【完整造价
//        cost_i】，先按 cost_i 算出基准价，再乘 missing/cost 比例。旧代码传的是
//        (missing, missing)：比例恒为 1，等于按缺口全额收费，钱包大时严重超收。
//   2) 比例舍入结构错了。libg (0x2fb35c..0x2fb376) 是
//        ratio = 200 * needed / have          (先整除取整!)
//        result = base * ratio / 200          (再整除)
//      比例先量化到 1/200 步长；旧代码用 274877907000 定点数一步算全精度，结果不同。
//      另外 /200 缩档阈值是 have > 10000000（0x2fb33c: 0x5F5E100），旧代码写成 1000000。
//
// 验证过的数值（gold, 含 RESOURCE_BUYING_COIN_MULTIPLIER=50 折半）：
//   buy 1000 -> 2, 10000 -> 14, 100000 -> 81（大额档）, 1000000 -> 872, 14000000 -> 2627。
internal class GamePlayUtil
{
	private const int GoldData = 3000001;

	private const int WoodData = 3000002;

	private const int StoneData = 3000003;

	private const int IronData = 3000004;

	// libg 的越界哨兵（0x2fb27e: movw r0, #0x967f）：needed > 1e8 或钱包不在 1..1e8 时返回。
	private const int CostError = 9999999;

	// globals.csv 行，libg 从 LogicGlobals 读（0x26c/0x270 小额档，0x274/0x278 大额档，
	// 0x27c 金币乘数，0x268 加速除数）；这里的字面量只是 csv 缺行时的兜底。
	private static int _buyDiv1 = 2;

	private static int _buyDiv2 = 150;

	private static int _bigBuyDiv1 = 4;

	private static int _bigBuyDiv2 = 30;

	private static int _coinMultiplier = 50;

	private static int _speedUpDivisor = 16;

	private static int _upgradeBuildingsMultiplier = 100;

	private static int _createArtifactsMultiplier = 100;

	private static bool _globalsReady;

	private static int sqrt(int number)
	{
		if (number < 0)
		{
			throw new ArgumentException("不能对负数开平方");
		}
		double d = Math.Sqrt(number);
		return (int)Math.Floor(d);
	}

	// ---------------------------------------------------------------- 加速定价

	// LogicGlobals::getSpeedUpCost(int) — libg 0x2cbe96:
	//   m = seconds / 60            (smmla 魔数除, 截断)
	//   s = isqrt(m * 50)
	//   e = isqrt(s * s * s)        (32 位乘, 溢出回绕 —— 与 ARM 一致)
	//   return max(1, e / SPEED_UP_COST_DIVISOR)
	public static int getSpeedUpCost(int a2)
	{
		int num = sqrt(50 * (a2 / 60));
		int num2 = sqrt(num * num * num);
		return Math.Max(1, num2 / SpeedUpDivisor());
	}

	// LogicGamePlayUtil::getSpeedUpCostWithMultiplier(cost_multiplier, max_time, rest_time) — libg 0x2faf0d:
	//   q  = getSpeedUpCost(max_time) * rest_time / 100
	//   m  = q * cost_multiplier
	//   m > 0  -> ceil(m / max_time)
	//   m <= 0 -> 100 * (q * (cost_multiplier * max_time / 100) / max_time)   (退化路径, 0x2faf52)
	public static int getSpeedUpCostWithMultiplier(int cost_multiplier, int max_time, int rest_time)
	{
		if (cost_multiplier == 0)
		{
			return 0;
		}
		int num = getSpeedUpCost(max_time) * rest_time / 100;
		int num2 = num * cost_multiplier;
		if (num2 <= 0)
		{
			return 100 * (num * (cost_multiplier * max_time / 100) / max_time);
		}
		int num3 = num2 % max_time;
		int num4 = num2 / max_time;
		if (num3 != 0)
		{
			num4++;
		}
		return num4;
	}

	public static int getSpeedUpCostWithMultiplierOptimized(int max_time, int rest_time)
	{
		return Math.Max(1, getSpeedUpCostWithMultiplier(100, max_time, rest_time));
	}

	// LogicGamePlayUtil::getSpeedUpCostUpgradeBuildings(max, rest) — libg 0x2fb1dd:
	// WithMultiplier(G[DIAMOND_COST_MULTIPLIER_UPGRADE_BUILDINGS]=100, max, rest)。
	// LogicUpgradeBuildingCommand::execute 0x2b708a 用它给“钻石秒升”收全程加速费。
	public static int getSpeedUpCostUpgradeBuildings(int max_time, int rest_time)
	{
		EnsureGlobals();
		return getSpeedUpCostWithMultiplier(_upgradeBuildingsMultiplier, max_time, rest_time);
	}

	// LogicGamePlayUtil::getSpeedUpCostCreateArtifacts(remaining, buildTime) — libg 0x2fb236:
	// tail-calls getSpeedUpCostWithMultiplier(remaining, buildTime, G[0x1f4]) with
	// G[0x1f4] = DIAMOND_COST_MULTIPLIER_CREATE_ARTIFACTS. Arguments are passed
	// positionally in the client's order (the port above names them differently,
	// but its math is the same r0/r1/r2): 0 remaining -> free.
	// LogicSpeedUpCreateArtifactCommand::execute 0x2b5584 prices 523 with it.
	public static int getSpeedUpCostCreateArtifacts(int remaining_time, int build_time)
	{
		EnsureGlobals();
		return getSpeedUpCostWithMultiplier(remaining_time, build_time, _createArtifactsMultiplier);
	}

	// ---------------------------------------------------------------- 资源定价

	// LogicGamePlayUtil::getResourceDiamondCost(LogicResourceData*, needed, have) — libg 0x2fb26e。
	// needed = 要用钻石补足的数量, have = 定价基准数量（买卖流程里是完整造价, 见类头注释）。
	// 整数运算的顺序和截断都按反汇编来：比例先 /200 量化再乘, 金币乘数在比例之前。
	public static int getResourceDiamondCost(int resource_global_id, int needed, int have)
	{
		if (needed > 100000000 || have < 1 || have > 100000000)
		{
			return CostError;
		}
		bool big = have >= 100000;
		int num3 = big ? _bigBuyDiv1 : _buyDiv1;
		int num4 = big ? _bigBuyDiv2 : _buyDiv2;
		int num5 = big ? 35 : 1;
		if (needed < 0)
		{
			needed = 0;
		}
		int num6 = sqrt(have) / num3;
		int number = (num6 > 1024) ? (num6 * num6 / num4 * num6) : (num6 * num6 * num6 / num4);
		int num10 = sqrt(number);
		int num11 = num10 + num5;
		if (resource_global_id == GoldData)
		{
			num11 = num11 * CoinMultiplier() / 100;
		}
		if (have > 10000000)
		{
			needed /= 200;
			have /= 200;
		}
		int ratio = 200 * needed / have;
		return Math.Max(1, num11 * ratio / 200);
	}

	// LogicGamePlayUtil::calculateResourceDiamondCost(neededBundle, haveBundle) — libg 0x2fb39c:
	// 逐资源 getResourceDiamondCost(data_i, neededBundle_i, haveBundle_i) 求和。
	// LogicBuyResourceBundleCommand::execute 的调用形态是 (missing, 完整造价) ——
	// missing_i = cost_i - wallet_i 只在 >= 1 时计价（execute 0x2ad1dc 的 r2 >= 1 门）。
	public static int getResourceBundlePrice(int goldCost, int woodCost, int stoneCost, int ironCost,
		int goldHave, int woodHave, int stoneHave, int ironHave)
	{
		int num = 0;
		num += PriceResource(GoldData, goldCost, goldHave);
		num += PriceResource(WoodData, woodCost, woodHave);
		num += PriceResource(StoneData, stoneCost, stoneHave);
		num += PriceResource(IronData, ironCost, ironHave);
		return num;
	}

	private static int PriceResource(int globalId, int cost, int have)
	{
		int missing = cost - have;
		if (missing < 1)
		{
			return 0;
		}
		return getResourceDiamondCost(globalId, missing, cost);
	}

	// “直接买这么多资源”（钱包为空）的口径, 控制台命令用; 比例恒为 1, 即数量本身的基础价。
	public static int getResourceBundlePrice(int gold, int wood, int stone, int iron)
	{
		return getResourceBundlePrice(gold, wood, stone, iron, 0, 0, 0, 0);
	}

	public static int getInstantCompletePrice(int sec, int gold, int wood, int stone, int iron)
	{
		return 0;
	}

	public static int BuildTimeToSeconds(int GlobalID, int level)
	{
		int num = 0;
		int[] buildTimeD = ((Buildings)CSVManager.Tables.GetWithGlobalID(GlobalID)).BuildTimeD;
		int[] buildTimeH = ((Buildings)CSVManager.Tables.GetWithGlobalID(GlobalID)).BuildTimeH;
		int[] buildTimeM = ((Buildings)CSVManager.Tables.GetWithGlobalID(GlobalID)).BuildTimeM;
		int[] buildTimeS = ((Buildings)CSVManager.Tables.GetWithGlobalID(GlobalID)).BuildTimeS;
		if (level < buildTimeD.Length)
		{
			num += buildTimeD[level] * 86400;
		}
		if (level < buildTimeH.Length)
		{
			num += buildTimeH[level] * 3600;
		}
		if (level < buildTimeM.Length)
		{
			num += buildTimeM[level] * 60;
		}
		if (level < buildTimeS.Length)
		{
			num += buildTimeS[level];
		}
		return num;
	}

	public static int[] BuildCostToArray(int GlobalID, int level)
	{
		string[] buildCost = ((Buildings)CSVManager.Tables.GetWithGlobalID(GlobalID)).BuildCost;
		int[] array2;
		if (level < buildCost.Length)
		{
			string text = buildCost[level];
			string[] array = text.Split(',');
			array2 = new int[array.Length];
			for (int i = 0; i < array.Length; i++)
			{
				if (int.TryParse(array[i], out var result))
				{
					array2[i] = result;
				}
				else
				{
					array2[i] = 0;
				}
			}
		}
		else
		{
			array2 = new int[3];
		}
		return array2;
	}

	public static int[] MaxStoredResourceToArray(int GlobalID, int level)
	{
		int[] array = new int[5];
		string[] maxStoredResource = ((Buildings)CSVManager.Tables.GetWithGlobalID(GlobalID)).MaxStoredResource;
		if (level >= CSVManager.Tables.GetWithGlobalID(GlobalID).LevelCount)
		{
			level = maxStoredResource.Length - 1;
		}
		string text = maxStoredResource[level];
		if (text == null)
		{
			return array;
		}
		string[] array2 = text.Split(',');
		if (array2.Length == 5)
		{
			for (int i = 0; i < array2.Length; i++)
			{
				if (int.TryParse(array2[i], out var result))
				{
					array[i] = result;
				}
				else
				{
					array[i] = 0;
				}
			}
		}
		else if (array2.Length == 3)
		{
			for (int j = 0; j < array2.Length; j++)
			{
				if (int.TryParse(array2[j], out var result2))
				{
					array[j + 2] = result2;
				}
				else
				{
					array[j] = 0;
				}
			}
		}
		else if (array2.Length == 1)
		{
			if (int.TryParse(array2[0], out var result3))
			{
				array[1] = result3;
			}
			else
			{
				array[1] = 0;
			}
		}
		return array;
	}

	private static int CoinMultiplier()
	{
		EnsureGlobals();
		return _coinMultiplier;
	}

	private static int SpeedUpDivisor()
	{
		EnsureGlobals();
		return _speedUpDivisor;
	}

	private static void EnsureGlobals()
	{
		if (_globalsReady)
		{
			return;
		}
		_globalsReady = true;
		SetGlobal("RESOURCE_BUYING_COST_DIVISOR_1", ref _buyDiv1);
		SetGlobal("RESOURCE_BUYING_COST_DIVISOR_2", ref _buyDiv2);
		SetGlobal("BIG_RESOURCE_BUYING_COST_DIVISOR_1", ref _bigBuyDiv1);
		SetGlobal("BIG_RESOURCE_BUYING_COST_DIVISOR_2", ref _bigBuyDiv2);
		SetGlobal("RESOURCE_BUYING_COIN_MULTIPLIER", ref _coinMultiplier);
		SetGlobal("SPEED_UP_COST_DIVISOR", ref _speedUpDivisor);
		SetGlobal("DIAMOND_COST_MULTIPLIER_UPGRADE_BUILDINGS", ref _upgradeBuildingsMultiplier);
		SetGlobal("DIAMOND_COST_MULTIPLIER_CREATE_ARTIFACTS", ref _createArtifactsMultiplier);
	}

	private static void SetGlobal(string name, ref int field)
	{
		Globals row = CSVManager.Tables.GetGlobalsWithName(name);
		if (row != null)
		{
			field = row.NumberValue;
		}
	}
}
