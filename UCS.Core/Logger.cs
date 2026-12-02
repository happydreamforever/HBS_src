using System;
using System.IO;
using System.Threading;
using UCS.Helpers;

namespace UCS.Core;

internal class Logger
{
	private static bool ValidLogLevel;

	private static readonly int getlevel = Convert.ToInt32(ConfigurationManager.AppSettings["LogLevel"]);

	private static readonly string timestamp = Convert.ToString(DateTime.Today).Remove(10).Replace(".", "-")
		.Replace("/", "-");

	private static readonly string path = "Logs/log_" + timestamp + "_.txt";


	static Logger()
	{
		// MongoDB initialization can log before Loader constructs Logger.
		if (getlevel != 0) Directory.CreateDirectory("Logs");
	}

	public Logger()
	{
		if (getlevel > 2)
		{
			ValidLogLevel = false;
			LogLevelError();
		}
		else
		{
			ValidLogLevel = true;
		}
		if (getlevel == 0 && !ValidLogLevel)
		{
			return;
		}
		if (!Directory.Exists("Logs"))
		{
			Directory.CreateDirectory("Logs");
		}
		if (!File.Exists("Logs/log_" + timestamp + "_.txt"))
		{
			using StreamWriter streamWriter = new StreamWriter("Logs/log_" + timestamp + ".txt");
			streamWriter.WriteLineAsync($"Log file created at {DateTime.Now}");
			streamWriter.WriteLineAsync();
		}
		if (!Directory.Exists("Logs/Chat_Logs/"))
		{
			Directory.CreateDirectory("Logs/Chat_Logs/");
		}
	}

	// One dedicated writer thread owns the console and a persistent file handle.
	// Callers only enqueue: the previous implementation took a global semaphore,
	// re-opened the log file and wrote to the console on the CALLING thread for
	// every line, which serialized every request thread behind disk/terminal I/O.
	private struct Entry
	{
		public string ConsolePrefix;
		public ConsoleColor Color;
		public bool WholeLineColored;
		public string FilePrefix; // null: console only
		public string Text;
		public DateTime Utc;
	}

	private const int QueueLimit = 200000;
	private static readonly System.Collections.Concurrent.BlockingCollection<Entry> Queue =
		new System.Collections.Concurrent.BlockingCollection<Entry>(QueueLimit);
	private static Thread _writer;
	private static readonly object WriterStart = new object();
	private static long _dropped;

	private static void Emit(Entry entry)
	{
		if (getlevel == 0) return;
		if (_writer == null)
		{
			lock (WriterStart)
			{
				if (_writer == null)
				{
					Thread thread = new Thread(WriterLoop) { IsBackground = true, Name = "HBS log writer" };
					_writer = thread;
					thread.Start();
					AppDomain.CurrentDomain.ProcessExit += (_, __) => Flush();
				}
			}
		}
		entry.Utc = DateTime.UtcNow;
		// Never block a request thread on logging: shed lines when saturated.
		if (!Queue.TryAdd(entry)) Interlocked.Increment(ref _dropped);
	}

	// Drains what is queued (used at shutdown); bounded wait.
	internal static void Flush()
	{
		for (int i = 0; i < 200 && Queue.Count > 0; i++) Thread.Sleep(10);
		Thread.Sleep(20);
	}

	private static void WriterLoop()
	{
		StreamWriter file = null;
		try
		{
			Directory.CreateDirectory("Logs");
			file = new StreamWriter(new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite), new System.Text.UTF8Encoding(false), 65536);
		}
		catch (Exception) { file = null; }
		foreach (Entry entry in Queue.GetConsumingEnumerable())
		{
			try
			{
				if (getlevel == 1)
				{
					if (entry.WholeLineColored)
					{
						Console.ForegroundColor = entry.Color;
						Console.WriteLine(entry.ConsolePrefix + entry.Text);
						Console.ResetColor();
					}
					else
					{
						Console.ForegroundColor = entry.Color;
						Console.Write(entry.ConsolePrefix);
						Console.ResetColor();
						Console.WriteLine(entry.Text);
					}
				}
				if (entry.FilePrefix != null && file != null)
					file.WriteLine(entry.FilePrefix + entry.Text + " at " + entry.Utc);
				if (Queue.Count == 0)
				{
					file?.Flush();
					long dropped = Interlocked.Exchange(ref _dropped, 0);
					if (dropped > 0) file?.WriteLine("[LOG]    log queue was saturated; dropped " + dropped + " line(s)");
				}
			}
			catch (Exception) { }
		}
		file?.Flush();
	}

	public static void Write(string text) => Emit(new Entry { ConsolePrefix = "[UBS]    ", Color = ConsoleColor.DarkGreen, FilePrefix = "[LOG]    ", Text = text });

	public static void WriteWarning(string text) => Emit(new Entry { ConsolePrefix = "[Warning]    ", Color = ConsoleColor.DarkYellow, FilePrefix = "[Warning]    ", Text = text });

	public static void WriteDebug(string text) => Emit(new Entry { ConsolePrefix = "[DEBUG]    ", Color = ConsoleColor.Yellow, FilePrefix = "[DEBUG]    ", Text = text });

	public static void WriteDebug_BaseGenerator(string text) => Emit(new Entry { ConsolePrefix = "[BaseGenerator]    ", Color = ConsoleColor.Cyan, FilePrefix = null, Text = text });

	public static void WriteError(string text) => Emit(new Entry { ConsolePrefix = "[LOG]    ", Color = ConsoleColor.Red, WholeLineColored = true, FilePrefix = "[LOG]    ", Text = text });

	public static void WriteCenter(string _String)
	{
		if (Environment.OSVersion.Platform != PlatformID.Win32NT || Console.IsOutputRedirected)
		{
			Console.WriteLine(_String);
			return;
		}
		Console.SetCursorPosition(Math.Max(0, (Console.WindowWidth - _String.Length) / 2), Console.CursorTop);
		Console.WriteLine(_String);
		Console.SetCursorPosition(Console.CursorLeft, Console.CursorTop);
	}

	public static void WriteColored(string _String, int ColorID = 1)
	{
		if (ColorID == 1)
		{
			Console.ForegroundColor = ConsoleColor.DarkGreen;
			Console.Write(_String);
			Console.ResetColor();
		}
	}

	public static void Print(string message)
	{
		Console.WriteLine(message);
	}

	public static void Say(string message, bool write = false)
	{
		if (!write)
		{
			Console.ForegroundColor = ConsoleColor.DarkGreen;
			Console.Write("[UBS]    ");
			Console.ResetColor();
			Console.WriteLine(message);
		}
		else
		{
			Console.ForegroundColor = ConsoleColor.DarkGreen;
			Console.Write("[UBS]    ");
			Console.ResetColor();
			Console.Write(message);
		}
	}

	public static void Say()
	{
		Console.WriteLine();
	}

	public static void Error(string message)
	{
		Console.ForegroundColor = ConsoleColor.Red;
		Console.WriteLine("[ERROR]  " + message);
		Console.ResetColor();
	}

	public void LogLevelError()
	{
		Console.ForegroundColor = ConsoleColor.Red;
		Console.WriteLine();
		Console.WriteLine("Please choose a valid Log Level");
		Console.WriteLine("UBS Emulator is now closing...");
		Console.ResetColor();
		Thread.Sleep(5000);
		Environment.Exit(0);
	}
}
