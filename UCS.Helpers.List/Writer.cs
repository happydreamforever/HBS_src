using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using UCS.Core;
using UCS.Utilities.ZLib;

namespace UCS.Helpers.List;

internal static class Writer
{
	public static void AddByte(this List<byte> _Packet, int _Value)
	{
		_Packet.Add((byte)_Value);
	}

	public static void AddInt(this List<byte> _Packet, int _Value)
	{
		_Packet.AddRange(BitConverter.GetBytes(_Value).Reverse());
	}

	public static void AddUInt24(this List<byte> _Packet, int _Value)
	{
		List<byte> list = BitConverter.GetBytes(_Value).ToList();
		list.RemoveAt(3);
		_Packet.AddRange(list.ToArray().Reverse());
	}

	public static void AddVInt(this List<byte> _Packet, int Value)
	{
		if (Value >= 0)
		{
			if (Value >= 64)
			{
				if (Value >= 8192)
				{
					if (Value >= 1048576)
					{
						if (Value >= 134217728)
						{
							_Packet.Add((byte)((Value & 0x3F) | 0x80));
							_Packet.Add((byte)(((Value >> 6) & 0x7F) | 0x80));
							_Packet.Add((byte)(((Value >> 13) & 0x7F) | 0x80));
							_Packet.Add((byte)(((Value >> 20) & 0x7F) | 0x80));
							_Packet.Add((byte)((Value >> 27) & 0xF));
						}
						else
						{
							_Packet.Add((byte)((Value & 0x3F) | 0x80));
							_Packet.Add((byte)(((Value >> 6) & 0x7F) | 0x80));
							_Packet.Add((byte)(((Value >> 13) & 0x7F) | 0x80));
							_Packet.Add((byte)((Value >> 20) & 0x7F));
						}
					}
					else
					{
						_Packet.Add((byte)((Value & 0x3F) | 0x80));
						_Packet.Add((byte)(((Value >> 6) & 0x7F) | 0x80));
						_Packet.Add((byte)((Value >> 13) & 0x7F));
					}
				}
				else
				{
					_Packet.Add((byte)((Value & 0x3F) | 0x80));
					_Packet.Add((byte)((Value >> 6) & 0x7F));
				}
			}
			else
			{
				_Packet.Add((byte)(Value & 0x3F));
			}
		}
		else if (Value <= -64)
		{
			if (Value <= -8192)
			{
				if (Value <= -1048576)
				{
					if (Value <= -134217728)
					{
						_Packet.Add((byte)((Value & 0x3F) | 0xC0));
						_Packet.Add((byte)(((Value >> 6) & 0x7F) | 0x80));
						_Packet.Add((byte)(((Value >> 13) & 0x7F) | 0x80));
						_Packet.Add((byte)(((Value >> 20) & 0x7F) | 0x80));
						_Packet.Add((byte)((Value >> 27) & 0xF));
					}
					else
					{
						_Packet.Add((byte)((Value & 0x3F) | 0xC0));
						_Packet.Add((byte)(((Value >> 6) & 0x7F) | 0x80));
						_Packet.Add((byte)(((Value >> 13) & 0x7F) | 0x80));
						_Packet.Add((byte)((Value >> 20) & 0x7F));
					}
				}
				else
				{
					_Packet.Add((byte)((Value & 0x3F) | 0xC0));
					_Packet.Add((byte)(((Value >> 6) & 0x7F) | 0x80));
					_Packet.Add((byte)((Value >> 13) & 0x7F));
				}
			}
			else
			{
				_Packet.Add((byte)((Value & 0x3F) | 0xC0));
				_Packet.Add((byte)((Value >> 6) & 0x7F));
			}
		}
		else
		{
			_Packet.Add((byte)((Value & 0x3F) | 0x40));
		}
	}

	public static void AddIntEndian(this List<byte> _Packet, int _Value)
	{
		_Packet.AddRange(BitConverter.GetBytes(_Value));
	}

	public static void AddInt(this List<byte> _Packet, int _Value, int _Skip)
	{
		_Packet.AddRange(BitConverter.GetBytes(_Value).Reverse().Skip(_Skip));
	}

	public static void AddLong(this List<byte> _Packet, long _Value)
	{
		_Packet.AddRange(BitConverter.GetBytes(_Value).Reverse());
	}

	public static void AddLong(this List<byte> _Packet, long _Value, int _Skip)
	{
		_Packet.AddRange(BitConverter.GetBytes(_Value).Reverse().Skip(_Skip));
	}

