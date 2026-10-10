namespace UCS.Logic.Manager;

/// <summary>
/// Boom 30.125 LogicRandom. The right shift is deliberately arithmetic because
/// the native generator operates on a signed 32-bit integer.
/// </summary>
internal sealed class CoopClientLogicRandom
{
	private int state;

	internal CoopClientLogicRandom(int seed)
	{
		state = seed;
	}

	internal int State => state;

	internal int Rand(int max)
	{
		if (max < 1)
		{
			return 0;
		}

		state = Iterate(state);
		int magnitude = state >= 0 ? state : unchecked(-state);
		return magnitude % max;
	}

	internal static int Iterate(int value)
	{
		unchecked
		{
			if (value == 0)
			{
				value = -1;
			}

			value ^= value << 13;
			value ^= value >> 17;
			value ^= value << 5;
			return value;
		}
	}
}
