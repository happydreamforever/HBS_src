using UCS.Core.Checker;
using UCS.Core.Events;
using UCS.Core.Settings;
using UCS.Core.Threading;
using UCS.Database;
using UCS.Helpers;
using UCS.Packets;

namespace UCS.Core;

internal class Loader
{
	internal CommandFactory CommandFactory = null;

	internal CSVManager Csv = null;

	internal DirectoryChecker DirectoryChecker = null;

	internal EventsHandler Events = null;

	internal Logger Logger = null;

	internal MemoryThread MemThread = null;

	internal MessageFactory MessageFactory = null;

	internal ObjectManager ObjectManager = null;

	internal ParserThread Parser = null;

	internal Redis Redis = null;

	internal ResourcesManager ResourcesManager = null;

	internal UCS.Core.Settings.Settings Settings = null;

	public Loader()
	{
		GameStateStore.Initialize();
		Logger = new Logger();
		DirectoryChecker = new DirectoryChecker();
		ActivityLogInitializer.InitializeAsync().GetAwaiter().GetResult();
		ActivityLogManager.InitializeAsync().GetAwaiter().GetResult();
		Csv = new CSVManager();
		Settings = new UCS.Core.Settings.Settings();
		ResourcesManager = new ResourcesManager();
		ObjectManager = new ObjectManager();
		Events = new EventsHandler();
		// MongoDB is authoritative; the legacy Redis persistence path is disabled.
		CommandFactory = new CommandFactory();
		MessageFactory = new MessageFactory();
		MemThread = new MemoryThread();
		Parser = new ParserThread();
	}
}
