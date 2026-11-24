using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Hosting;
using UCS.Core;

namespace UCS.Hosting;

// Owns the game server's lifetime inside the host. Resources.Initialize builds
// the managers, binds the raw game listener (plus the optional additional TLS
// listener from BOOM_GAME_TLS_*) and starts the READY and admin-chat notifiers;
// Resources.Shutdown drains connected players through the Mongo-backed
// disconnect path. Neither the transports nor that path changed.
internal sealed class GameServerHostedService : IHostedService
{
	public Task StartAsync(CancellationToken cancellationToken)
	{
		// A failure here (for example Mongo-backed state that cannot load) must
		// stop the whole process with a non-zero exit code, so let it propagate.
		Resources.Initialize();
		return Task.CompletedTask;
	}

	public async Task StopAsync(CancellationToken cancellationToken)
	{
		Task shutdown = Task.Run(Resources.Shutdown);
		// The token fires when HostOptions.ShutdownTimeout elapses. Give up
		// waiting then (as the old ProcessExit handler did) instead of hanging
		// the process on a connection callback that never finishes.
		await Task.WhenAny(shutdown, Task.Delay(Timeout.Infinite, cancellationToken)).ConfigureAwait(false);
		if (shutdown.IsCompleted)
		{
			await shutdown.ConfigureAwait(false);
		}
		else
		{
			Logger.WriteWarning("Game server shutdown did not finish within " + HbsHost.ShutdownTimeout.TotalSeconds + " seconds; exiting anyway.");
		}
	}
}
