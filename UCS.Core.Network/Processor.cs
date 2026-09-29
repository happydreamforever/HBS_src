using System;
using UCS.Packets;

namespace UCS.Core.Network;

internal static class Processor
{
	internal static void Recept(this Message Message)
	{
		Message.Decrypt();
		Message.Decode();
		Message.Process();
	}

	internal static void Send(this Message Message)
	{
		try
		{
			lock (Message.Device.SendSyncRoot)
			{
				Message.Encode();
				Message.Encrypt();
				Resources.Gateway.Send(Message);
				Logger.Write($"{Message.GetType().ToString()} ({Message.Identifier})  has been sent.");
			}
			Message.Process();
		}
		catch (Exception ex)
		{
			// A throw inside Encode() used to vanish silently - the client then waits
			// forever for a message that never arrives (e.g. 24101 -> stuck at the
			// loading screen with no server-side trace of why).
			Logger.WriteError($"{Message.GetType().ToString()} ({Message.Identifier}) failed to send: {ex}");
		}
	}

	internal static Command Handle(this Command Command)
	{
		Command.Encode();
		return Command;
	}
}
