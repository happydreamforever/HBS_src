using System;
using System.Collections.Generic;
using Newtonsoft.Json.Linq;
using UCS.Helpers.List;

namespace UCS.Logic.Clan;

// Wire helpers for LiveReplayHeaderMessage (24118) and LiveReplayDataMessage
// (24119). libg encodes the header JSON with writeCompressableStringOrNull and
// each command list as int32 count followed by LogicCommandManager::encodeCommand
// records (int32 type, payload fields, int32 executeSubTick last).
internal static class LiveReplayWire
{
	internal static void WriteCommandCount(List<byte> data, int count)
	{
		data.AddInt(count);
	}

	internal static void WriteCommands(List<byte> data, JToken token)
	{
		if (token == null)
		{
			WriteCommandCount(data, 0);
			return;
		}

		if (token.Type == JTokenType.String)
		{
			WriteHexCommands(data, token.Value<string>());
			return;
		}

		if (token is not JArray array)
		{
			WriteCommandCount(data, 0);
			return;
		}

		WriteCommandCount(data, array.Count);
		foreach (JToken entry in array)
		{
			if (entry.Type == JTokenType.String)
			{
				data.AddRange(ParseHex(entry.Value<string>()));
				continue;
			}

			string hex = entry.Value<string>("hex") ?? entry.Value<string>("wire");
			if (!string.IsNullOrWhiteSpace(hex))
			{
				data.AddRange(ParseHex(hex));
			}
		}
	}

	private static void WriteHexCommands(List<byte> data, string hexBlob)
	{
		byte[] bytes = ParseHex(hexBlob);
		if (bytes.Length < 4)
		{
			WriteCommandCount(data, 0);
			return;
		}

		int offset = 0;
		int count = 0;
		List<byte[]> commands = new List<byte[]>();
		while (offset + 4 <= bytes.Length)
		{
			int length = ReadInt32(bytes, offset);
			offset += 4;
			if (length <= 0 || offset + length > bytes.Length)
			{
				break;
			}

			byte[] command = new byte[length];
			Buffer.BlockCopy(bytes, offset, command, 0, length);
			commands.Add(command);
			offset += length;
			count++;
		}

		if (count == 0 && bytes.Length > 0)
		{
			// Raw concatenated command blobs with no length prefix.
			WriteCommandCount(data, 1);
			data.AddRange(bytes);
			return;
		}

		WriteCommandCount(data, count);
		foreach (byte[] command in commands)
		{
			data.AddRange(command);
		}
	}

	private static byte[] ParseHex(string value)
	{
		if (string.IsNullOrWhiteSpace(value))
		{
			return Array.Empty<byte>();
		}

		string trimmed = value.Replace(" ", "").Replace("\n", "").Replace("\r", "").Replace("\t", "");
		if (trimmed.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
		{
			trimmed = trimmed.Substring(2);
		}

		if (trimmed.Length % 2 != 0)
		{
			return Array.Empty<byte>();
		}

		byte[] bytes = new byte[trimmed.Length / 2];
		for (int i = 0; i < bytes.Length; i++)
		{
			bytes[i] = Convert.ToByte(trimmed.Substring(i * 2, 2), 16);
		}
		return bytes;
	}

	private static int ReadInt32(byte[] bytes, int offset)
	{
		return (bytes[offset] << 24)
			| (bytes[offset + 1] << 16)
			| (bytes[offset + 2] << 8)
			| bytes[offset + 3];
	}
}
