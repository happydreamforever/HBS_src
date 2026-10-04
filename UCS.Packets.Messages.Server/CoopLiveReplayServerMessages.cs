using System.Collections.Generic;
using Newtonsoft.Json.Linq;
using UCS.Helpers.List;
using UCS.Logic.Clan;

namespace UCS.Packets.Messages.Server;

// libg LiveReplayHeaderMessage (0x5e36 = 24118):
//   LogicCompressibleString headerJson (+0x30)
//   int32 field2 (+0x38)
//   int32 initialStreamEndSubtick (+0x3c)
//   int32 initialCommandCount
//   initialCommandCount × LogicCommand wire blobs
internal class LiveReplayHeaderMessage : Message
{
	internal string HeaderJson = "{}";

	internal int Field2;

	internal int InitialStreamEndSubtick;

	internal JToken InitialCommands;

	public LiveReplayHeaderMessage(Device client)
		: base(client)
	{
		Identifier = 24118;
	}

	internal override void Encode()
	{
		Data.AddCompressed(HeaderJson ?? "{}", addbool: true);
		Data.AddInt(Field2);
		Data.AddInt(InitialStreamEndSubtick);
		LiveReplayWire.WriteCommands(Data, InitialCommands);
	}
}

// libg LiveReplayDataMessage (0x5e37 = 24119):
//   int32 streamEndSubtick (+0x34)
//   int32 commandCount
//   commandCount × LogicCommand wire blobs
internal class LiveReplayDataMessage : Message
{
	internal int StreamEndSubtick;

	internal JToken DataCommands;

	public LiveReplayDataMessage(Device client)
		: base(client)
	{
		Identifier = 24119;
	}

	internal override void Encode()
	{
		Data.AddInt(StreamEndSubtick);
		LiveReplayWire.WriteCommands(Data, DataCommands);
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
