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
#if HBS_NATIVE
                if (Message.Device.NativeTransport != null)
                {
                    var context = UCS.Core.Distribution.Native.NativeFrameContext.Current;
                    if (context == null || context.SessionId != Message.Device.NativeSessionId)
                        throw new InvalidOperationException("Cross-player native sends require the owner effect queue");
                }
#endif
				Message.Encode();
				Message.Encrypt();
				if (Message.Device.NativeTransport != null) Message.Device.NativeTransport.Send(Message.ToBytes);
                else Resources.Gateway.Send(Message);
				Logger.Write($"{Message.GetType().ToString()} ({Message.Identifier})  has been sent.");
			}
			Message.Process();
			Message.AfterSend();
		}
		catch (Exception ex)
		{
            if (Message.Device.NativeTransport != null) { Message.Device.NativeFailure?.Invoke(ex); throw; }
			Logger.Write($"[Processor] failed to send {Message.GetType()} ({Message.Identifier}): {ex.GetType().Name}: {ex.Message}");
			Logger.Write($"[Processor] stack: {ex.StackTrace}");
		}
	}

	internal static Command Handle(this Command Command)
	{
		Command.Encode();
		return Command;
	}
}
