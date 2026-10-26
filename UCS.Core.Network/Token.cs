using System;
using System.Collections.Generic;
using System.Net.Sockets;
using UCS.Packets;

namespace UCS.Core.Network;

internal class Token
{
	internal bool Aborting;
	internal int Disconnected;

	internal SocketAsyncEventArgs Args;

	internal byte[] Buffer;

	internal Device Device;

	internal int Offset;

	internal List<byte> Packet;

	internal Token(SocketAsyncEventArgs Args, Device Device)
	{
		this.Device = Device;
		this.Device.Token = this;
		this.Args = Args;
		this.Args.UserToken = this;
		Buffer = new byte[2048];
		Packet = new List<byte>(2048);
	}

	internal void SetData()
	{
		byte[] array = new byte[Args.BytesTransferred];
		Array.Copy(Args.Buffer, 0, array, 0, Args.BytesTransferred);
		Packet.AddRange(array);
	}

	internal void Process()
	{
		Device.Process(Packet.ToArray());
	}

	internal void Reset()
	{
		Offset = 0;
		Packet.Clear();
	}

	// After Device.Process consumed every complete frame, replace the
	// accumulated bytes with the unconsumed tail (a frame still in flight).
	// Device.Process is the only consumer and runs under the device's
	// processing lock, so the swap cannot race an in-flight SetData append.
	internal void KeepTail(byte[] consumed, int offset)
	{
		Packet.Clear();
		for (int i = offset; i < consumed.Length; i++)
		{
			Packet.Add(consumed[i]);
		}
	}
}
