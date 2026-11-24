using System;
using System.IO;
using System.Net;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using UCS.Core;
using UCS.Hosting;

namespace UCS.WebAPI;

// Kestrel host for the JSON/HTML WebAPI (UseWebAPI=true).
internal static class ApiHost
{
	internal static IWebHost Create(ApiOptions options)
	{
		// Resolve here, not at configuration time, so a bad APIHost is reported
		// as a contained WebAPI start failure.
		IPAddress address = options.ResolveBindAddress();
		Logger.Write("[WebAPI] binding " + address + ":" + options.Port + " (" + Environment.Version + ")");
		return new WebHostBuilder()
			.UseKestrel(kestrel =>
			{
				kestrel.AddServerHeader = false;
				// Same bounds as the hand-written reader: 1 MiB per request and
				// 15 s for a client to deliver its request line and headers.
				kestrel.Limits.MaxRequestBodySize = 1024 * 1024;
				kestrel.Limits.RequestHeadersTimeout = TimeSpan.FromSeconds(15);
				kestrel.Listen(address, options.Port);
			})
			.UseContentRoot(Directory.GetCurrentDirectory())
			.ConfigureLogging(HbsLogging.Configure)
			.ConfigureServices(services => services.AddSingleton(new AuthService(string.Empty)))
			.UseStartup<ApiStartup>()
			.Build();
	}
}

// Kestrel host for the optional patch file server (useCustomPatch=true).
internal static class PatchHost
{
	internal static IWebHost Create(PatchOptions options)
	{
		return new WebHostBuilder()
			.UseKestrel(kestrel =>
			{
				kestrel.AddServerHeader = false;
				kestrel.Listen(IPAddress.Any, options.Port);
			})
			.UseContentRoot(Directory.GetCurrentDirectory())
			.ConfigureLogging(HbsLogging.Configure)
			.UseStartup<PatchStartup>()
			.Build();
	}
}
