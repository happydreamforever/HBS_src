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
		Message.TrySend();
	}

	// Battle admission must be able to roll back when the battlefield packet
	// cannot be encoded or queued. Existing fire-and-forget callers keep Send.
	internal static bool TrySend(this Message Message)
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
			Message.AfterSend();
			return true;
		}
		catch (Exception ex)
		{
			Logger.Write($"[Processor] failed to send {Message.GetType()} ({Message.Identifier}): {ex.GetType().Name}: {ex.Message}");
			Logger.Write($"[Processor] stack: {ex.StackTrace}");
			return false;
		}
	}

	internal static Command Handle(this Command Command)
	{
		Command.Encode();
		return Command;
	}
}
