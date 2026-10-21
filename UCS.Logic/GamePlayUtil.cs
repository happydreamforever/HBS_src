using System;
using UCS.Core;
using UCS.Files.CSV_Logic;

namespace UCS.Logic;

internal class GamePlayUtil
{
	private const int CONST_616 = 16;

	private const int CONST_155 = 2;

	private const int CONST_624 = 150;

	private const int CONST_636 = 50;

	private const int CONST_157 = 4;

	private const int CONST_632 = 30;

	private const int OFSUB_VALUE = 0;

	private const int GoldData = 3000001;

	private static int sqrt(int number)
	{
		if (number < 0)
		{
			throw new ArgumentException("不能对负数开平方");
		}
		double d = Math.Sqrt(number);
		return (int)Math.Floor(d);
	}

	public static int getSpeedUpCost(int a2)
	{
		bool flag = false;
		int num = sqrt(50 * (a2 / 60));
		int num2 = sqrt(num * num * num);
		int val = num2 / 16;
		return Math.Max(1, val);
	}

	public static int getSpeedUpCostDeepsea(int remainingSeconds)
	{
		if (remainingSeconds <= 0)
		{
			return 0;
		}
		Globals multiplier = CSVManager.Tables.GetGlobalsWithName("DIAMOND_COST_MULTIPLIER_DEEPSEA");
		int percentage = multiplier?.NumberValue ?? 100;
		return Math.Max(1, getSpeedUpCost(remainingSeconds) * percentage / 100);
	}

	// LogicGamePlayUtil::getSpeedUpCostCreateArtifacts(remaining, buildTime) — libg
	// 0x2fb236: tail-calls getSpeedUpCostWithMultiplier(remaining, buildTime,
	// G[0x1f4]) with G[0x1f4] = DIAMOND_COST_MULTIPLIER_CREATE_ARTIFACTS, arguments
	// passed positionally in the client's order (0 remaining -> free).
	// LogicSpeedUpCreateArtifactCommand::execute 0x2b5584 prices 523 with it.
	public static int getSpeedUpCostCreateArtifacts(int remaining_time, int build_time)
	{
		Globals multiplier = CSVManager.Tables.GetGlobalsWithName("DIAMOND_COST_MULTIPLIER_CREATE_ARTIFACTS");
		int costMultiplier = multiplier?.NumberValue ?? 100;
		return getSpeedUpCostWithMultiplier(remaining_time, build_time, costMultiplier);
	}

	public static int getSpeedUpCostUpgradeBuildings(int remainingSeconds, int totalSeconds)
	{
		int multiplier = CSVManager.Tables.GetGlobalsWithName("DIAMOND_COST_MULTIPLIER_UPGRADE_BUILDINGS")?.NumberValue ?? 100;
		return getSpeedUpCostWithMultiplier(remainingSeconds, totalSeconds, multiplier);
	}

	// Native order: remaining, total, percentage (0x2faf0d). Price the full
	// duration once, scale by remaining/total, then round UP. Pricing remaining
	// alone follows a different curve and diverges after waiting partway.
	public static int getSpeedUpCostWithMultiplier(int remainingSeconds, int totalSeconds, int percentage)
	{
		if (remainingSeconds <= 0 || totalSeconds <= 0 || percentage <= 0) return 0;
		long fullCost = (long)getSpeedUpCost(totalSeconds) * percentage / 100;
		long scaled = fullCost * remainingSeconds;
		return (int)Math.Min(int.MaxValue, (scaled + totalSeconds - 1) / totalSeconds);
	}

	public static int getSpeedUpCostWithMultiplierOptimized(int max_time, int rest_time)
	{
		return Math.Max(1, getSpeedUpCostWithMultiplier(rest_time, max_time, 100));
	}

	// Native 0x2fb26f: missing amount / full required amount; the curve is
	// chosen by the full amount, with a ratio quantized to 1/200. a4 is legacy.
	public static int getResourceDiamondCost(int resource_global_id, int missing, int required, int a4)
	{
		if (missing > 100000000 || required < 1 || required > 100000000) return 9999999;
		missing = Math.Max(0, missing);
		bool big = required > 100000;
		int divisor1 = CSVManager.Tables.GetGlobalsWithName(big ? "BIG_RESOURCE_BUYING_COST_DIVISOR_1" : "RESOURCE_BUYING_COST_DIVISOR_1")?.NumberValue ?? (big ? 4 : 2);
		int divisor2 = CSVManager.Tables.GetGlobalsWithName(big ? "BIG_RESOURCE_BUYING_COST_DIVISOR_2" : "RESOURCE_BUYING_COST_DIVISOR_2")?.NumberValue ?? (big ? 30 : 150);
		int x = sqrt(required) / Math.Max(1, divisor1);
		long cube = x > 1024 ? (long)x * x / Math.Max(1, divisor2) * x : (long)x * x * x / Math.Max(1, divisor2);
		long fullCost = (long)Math.Floor(Math.Sqrt(cube)) + (big ? 35 : 1);
		if (resource_global_id == 3000001)
			fullCost = fullCost * (CSVManager.Tables.GetGlobalsWithName("RESOURCE_BUYING_COIN_MULTIPLIER")?.NumberValue ?? 50) / 100;
		if (required > 10000000) { missing /= 200; required /= 200; }
		long ratio = 200L * missing / required;
		return (int)Math.Max(1, Math.Min(int.MaxValue, fullCost * ratio / 200));
	}

	public static int getResourceBundlePrice(int gold, int wood, int stone, int iron)
	{
		int num = 0;
		if (gold > 0)
		{
			num += getResourceDiamondCost(3000001, gold, gold, 114514);
		}
		if (wood > 0)
		{
			num += getResourceDiamondCost(3000002, wood, wood, 114514);
		}
		if (stone > 0)
		{
			num += getResourceDiamondCost(3000003, stone, stone, 114514);
		}
		if (iron > 0)
		{
			num += getResourceDiamondCost(3000004, iron, iron, 114514);
		}
		return num;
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
}
