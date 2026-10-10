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

	public static int getSpeedUpCostWithMultiplier(int cost_multiplier, int max_time, int rest_time)
	{
		if (cost_multiplier == 0)
		{
			return 0;
		}
		int num = getSpeedUpCost(max_time) * rest_time / 100;
		int num2 = num * cost_multiplier;
		if (num * cost_multiplier <= 0)
		{
			return 100 * (cost_multiplier / 100 * num / max_time);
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

	public static int getResourceDiamondCost(int resource_global_id, int a2, int a3, int a4)
	{
		int num = a3;
		int result = 9999999;
		int num2 = a2;
		if (a2 <= 100000000 && a3 - 1 <= 99999999)
		{
			int num3 = 2;
			if (num2 < 0)
			{
				num2 = 0;
			}
			int num4;
			int num5;
			if (num < 100001)
			{
				num4 = 150;
				num5 = 1;
			}
			else
			{
				num3 = 4;
				num4 = 30;
				num5 = 35;
			}
			int num6 = sqrt(num) / num3;
			int num7 = num6;
			int num8 = 0;
			bool flag = num6 == 1024;
			bool flag2 = num6 - 1024 < 0;
			int num9 = num7 * num7;
			int number = (((((flag2 ? 1 : 0) ^ num8) | (flag ? 1 : 0)) == 0) ? (num9 / num4 * num7) : (num9 * num7 / num4));
			int num10 = sqrt(number);
			long num11 = num10 + num5;
			int num12 = 3000001;
			if (3000001 == resource_global_id)
			{
				long num13 = 68719476750L * num11 >> 32;
				num11 = (num13 >> 5) + (num13 >> 31);
			}
			if (num > 1000000)
			{
				num2 /= 200;
				num /= 200;
			}
			long num14 = 274877907000L * num2 / num * num11 >> 32;
			result = (int)Math.Max(1L, (num14 >> 6) + (num14 >> 31));
		}
		return result;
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
