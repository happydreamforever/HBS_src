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

	internal static void Main()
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
		Console.Title = Title + OP;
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
		// New-build marker: build 32 = [Cost] resource/diamond logging for the
		// commands where the client pays locally (502 upgrade, 501 build
		// speed-up, 508 train, train speed-up, 522 artifact pieces).
		Logger.Write($"[UBS]    Build {Constants.Build} marker: [Cost] native construction settlement on 500/502/504/594 (full instant bundle + time; subtick clocks)");
		Resources.Initialize();
	}

	public static void UpdateTitle()
	{
		Console.Title = Title + OP;
	}

	public static void TitleU()
	{
		string title = Title;
		int num = ++OP;
		Console.Title = title + num;
	}

	public static void TitleD()
	{
		string title = Title;
		int num = --OP;
		Console.Title = title + num;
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
