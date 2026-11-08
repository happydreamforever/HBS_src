using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;
using UCS.Core;
using UCS.Core.Settings;
using UCS.Database;
using UCS.Helpers;

namespace UCS;

internal class Program
{
	internal static int OP = 0;

	internal static string Title = "Ultrapowa Boom Beach Server v" + Constants.Version + " - \ufffdUltrapowa | Online Players: ";

	public static Stopwatch _Stopwatch = new Stopwatch();

	public static string Version = string.Empty;

	private static readonly ManualResetEventSlim ShutdownRequested = new ManualResetEventSlim(false);
	private static readonly ManualResetEventSlim ShutdownFinished = new ManualResetEventSlim(false);

	internal static int Main(string[] args)
	{
		try
		{
			ConfigurationManager.Initialize();
			GameStateStore.Initialize();
			if (args.Length > 0)
			{
				if (args[0] == "--ranking-worker" && args.Length == 1)
					return UCS.Core.Distribution.RankingService.RunWorker();
				if (args[0] == "--import-json-to-mongo" && args.Length == 2)
				{
					var report = LegacyJsonMigration.Import(args[1]);
					Console.WriteLine(report.ToJson());
					return report.Errors.Count == 0 ? 0 : 1;
				}
				if (args[0] == "--import-users-to-mongo" && args.Length == 2)
				{
					var users = Newtonsoft.Json.Linq.JArray.Parse(System.IO.File.ReadAllText(args[1]));
					int imported = new AuthRepository(string.Empty).ImportCredentialsJson(users);
					Console.WriteLine("MongoDB credential records processed: " + imported);
					return 0;
				}
				if (args[0] == "--import-legacy-mongo" && args.Length == 1)
				{
					var report = LegacyJsonMigration.ImportMongoMirrors();
					Console.WriteLine(report.ToJson());
					return report.Errors.Count == 0 ? 0 : 1;
				}
				Console.Error.WriteLine("Usage: HBS [--ranking-worker | --import-json-to-mongo <legacy-root> | --import-users-to-mongo <users-export.json> | --import-legacy-mongo]");
				return 2;
			}
			Run();
			return 0;
		}
		catch (Exception error)
		{
			Console.Error.WriteLine("Server startup/persistence initialization failed: " + error);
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
		// TLS/raw receive workers are asynchronous; keep the process alive even
		// with no WebAPI or interactive stdin. This does not change the target.
		ConsoleCancelEventHandler cancelled = (sender, eventArgs) =>
		{
			eventArgs.Cancel = true;
			ShutdownRequested.Set();
		};
		EventHandler exiting = (sender, eventArgs) =>
		{
			ShutdownRequested.Set();
			// ProcessExit can be raised by a command on a connection callback;
			// do not wait forever for that callback to finish its own shutdown.
			ShutdownFinished.Wait(TimeSpan.FromSeconds(20));
		};
		Console.CancelKeyPress += cancelled;
		AppDomain.CurrentDomain.ProcessExit += exiting;
		try { ShutdownRequested.Wait(); }
		finally
		{
			try { Resources.Shutdown(); }
			finally
			{
				ShutdownFinished.Set();
				Console.CancelKeyPress -= cancelled;
				AppDomain.CurrentDomain.ProcessExit -= exiting;
			}
		}
	}

	public static void UpdateTitle()
	{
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
