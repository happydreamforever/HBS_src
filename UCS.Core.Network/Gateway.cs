using System;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using UCS.Core.Settings;
using UCS.Helpers;
using UCS.Packets;

namespace UCS.Core.Network;

internal class Gateway : IDisposable
{
	private readonly HbsTlsOptions _tlsOptions;
	private readonly HbsTlsAdapter _tlsAdapter;
	private int _stopping;
	internal int ConnectedSockets;

	internal Socket Listener;

	internal Socket Listener2;

	internal Mutex Mutex;

	internal SocketAsyncEventArgsPool ReadPool;

	internal SocketAsyncEventArgsPool WritePool;

	internal Gateway(HbsTlsOptions tlsOptions = null)
	{
		_tlsOptions = tlsOptions;
		ReadPool = new SocketAsyncEventArgsPool();
		WritePool = new SocketAsyncEventArgsPool();
		Initialize();
		Listener = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp)
		{
			ReceiveBufferSize = 2048,
			SendBufferSize = 2048,
			Blocking = false,
			NoDelay = true
		};
		try
		{
			Listener.Bind(new IPEndPoint(IPAddress.Any, Utils.ParseConfigInt("ServerPort")));
			// A reconnect storm (server restart, 2000+ clients) must queue in the kernel,
			// not overflow: the OS clamps this to net.core.somaxconn.
			Listener.Listen(4096);
			if (tlsOptions != null)
			{
				_tlsAdapter = new HbsTlsAdapter(this, tlsOptions);
				_tlsAdapter.Start();
			}
		}
		catch
		{
			Listener.Dispose();
			_tlsAdapter?.Dispose();
			throw;
		}
		Logger.Say();
		Logger.Say($"UBS has been started on {Listener.LocalEndPoint} in {Program._Stopwatch.ElapsedMilliseconds} Milliseconds !");
		Program._Stopwatch.Stop();
		SocketAsyncEventArgs e = new SocketAsyncEventArgs();
		e.Completed += OnAcceptCompleted;
		StartAccept(e);
	}

	private SocketAsyncEventArgs NewReadArgs()
	{
		SocketAsyncEventArgs e = new SocketAsyncEventArgs();
		e.SetBuffer(new byte[2048], 0, 2048);
		e.Completed += OnReceiveCompleted;
		return e;
	}

	internal void Initialize()
	{
		for (int i = 0; i < Constants.MaxOnlinePlayers + 1; i++)
		{
			SocketAsyncEventArgs e = new SocketAsyncEventArgs();
			e.SetBuffer(new byte[2048], 0, 2048);
			e.Completed += OnReceiveCompleted;
			ReadPool.Enqueue(e);
			SocketAsyncEventArgs e2 = new SocketAsyncEventArgs();
			e2.Completed += OnSendCompleted;
			WritePool.Enqueue(e2);
		}
	}

	internal void StartAccept(SocketAsyncEventArgs AcceptEvent)
	{
		if (Volatile.Read(ref _stopping) != 0) return;
		AcceptEvent.AcceptSocket = null;
		try
		{
			if (!Listener.AcceptAsync(AcceptEvent)) ProcessAccept(AcceptEvent);
		}
		catch (ObjectDisposedException) when (Volatile.Read(ref _stopping) != 0) { }
	}

	internal void ProcessAccept(SocketAsyncEventArgs AsyncEvent)
	{
		if (Volatile.Read(ref _stopping) != 0)
		{
			AsyncEvent.AcceptSocket?.Dispose();
			return;
		}
		Socket Socket = AsyncEvent.AcceptSocket;
		if (Socket != null && Socket.Connected && AsyncEvent.SocketError == SocketError.Success)
		{
			Logger.Write($"New client connected -> {((IPEndPoint)Socket.RemoteEndPoint).Address}");
			// MaxOnlinePlayers only sizes the pre-allocated pool. Past it, allocate
			// instead of silently dropping the connection (the old hard cap).
			SocketAsyncEventArgs ReadEvent = ReadPool.Dequeue() ?? NewReadArgs();
			if (ReadEvent != null)
			{
				Device device = new Device(Socket)
				{
					IPAddress = ((IPEndPoint)Socket.RemoteEndPoint).Address.ToString()
				};
				Token token = new Token(ReadEvent, device);
				Interlocked.Increment(ref ConnectedSockets);
				ResourcesManager.AddClient(device);
				Task.Run(delegate
				{
					try
					{
						if (!Socket.ReceiveAsync(ReadEvent))
						{
							ProcessReceive(ReadEvent);
						}
					}
					catch (Exception)
					{
						Logger.WriteDebug("fkajsdfkjashfjashfjksafkjashjkasjk!!!!!!!");
						Disconnect(ReadEvent);
					}
				});
			}
			else Socket.Dispose();
		}
		else
		{
			Logger.Write("Not connected or error at ProcessAccept.");
			Socket?.Close(5);
		}
		StartAccept(AsyncEvent);
	}

	internal void ProcessReceive(SocketAsyncEventArgs AsyncEvent)
	{
		if (AsyncEvent.BytesTransferred > 0 && AsyncEvent.SocketError == SocketError.Success)
		{
			Token token = AsyncEvent.UserToken as Token;
			token.SetData();
			try
			{
				if (token.Device.Socket.Available == 0)
				{
					token.Process();
					if (!token.Aborting && !token.Device.Socket.ReceiveAsync(AsyncEvent))
					{
						ProcessReceive(AsyncEvent);
					}
				}
				else if (!token.Aborting && !token.Device.Socket.ReceiveAsync(AsyncEvent))
				{
					ProcessReceive(AsyncEvent);
				}
				return;
			}
			catch (Exception)
			{
				Disconnect(AsyncEvent);
				return;
			}
		}
		Disconnect(AsyncEvent);
	}

	internal void OnReceiveCompleted(object Sender, SocketAsyncEventArgs AsyncEvent)
	{
		ProcessReceive(AsyncEvent);
	}

	internal void Disconnect(SocketAsyncEventArgs AsyncEvent)
	{
		Token token = AsyncEvent.UserToken as Token;
		if (token == null) return;
		if (token.Device.TlsConnection != null)
		{
			// The listener's Closed callback owns TLS device/args cleanup.
			token.Aborting = true;
			token.Device.TlsConnection.Dispose();
			return;
		}
		if (Interlocked.Exchange(ref token.Disconnected, 1) != 0) return;
		token.Aborting = true;
		try
		{
			token.Device.Socket.Dispose();
			ResourcesManager.DropClient(token.Device);
		}
		finally
		{
			Interlocked.Decrement(ref ConnectedSockets);
			ReadPool.Enqueue(AsyncEvent);
		}
	}

	internal void OnAcceptCompleted(object Sender, SocketAsyncEventArgs AsyncEvent)
	{
		ProcessAccept(AsyncEvent);
	}

	internal void Send(Message Message)
	{
		if (Message.Device.TlsConnection != null)
		{
			byte[] packet = Message.ToBytes;
			Message.Device.TlsConnection.Send(packet, Message.Offset, packet.Length - Message.Offset);
			Message.Offset = packet.Length;
			return;
		}
		Device device = Message.Device;
		lock (device.SendSyncRoot)
		{
			device.PendingSends.Enqueue(Message);
			if (device.SendChainActive)
			{
				return;
			}
			device.SendChainActive = true;
		}
		SocketAsyncEventArgs args = WritePool.Dequeue() ?? new SocketAsyncEventArgs();
		args.UserToken = null;
		PumpSends(device, args);
	}

	// Drains the device's send queue with exactly ONE outstanding SendAsync on
	// the socket. The old path fired one SendAsync per message with nothing
	// serializing the async completions: two overlapping sends on one socket
	// can interleave their bytes, and OnSendCompleted recycled the args without
	// ever finishing a partially-sent message - both corrupt the client's
	// receive stream, and a client that sees a corrupt stream re-logs on a
	// second socket while keeping the first, which desyncs the session nonces
	// ("Tried to decrypt an incomplete message" storm, live 10/17).
	private void PumpSends(Device device, SocketAsyncEventArgs args)
	{
		while (true)
		{
			Message message = args.UserToken as Message;
			if (message == null || message.Device != device || message.SendBytes == null || message.Offset >= message.SendBytes.Length)
			{
				// No half-sent message to finish: take the next queued one.
				lock (device.SendSyncRoot)
				{
					if (!device.PendingSends.TryDequeue(out Message next))
					{
						device.SendChainActive = false;
						WritePool.Enqueue(args);
						return;
					}
					message = next;
				}
				message.Offset = 0;
				message.SendBytes = message.ToBytes;
				args.UserToken = message;
				args.AcceptSocket = device.Socket;
				try
				{
					args.RemoteEndPoint = device.Socket.RemoteEndPoint;
				}
				catch (Exception)
				{
					// socket already dead - fall through, SendAsync will fail
				}
			}
			else if (args.SocketError == SocketError.Success && args.BytesTransferred > 0)
			{
				// Resumed from an async completion: credit its bytes.
				message.Offset += args.BytesTransferred;
			}
			else
			{
				// Completion carried an error: the socket is gone, drop the queue.
				WritePool.Enqueue(args);
				return;
			}
			if (message.Offset < message.SendBytes.Length)
			{
				try
				{
					bool sentAll = false;
					while (!sentAll)
					{
						args.SetBuffer(message.SendBytes, message.Offset, message.SendBytes.Length - message.Offset);
						if (device.Socket.SendAsync(args))
						{
							return; // continues in OnSendCompleted
						}
						if (args.SocketError != SocketError.Success || args.BytesTransferred <= 0)
						{
							WritePool.Enqueue(args);
							return;
						}
						message.Offset += args.BytesTransferred;
						sentAll = message.Offset >= message.SendBytes.Length;
					}
				}
				catch (Exception)
				{
					WritePool.Enqueue(args);
					return;
				}
			}
		}
	}

	internal void OnSendCompleted(object Sender, SocketAsyncEventArgs AsyncEvent)
	{
		Message message = AsyncEvent.UserToken as Message;
		if (message?.Device == null)
		{
			WritePool.Enqueue(AsyncEvent);
			return;
		}
		PumpSends(message.Device, AsyncEvent);
	}

	public void Dispose()
	{
		if (Interlocked.Exchange(ref _stopping, 1) != 0) return;
		Listener?.Dispose();
		try
		{
			_tlsAdapter?.Dispose();
			foreach (Device device in ResourcesManager.GetConnectedClients())
				if (device.Token != null) Disconnect(device.Token.Args);
		}
		finally { _tlsOptions?.Dispose(); }
	}
}
