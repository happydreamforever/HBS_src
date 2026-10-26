using System;
using System.Globalization;
using System.Security.Cryptography.X509Certificates;
using UCS.Core.Settings;

namespace UCS.Core.Network;

// Settings for the try_25 additional TLS listener. Validate before starting
// databases/listeners; the normal ServerPort continues to carry raw game TCP.
internal sealed class HbsTlsOptions : IDisposable
{
	internal X509Certificate2 Certificate { get; private set; }
	internal int Port { get; private set; }
	internal int MaximumPayload { get; private set; }
	internal int MaximumConnections { get; private set; }
	internal int HandshakeTimeoutMs { get; private set; }
	internal int WriteTimeoutMs { get; private set; }

	internal static HbsTlsOptions LoadFromEnvironment()
	{
		string path = Environment.GetEnvironmentVariable("BOOM_GAME_TLS_PFX");
		if (string.IsNullOrWhiteSpace(path)) return null;
		var options = new HbsTlsOptions
		{
			Port = ReadInt("BOOM_GAME_TLS_PORT", 19339, 1, 65535),
			MaximumPayload = ReadInt("BOOM_GAME_TLS_MAX_PAYLOAD", 1048576, 0, 0xffffff),
			MaximumConnections = ReadInt("BOOM_GAME_TLS_MAX_CONNECTIONS", Constants.MaxOnlinePlayers, 1, int.MaxValue),
			HandshakeTimeoutMs = ReadInt("BOOM_GAME_TLS_HANDSHAKE_TIMEOUT_SECONDS", 10, 1, 600) * 1000,
			WriteTimeoutMs = ReadInt("BOOM_GAME_TLS_WRITE_TIMEOUT_SECONDS", 10, 1, 600) * 1000
		};
		try
		{
			options.Certificate = new X509Certificate2(path,
				Environment.GetEnvironmentVariable("BOOM_GAME_TLS_PFX_PASSWORD"), X509KeyStorageFlags.EphemeralKeySet);
			if (!options.Certificate.HasPrivateKey)
				throw new ArgumentException("BOOM_GAME_TLS_PFX must contain the server private key");
			DateTime now = DateTime.UtcNow;
			if (now < options.Certificate.NotBefore.ToUniversalTime() || now > options.Certificate.NotAfter.ToUniversalTime())
				throw new ArgumentException("BOOM_GAME_TLS_PFX certificate is outside its validity period");
			return options;
		}
		catch { options.Dispose(); throw; }
	}

	private static int ReadInt(string name, int fallback, int minimum, int maximum)
	{
		string setting = Environment.GetEnvironmentVariable(name);
		int value = fallback;
		if ((setting != null && !int.TryParse(setting, NumberStyles.None, CultureInfo.InvariantCulture, out value))
			|| value < minimum || value > maximum)
			throw new ArgumentException(name + " must be " + minimum + ".." + maximum);
		return value;
	}

	public void Dispose() { Certificate?.Dispose(); }
}
