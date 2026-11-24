using System;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using UCS.Core;
using UCS.Helpers;

namespace UCS.WebAPI;

// APIHost/APIPort from Config/server.properties, with the same rules the
// hand-written listener used.
internal sealed class ApiOptions
{
	internal string Host { get; private set; }

	internal int Port { get; private set; }

	internal static ApiOptions Load()
	{
		int port = Utils.ParseConfigInt("APIPort");
		if (port == 80)
		{
			Logger.Say("Can't start the API on Port 80 using now default Port(8088)");
			port = 8088;
		}
		string host = Utils.ParseConfigString("APIHost", "*");
		return new ApiOptions { Host = string.IsNullOrWhiteSpace(host) ? "*" : host, Port = port };
	}

	// IPv4 only, like the game listener: the client IP recorded by /api/login
	// is matched against the IPv4 address of the later game connection.
	internal IPAddress ResolveBindAddress()
	{
		if (Host == "*" || Host == "+" || Host == "0.0.0.0")
		{
			return IPAddress.Any;
		}
		if (Host.Equals("localhost", StringComparison.OrdinalIgnoreCase))
		{
			return IPAddress.Loopback;
		}
		if (IPAddress.TryParse(Host, out IPAddress address))
		{
			return address;
		}
		return Dns.GetHostAddresses(Host).First(x => x.AddressFamily == AddressFamily.InterNetwork);
	}
}

// The optional patch file server (useCustomPatch). PatchPort is optional and
// defaults to the historical 89, a privileged port on Linux, so a non-root
// deployment can move it.
internal sealed class PatchOptions
{
	internal int Port { get; private set; }

	internal static PatchOptions Load() =>
		new PatchOptions { Port = int.Parse(Utils.ParseConfigString("PatchPort", "89")) };
}
