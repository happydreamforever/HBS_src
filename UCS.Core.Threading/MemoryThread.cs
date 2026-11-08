using System;
using System.Linq;
using System.Threading;
using System.Timers;
using UCS.Logic;

namespace UCS.Core.Threading;

internal class MemoryThread : IDisposable
{
	private readonly Thread _Thread;

	private System.Timers.Timer _Timer;
	private static int _cleaning;

	public MemoryThread()
	{
		_Thread = new Thread((ThreadStart)delegate
		{
			_Timer = new System.Timers.Timer();
			_Timer.Interval = 6000.0;
			_Timer.Elapsed += delegate
			{
				Clean();
			};
			_Timer.Start();
		});
		_Thread.Priority = ThreadPriority.BelowNormal;
		_Thread.Start();
	}

	public void Dispose()
	{
		_Timer.Stop();
		_Thread.Abort();
	}

	public static void Clean()
	{
		if (Interlocked.Exchange(ref _cleaning, 1) != 0) return;
		try
		{
			foreach (Level item in ResourcesManager.m_vInMemoryLevels.Values.ToList())
			{
				if (!item.Client.IsClientSocketConnected())
				{
					item.Client.CloseTransport();
					ResourcesManager.DropClient(item.Client.SocketHandle);
				}
			}
			int count = ResourcesManager.GetOnlinePlayerCount();
				Program.UpdateTitle();
			Program.OP = count;
			// Let the runtime schedule collections. A forced full-GC/finalizer
			// barrier every six seconds stalls all players as the heap grows.
		}
		catch (Exception)
		{
		}
		finally { Volatile.Write(ref _cleaning, 0); }
	}
}
