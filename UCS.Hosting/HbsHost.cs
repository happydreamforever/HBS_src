using System;
using System.IO;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using UCS.Helpers;
using UCS.WebAPI;

namespace UCS.Hosting;

// Composition root of the ASP.NET Core 3.1 server.
//
//   Generic Host (this class)
//    |- GameServerHostedService   raw game TCP gateway, optional extra TLS
//    |                            listener, READY/admin-chat notifiers
//    |- OptionalWebHostService    Kestrel + MVC: WebAPI (UseWebAPI)
//    '- OptionalWebHostService    Kestrel + static files: patch server (useCustomPatch)
//
// The game transports keep their own sockets: their ports, framing and TLS
// contract are the game client's wire protocol, not HTTP.
internal static class HbsHost
{
	// The previous ProcessExit handler waited at most 20 s for the Mongo-backed
	// player cleanup; the host's stop budget keeps that bound.
	internal static readonly TimeSpan ShutdownTimeout = TimeSpan.FromSeconds(20);

	internal static IHost Build()
	{
		return new HostBuilder()
			// Config/, Gamefiles/, Logs/ and WebAPI/HTML are resolved from the
			// deployment's working directory.
			.UseContentRoot(Directory.GetCurrentDirectory())
			.ConfigureLogging(HbsLogging.Configure)
			.ConfigureServices(ConfigureServices)
			.UseConsoleLifetime()
			.Build();
	}

	private static void ConfigureServices(IServiceCollection services)
	{
		services.Configure<HostOptions>(options => options.ShutdownTimeout = ShutdownTimeout);

		// Hosted services start in registration order and stop in reverse: the
		// game server is fully initialized before an HTTP surface answers, and
		// it is torn down after them, once no ancillary traffic can arrive.
		services.AddSingleton<IHostedService, GameServerHostedService>();

		if (Utils.ParseConfigBoolean("UseWebAPI"))
		{
			ApiOptions api = ApiOptions.Load();
			services.AddSingleton<IHostedService>(_ => new OptionalWebHostService(
				"WebAPI", api.Port, "Check APIHost/APIPort, or whether another process uses the port.", () => ApiHost.Create(api)));
		}
		if (Utils.ParseConfigBoolean("useCustomPatch"))
		{
			PatchOptions patch = PatchOptions.Load();
			services.AddSingleton<IHostedService>(_ => new OptionalWebHostService(
				"Patch server", patch.Port, "Check whether the port needs elevated rights or is used by another process.", () => PatchHost.Create(patch)));
		}
	}
}
