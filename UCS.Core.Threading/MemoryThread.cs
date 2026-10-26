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
		try
		{
			foreach (Level item in ResourcesManager.m_vInMemoryLevels.Values.ToList())
			{
				if (!item.Client.IsClientSocketConnected())
				{
					item.Client.Socket.Close();
					ResourcesManager.DropClient(item.Client.SocketHandle);
				}
			}
			int count = ResourcesManager.GetOnlinePlayerCount();
			Program.OP = count;
			Program.UpdateTitle();
			GC.Collect(GC.MaxGeneration);
			GC.WaitForPendingFinalizers();
		}
		catch (Exception)
		{
		}
	}
}
