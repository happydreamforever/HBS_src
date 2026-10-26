using System;
using System.Runtime.InteropServices;

namespace UCS.Helpers;

internal static class ConsoleInput
{
	// isatty alone is not enough: a background job still inherits the terminal,
	// but reading it stops the process with SIGTTIN on Unix.
	internal static bool CanRead
	{
		get
		{
			if (Console.IsInputRedirected)
				return false;
			if (Environment.OSVersion.Platform == PlatformID.Win32NT)
				return true;
			try
			{
				return GetForegroundProcessGroup(0) == GetProcessGroup();
			}
			catch (DllNotFoundException) { return false; }
			catch (EntryPointNotFoundException) { return false; }
		}
	}

	[DllImport("libc", EntryPoint = "tcgetpgrp")]
	private static extern int GetForegroundProcessGroup(int fileDescriptor);

	[DllImport("libc", EntryPoint = "getpgrp")]
	private static extern int GetProcessGroup();
}
