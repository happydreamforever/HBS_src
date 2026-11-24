using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Hosting;
using UCS.Core;

namespace UCS.Hosting;

// Runs one Kestrel web host (the WebAPI or the patch server) beside the game
// server. These HTTP surfaces are auxiliary: a busy or privileged port must not
// take the game gateway down, which the hand-written listeners guaranteed by
// logging the bind failure and carrying on. A single ConfigureWebHost* on the
// main host would make Kestrel's bind failure fatal for the whole process, so
// each surface gets its own host and its failure stays contained here.
internal sealed class OptionalWebHostService : IHostedService
{
	private readonly string _name;
	private readonly int _port;
	private readonly string _failureHint;
	private readonly Func<IWebHost> _create;
	private IWebHost _host;

	internal OptionalWebHostService(string name, int port, string failureHint, Func<IWebHost> create)
	{
		_name = name;
		_port = port;
		_failureHint = failureHint;
		_create = create;
	}

	public async Task StartAsync(CancellationToken cancellationToken)
	{
		IWebHost host = null;
		try
		{
			host = _create();
			await host.StartAsync(cancellationToken).ConfigureAwait(false);
			_host = host;
			Logger.Say("The " + _name + " has been started on '" + _port + "'");
		}
		catch (Exception ex)
		{
			host?.Dispose();
			Logger.WriteError(_name + " failed to start on port " + _port + ": " + ex.Message);
			Logger.WriteError("The game socket will keep running. " + _failureHint);
		}
	}

	public async Task StopAsync(CancellationToken cancellationToken)
	{
		IWebHost host = Interlocked.Exchange(ref _host, null);
		if (host == null) return;
		try { await host.StopAsync(cancellationToken).ConfigureAwait(false); }
		finally { host.Dispose(); }
	}
}
