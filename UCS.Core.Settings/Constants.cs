using System.Reflection;
using UCS.Helpers;

namespace UCS.Core.Settings;

internal class Constants
{
	public const int CleanInterval = 6000;

	internal const int SendBuffer = 2048;

	internal const int ReceiveBuffer = 2048;

	public static string Version = Assembly.GetExecutingAssembly().GetName().Version.ToString();

	public static string Build = "32";

	public static bool UseCacheServer
	{
		get
		{
			return Utils.ParseConfigBoolean("CacheServer");
		}
	}

	public static int MaxOnlinePlayers
	{
		get
		{
			return Utils.ParseConfigInt("MaxOnlinePlayers");
		}
	}
}
