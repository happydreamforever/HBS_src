using System;
using Microsoft.Extensions.Logging;
using UCS.Core;

namespace UCS.Hosting;

// ASP.NET Core / Kestrel diagnostics go through the server's own Logger so they
// land in the same console and Logs/ file as every other message, honoring the
// LogLevel setting in server.properties.
internal static class HbsLogging
{
	internal static void Configure(ILoggingBuilder logging)
	{
		logging.ClearProviders();
		logging.AddProvider(new HbsLoggerProvider());
		// Framework chatter ("Now listening on", per-request traces) stays out
		// of the game log; warnings and errors still come through.
		logging.SetMinimumLevel(LogLevel.Warning);
	}
}

internal sealed class HbsLoggerProvider : ILoggerProvider
{
	public ILogger CreateLogger(string categoryName) => new HbsLogger(categoryName);

	public void Dispose() { }

	private sealed class HbsLogger : ILogger
	{
		private readonly string _category;

		internal HbsLogger(string category) { _category = category; }

		public IDisposable BeginScope<TState>(TState state) => NullScope.Instance;

		public bool IsEnabled(LogLevel logLevel) => logLevel != LogLevel.None;

		public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception exception, Func<TState, Exception, string> formatter)
		{
			if (!IsEnabled(logLevel)) return;
			string message = _category + ": " + formatter(state, exception);
			if (exception != null) message += Environment.NewLine + exception;
			switch (logLevel)
			{
				case LogLevel.Trace:
				case LogLevel.Debug:
					Logger.WriteDebug(message);
					break;
				case LogLevel.Information:
					Logger.Write(message);
					break;
				case LogLevel.Warning:
					Logger.WriteWarning(message);
					break;
				default:
					Logger.WriteError(message);
					break;
			}
		}
	}

	private sealed class NullScope : IDisposable
	{
		internal static readonly NullScope Instance = new NullScope();

		public void Dispose() { }
	}
}
