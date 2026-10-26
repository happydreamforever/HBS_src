using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;
using UCS.Core;
using UCS.Core.Settings;
using UCS.Helpers;

namespace UCS;

internal class Program
{
	internal static int OP = 0;

	internal static string Title = "Ultrapowa Boom Beach Server v" + Constants.Version + " - \ufffdUltrapowa | Online Players: ";

	public static Stopwatch _Stopwatch = new Stopwatch();

	public static string Version = string.Empty;

	internal static int Main()
	{
		try
		{
			Run();
			return 0;
		}
		catch (Exception ex)
		{
			Console.Error.WriteLine("Server startup failed: " + ex.Message);
			return 1;
		}
	}

	private static void Run()
	{
		IntPtr Handle = IntPtr.Zero;
		if (Environment.OSVersion.Platform == PlatformID.Win32NT)
		{
			Handle = GetConsoleWindow();
			SetWindowLong(Handle, -20, (int)GetWindowLong(Handle, -20) ^ 0x80000);
		}
		ConfigurationManager.Initialize();
		if (Utils.ParseConfigBoolean("Animation") && Environment.OSVersion.Platform == PlatformID.Win32NT)
		{
			new Thread((ThreadStart)delegate
			{
				for (int i = 20; i < 227; i++)
				{
					if (i < 100)
					{
						SetLayeredWindowAttributes(Handle, 0u, (byte)i, 2u);
						Thread.Sleep(5);
					}
					else
					{
						SetLayeredWindowAttributes(Handle, 0u, (byte)i, 2u);
						Thread.Sleep(15);
					}
				}
			}).Start();
		}
		else if (Environment.OSVersion.Platform == PlatformID.Win32NT)
		{
			SetLayeredWindowAttributes(Handle, 0u, 227, 2u);
		}
		UpdateTitle();
		Logger.Say();
		Console.ForegroundColor = ConsoleColor.Green;
		Logger.WriteCenter(" ____ ___.__   __                                                  ");
		Logger.WriteCenter("|    |   \\  |_/  |_____________  ______   ______  _  _______       ");
		Logger.WriteCenter("|    |   /  |\\   __\\_  __ \\__  \\ \\____ \\ /  _ \\ \\/ \\/ /\\__  \\      ");
		Logger.WriteCenter("|    |  /|  |_|  |  |  | \\// __ \\|  |_> >  <_> )     /  / __ \\_    ");
		Logger.WriteCenter("|______/ |____/__|  |__|  (____  /   __/ \\____/ \\/\\_/  (____  /    ");
		Logger.WriteCenter("                               \\/|__|                       \\/     ");
		Logger.WriteCenter("            ");
		Console.ResetColor();
		Console.ForegroundColor = ConsoleColor.Green;
		Logger.WriteCenter("+-------------------------------------------------------+");
		Console.ResetColor();
		Logger.WriteCenter("|This program is made by the Ultrapowa Development Team.|");
		Logger.WriteCenter("|               And optimized by Horsebean!             |");
		Logger.WriteCenter("|    Ultrapowa is not affiliated to \"Supercell, Oy\".    |");
		Logger.WriteCenter("|        This is licensed under the MIT License.        |");
		Logger.WriteCenter("|   Visit www.ultrapowa.com daily for News & Updates!   |");
		Logger.WriteCenter("|    Also visit https://space.bilibili.com/87969522 !   |");
		Console.ForegroundColor = ConsoleColor.Green;
		Logger.WriteCenter("+-------------------------------------------------------+");
		Console.ResetColor();
		Logger.Say();
		Console.ForegroundColor = ConsoleColor.DarkGreen;
		Console.Write("[UBS]    ");
		_Stopwatch.Start();
		bool flag = true;
		Console.WriteLine("> UBS is up-to-date: " + Constants.Version);
		Console.ResetColor();
		Logger.Say();
		Logger.Say("Preparing Server...\n");
		Logger.Write("Coop spectate build 13: retreat at 30s, then 10s of playable retreat time before live replay completion.");
		Resources.Initialize();
		// Keep running when stdin is redirected or this is a background job.
		using (var shutdown = new ManualResetEventSlim(false))
		using (var stopped = new ManualResetEventSlim(false))
		{
			ConsoleCancelEventHandler handler = (sender, args) => { args.Cancel = true; shutdown.Set(); };
			Console.CancelKeyPress += handler;
#if NETCOREAPP3_1
			// Core 3.1 handles SIGTERM through ProcessExit (the same mechanism as
			// its Generic Host). Let the main thread stop listeners/save players.
			EventHandler exiting = (sender, args) =>
			{
				Console.Error.WriteLine("Server received process exit; stopping listeners.");
				shutdown.Set();
				if (stopped.Wait(TimeSpan.FromSeconds(20))) Environment.ExitCode = 0;
			};
			AppDomain.CurrentDomain.ProcessExit += exiting;
#endif
			try { shutdown.Wait(); }
			finally
			{
				try
				{
					Console.Error.WriteLine("Server shutdown started.");
					Resources.Gateway.Dispose();
					Resources.ReadyNotifier.Stop();
					Resources.AdminChatNotifier.Stop();
					if (Utils.ParseConfigBoolean("UseWebAPI"))
						UCS.WebAPI.API.Stop();
					Console.Error.WriteLine("Server shutdown complete.");
				}
				finally
				{
					Console.CancelKeyPress -= handler;
#if NETCOREAPP3_1
					AppDomain.CurrentDomain.ProcessExit -= exiting;
#endif
					stopped.Set();
				}
			}
		}
	}

	public static void UpdateTitle()
	{
		// Unix console title/cursor helpers can read a terminal response and
		// suspend a background job. Titles are only used on a Windows console.
		if (Environment.OSVersion.Platform == PlatformID.Win32NT && !Console.IsOutputRedirected)
			Console.Title = Title + OP;
	}

	public static void TitleU()
	{
		Interlocked.Increment(ref OP);
		UpdateTitle();
	}

	public static void TitleD()
	{
		Interlocked.Decrement(ref OP);
		UpdateTitle();
	}

	[DllImport("user32.dll")]
	private static extern int SetWindowLong(IntPtr hWnd, int nIndex, int dwNewLong);

	[DllImport("user32.dll")]
	private static extern bool SetLayeredWindowAttributes(IntPtr hWnd, uint crKey, byte bAlpha, uint dwFlags);

	[DllImport("user32.dll", SetLastError = true)]
	internal static extern IntPtr GetWindowLong(IntPtr hWnd, int nIndex);

	[DllImport("kernel32.dll", SetLastError = true)]
	internal static extern IntPtr GetConsoleWindow();
}
