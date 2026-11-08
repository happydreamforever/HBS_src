using System;
using System.Threading;
using UCS.Core.Network;
using UCS.Helpers;

namespace UCS.Core;

internal class Resources
{
	internal static Random Random;

	internal static Gateway Gateway;

	internal static DatabaseManager DatabaseManager;

	internal static Loader Loader;

	internal static ReadyNotifier ReadyNotifier;

	internal static AdminChatNotifier AdminChatNotifier;

	private static int _stopping;

	internal static void Initialize()
	{
		HbsTlsOptions tls = HbsTlsOptions.LoadFromEnvironment();
		try
		{
			UCS.Core.Distribution.RankingService.StartClient();
			Loader = new Loader();
			Random = new Random();
			DatabaseManager = new DatabaseManager();
			Gateway = new Gateway(tls);
			ReadyNotifier = new ReadyNotifier();
			ReadyNotifier.Start(int.Parse(Utils.ParseConfigString("ReadyNotifierPort", "9877")));
			AdminChatNotifier = new AdminChatNotifier(int.Parse(Utils.ParseConfigString("AdminChatNotifierPort", "9878")));
			AdminChatNotifier.Start();
		}
		catch
		{
			Shutdown();
			tls?.Dispose();
			throw;
		}
	}

	internal static void Shutdown()
	{
		if (Interlocked.Exchange(ref _stopping, 1) != 0) return;
		// Stop accepting ancillary traffic before draining game connections. Their
		// existing disconnect path saves to Mongo and retains failed dirty saves.
		try { ReadyNotifier?.Stop(); }
		finally
		{
			try { AdminChatNotifier?.Stop(); }
			finally
			{
				try { UCS.WebAPI.API.Stop(); }
				finally
				{
					try { Gateway?.Dispose(); }
					finally { UCS.Core.Distribution.RankingService.StopClient(); }
				}
			}
		}
	}
}
