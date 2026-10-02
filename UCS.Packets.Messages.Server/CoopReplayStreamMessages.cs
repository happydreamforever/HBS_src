using System;
using UCS.Core;
using UCS.Core.Network;
using UCS.Helpers.List;

namespace UCS.Packets.Messages.Server;

// The live-replay stream the client plays for a coop raid replay. Wire proven
// against the CLIENT-side decoders in libg (30.125):
//
//   LiveReplayHeaderMessage::decode (@0x31f8c9):
//     LogicCompressibleString headerJson  -> +0x30 (readCompressableStringOrNull)
//     int32 field2                        -> +0x38
//     int32 initialStreamEndSubtick       -> +0x3c
//     int32 initialCommandCount (cap 512) + count x LogicCommand blobs
//   LiveReplayDataMessage::decode (@0x31f619):
//     int32 streamEndSubtick              -> +0x34
//     int32 commandCount (cap 512, "command count is too high!" beyond)
//                                       + count x LogicCommand blobs
//
// Each command blob is byte-for-byte what LogicCommandManager::decodeCommand
// reads: the int command id followed by that command's fields — exactly the
// slices the client sent us inside 14102 batches.
//
// NOTE: the identifiers intentionally mirror the uncommitted WIP classes
// (LiveReplayHeaderMessage etc. in CoopLiveReplayServerMessages.cs) — those
// files stay dirty/untracked by rule, so these senders carry distinct class
// names and live on the committed branch.

// libg 0x5e36 = 24118.
internal class CoopReplayHeaderMessage : Message
{
	internal string HeaderJson = "{}";

	internal int Field2;

	internal int InitialStreamEndSubtick;

	public CoopReplayHeaderMessage(Device client)
		: base(client)
	{
		Identifier = 24118;
	}

	internal override void Encode()
	{
		// AddCompressed = [bool present][compressible data], what
		// ByteStreamHelper::readCompressableStringOrNull expects.
		Data.AddCompressed(HeaderJson ?? "{}");
		Data.AddInt(Field2);
		Data.AddInt(InitialStreamEndSubtick);
		Data.AddInt(0); // initialCommandCount — the raid's commands ride 24119
	}
}

// libg 0x5e37 = 24119.
internal class CoopReplayDataMessage : Message
{
	internal int StreamEndSubtick;

	internal byte[][] Commands = Array.Empty<byte[]>();

	public CoopReplayDataMessage(Device client)
		: base(client)
	{
		Identifier = 24119;
	}

	internal override void Encode()
	{
		Data.AddInt(StreamEndSubtick);
		Data.AddInt(Commands.Length);
		foreach (byte[] command in Commands)
		{
			if (command != null && command.Length > 0)
			{
				Data.AddRange(command);
			}
		}
	}
}

// libg 0x5e3f = 24127.
internal class CoopReplayFailedMessage : Message
{
	internal int Reason;

	public CoopReplayFailedMessage(Device client)
		: base(client)
	{
		Identifier = 24127;
	}

	internal override void Encode()
	{
		Data.AddInt(Reason);
	}
}