	public static void AddBool(this List<byte> _Packet, bool _Value)
	{
		_Packet.Add((byte)(_Value ? 1 : 0));
	}

	/// <summary>
	/// Packs consecutive native bools into ONE wire byte, LSB-first. The client's
	/// bool reader (stream vtable+0x50 -> 0x39ec34) consumes 1 bit per bool and
	/// any multi-byte read (readInt core 0x39e968 resets the bit cursor and reads
	/// from the byte cursor) discards the rest of the partial byte — so N
	/// consecutive bools occupy ceil-to-a-byte bits, NOT N bytes. A lone bool
	/// followed by an int/long/string is safe as a full AddBool byte; two or more
	/// in a row must go through this helper or every later field desyncs.
	/// </summary>
	public static void AddBoolBits(this List<byte> _Packet, params bool[] _Values)
	{
		byte b = 0;
		for (int i = 0; i < _Values.Length && i < 8; i++)
		{
			if (_Values[i])
			{
				b |= (byte)(1 << i);
			}
		}
		_Packet.Add(b);
	}

	public static void AddString(this List<byte> _Packet, string _Value)
	{
		if (_Value == null)
		{
			_Packet.AddRange(BitConverter.GetBytes(-1).Reverse());
			return;
		}
		byte[] bytes = Encoding.UTF8.GetBytes(_Value);
		_Packet.AddInt(bytes.Length);
		_Packet.AddRange(bytes);
	}

	public static void AddByteArray(this List<byte> list, byte[] data)
	{
		if (data == null)
		{
			list.AddInt(-1);
			return;
		}
		list.AddInt(data.Length);
		list.AddRange(data);
	}

	public static void AddUShort(this List<byte> _Packet, ushort _Value)
	{
		_Packet.AddRange(BitConverter.GetBytes(_Value).Reverse());
	}

	public static void AddCompressed(this List<byte> _Packet, string _Value, bool addbool = true)
	{
		if (addbool)
		{
			_Packet.AddBool(_Value: true);
		}
		byte[] array = ZlibStream.CompressString(_Value);
		_Packet.AddInt(array.Length + 4);
		_Packet.AddRange(BitConverter.GetBytes(_Value.Length));
		_Packet.AddRange(array);
	}

	/// <summary>
	/// Writes a byte-aligned optional LogicCompressibleString. The native
	/// protocol packs the outer "value present" flag and the inner
	/// "compressed" flag into bits 0 and 1 of the same byte.
	/// </summary>
	public static void AddOptionalCompressed(this List<byte> packet, string value)
	{
		if (value == null)
		{
			packet.AddByte(0);
			return;
		}

		byte[] raw = Encoding.UTF8.GetBytes(value);
		byte[] compressed = ZlibStream.CompressBuffer(raw);
		packet.AddByte(3);
		packet.AddInt(compressed.Length + 4);
		packet.AddRange(BitConverter.GetBytes(raw.Length));
		packet.AddRange(compressed);
	}

	public static List<byte> GetCompressed(string _Value, bool addbool = true)
	{
		List<byte> list = new List<byte>();
		if (addbool)
		{
			list.AddBool(_Value: true);
		}
		byte[] array = ZlibStream.CompressString(_Value);
		list.AddInt(array.Length + 4);
		list.AddRange(BitConverter.GetBytes(_Value.Length));
		list.AddRange(array);
		return list;
	}

	public static void AddHexa(this List<byte> _Packet, string _Value)
	{
		_Packet.AddRange(_Value.HexaToBytes());
	}

	public static byte[] HexaToBytes(this string _Value)
	{
		string _Tmp = _Value.Replace("-", string.Empty);
		return (from x in Enumerable.Range(0, _Tmp.Length)
			where x % 2 == 0
			select Convert.ToByte(_Tmp.Substring(x, 2), 16)).ToArray();
	}

	public static string BytesToHexa(this List<byte> _Packet)
	{
		StringBuilder stringBuilder = new StringBuilder();
		foreach (byte item in _Packet)
		{
			stringBuilder.AppendFormat("{0:X2}", item);
		}
		return stringBuilder.ToString();
	}

	internal static void Shuffle<T>(this IList<T> List)
	{
		int num = List.Count;
		while (num > 1)
		{
			num--;
			int index = Resources.Random.Next(num + 1);
			T value = List[index];
			List[index] = List[num];
			List[num] = value;
		}
	}
}
