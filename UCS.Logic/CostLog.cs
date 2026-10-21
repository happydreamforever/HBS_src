using UCS.Core;

namespace UCS.Logic;

// Cost visibility for the commands where the CLIENT charges resources locally
// (502 building upgrade, 501 construction speed-up, 508 unit training, train
// speed-up): the server mirrors the client's own math — the buildings.csv
// BuildCost bundle and LogicGlobals::getSpeedUpCost for instant finishes — and
// logs the numbers through Logger.Write so they land in the server log file
// and not only on the console. Nothing here changes what anything costs; the
// deep-dive breakdown for preset loads stays in LoadoutCost, this is the
// one-line-per-action summary.
internal static class CostLog
{
	// The buildings.csv BuildCost entry of one level -> (gold, wood, stone,
	// iron). Four-part rows map straight across; the usual three-part rows are
	// (wood, stone, iron) — the same mapping BuyResourceBundleCommand.MapCost
	// applies.
	public static void MapBundle(int[] cost, out int gold, out int wood, out int stone, out int iron)
	{
		gold = 0;
		wood = 0;
		stone = 0;
		iron = 0;
		if (cost == null)
		{
			return;
		}
		if (cost.Length >= 4)
		{
			gold = cost[0];
			wood = cost[1];
			stone = cost[2];
			iron = cost[3];
			return;
		}
		if (cost.Length == 3)
		{
			wood = cost[0];
			stone = cost[1];
			iron = cost[2];
			return;
		}
		if (cost.Length == 2)
		{
			wood = cost[0];
			stone = cost[1];
			return;
		}
		if (cost.Length == 1)
		{
			wood = cost[0];
		}
	}

	// The resource bundle one upgrade level costs, plus what it would price in
	// diamonds bought back (getResourceBundlePrice), e.g.:
	//   [Cost] UpgradeBuilding player 100026 HQ (500000101) lvl 20 -> 21:
	//   gold 0, wood 5900, stone 0, iron 0 (81 diamonds if bought)
	public static void Bundle(string action, int[] cost)
	{
		MapBundle(cost, out int gold, out int wood, out int stone, out int iron);
		int diamonds = GamePlayUtil.getResourceBundlePrice(gold, wood, stone, iron);
		Logger.Write($"[Cost] {action}: gold {gold}, wood {wood}, stone {stone}, iron {iron}" +
			(diamonds > 0 ? $" ({diamonds} diamonds if bought)" : " (free)"));
	}

	// The instant-finish price of `seconds` remaining — LogicGlobals::
	// getSpeedUpCost, the same table the client's own "finish now" popover
	// prices with (SPEED_UP_COST_DIVISOR from globals.csv, 16 shipped).
	public static void InstantFinish(string what, int seconds)
	{
		int diamonds = seconds > 0 ? GamePlayUtil.getSpeedUpCost(seconds) : 0;
		Logger.Write($"[Cost] {what}: {seconds} s remaining -> {diamonds} diamonds (getSpeedUpCost)");
	}
}
