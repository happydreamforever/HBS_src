using UCS.Helpers.List;

namespace UCS.Packets.Messages.Server;

// libg LiveReplayHeaderMessage (0x5e36 = 24118): string headerJson (+0x30), int (+0x38),
// int (+0x3c), optional initial command list (+0x34).
internal class LiveReplayHeaderMessage : Message
{
	internal string HeaderJson = "{}";

	internal int Field2;

	internal int InitialStreamEndSubtick;

	public LiveReplayHeaderMessage(Device client)
		: base(client)
	{
		Identifier = 24118;
	}

	internal override void Encode()
	{
		Data.AddString(HeaderJson ?? "{}");
		Data.AddInt(Field2);
		Data.AddInt(InitialStreamEndSubtick);
		Data.AddInt(0);
	}
}

// libg LiveReplayDataMessage (0x5e37 = 24119): optional command list (+0x30), int
// streamEndSubtick (+0x34).
internal class LiveReplayDataMessage : Message
{
	internal int StreamEndSubtick;

	public LiveReplayDataMessage(Device client)
		: base(client)
	{
		Identifier = 24119;
	}

	internal override void Encode()
	{
		Data.AddInt(0);
		Data.AddInt(StreamEndSubtick);
	}
}

// libg LiveReplayFailedMessage (0x5e3f = 24127): one int reason (+0x30).
internal class LiveReplayFailedMessage : Message
{
	internal int Reason;

	public LiveReplayFailedMessage(Device client)
		: base(client)
	{
		Identifier = 24127;
	}

	internal override void Encode()
	{
		Data.AddInt(Reason);
	}
}
