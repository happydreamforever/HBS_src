using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Timers;
using Newtonsoft.Json.Linq;
using UCS.Core;
using UCS.Core.Network;
using UCS.Core.Settings;
using UCS.Core.Web;
using UCS.Files.CSV_Logic;
using UCS.Helpers.List;
using UCS.Logic;
using UCS.Logic.Manager;
using UCS.Logic.Util;
using UCS.Packets.Messages.Server;

namespace UCS.Helpers;

internal class ParserThread
{
	private static bool MaintenanceMode;

	private static int Time;

	private static readonly System.Timers.Timer Timer;

	private static readonly System.Timers.Timer Timer2;

	private static readonly System.Timers.Timer Timer3;

	private static Random rand;

	private static Thread T { get; }

	static ParserThread()
	{
		Timer = new System.Timers.Timer();
		Timer2 = new System.Timers.Timer();
		Timer3 = new System.Timers.Timer();
		rand = new Random(114514);
		T = new Thread((ThreadStart)delegate
		{
			while (true)
			{
				string[] array = new string[1] { "" };
				string text = Console.ReadLine();
				if (text == null)
				{
					break;
				}
				if (text.Length > 0)
				{
					array = text.Remove(0, 1).Split(' ');
				}
				switch (array[0])
				{
				case "help":
					Logger.Print("------------------------------------------------------------------------------>");
					Logger.Say("/status            - Shows the actual UCS status.");
					Logger.Say("/clear             - Clears the console screen.");
					Logger.Say("/gui               - Shows the UCS Graphical User Interface.");
					Logger.Say("/restart           - Restarts UCS instantly.");
					Logger.Say("/shutdown          - Shuts UCS down instantly.");
					Logger.Say("/maintenance       - Begin Server Maintenance.");
					Logger.Say("/saveall           - Saves everything to the Database");
					Logger.Say("/dl csv            - Downloads latest CSV Files (if Fingerprint is up to Date).");
					Logger.Say("/info              - Shows the UCS Informations.");
					Logger.Say("/info 'command'    - More Info On a Command. Ex: /info gui");
					Logger.Say("/hashtag           - Get HashTag, HigherInt,LowerInt, What");
					Logger.Say("/time              - Get time");
					Logger.Say("/testtime <sec>    - Get how many diamonds to speed up time");
					Logger.Say("/replay            - Replay test, never success >_<");
					Logger.Say("/testinput         - Input test");
					Logger.Say("/testres           - Test getResourceBundlePrice");
					Logger.Say("/maxstoredresourcetoarray");
					Logger.Say("/getdebug          - get debug");
					Logger.Say("/id2tag <id>       - Convert player id to tag");
					Logger.Say("/tag2id <tag>      - Convert player tag to id");
					Logger.Say("/isonline <id>     - Check whether a player is online");
					Logger.Say("/op <id>           - Give a player administrator permission");
					Logger.Say("/deop <id>         - Deprive a player of administrator permission");
					Logger.Say("/ban <id>          - Ban a player");
					Logger.Say("/unban <id>        - Unban a player");
					Logger.Say("/vint <int>        - (actually,there is no vint on BB)");
					Logger.Say("/getbd");
					Logger.Say("/getglobal");
					Logger.Say("/bdtest");
					Logger.Say("/hexa");
					Logger.Say("/testvalue");
					Logger.Say("/rand");
					Logger.Say("/fingerprint");
					Logger.Say("/newge");
					Logger.Say("/eval");
					Logger.Say("/chrtest");
					Logger.Say("/ach <userId> list | /ach <userId> set <row|action> <raw>   - achievement progress test");
					Logger.Say("/coop <userId> status | /coop <userId> reset   - task-force operation state / instant reset");
					Logger.Print("------------------------------------------------------------------------------>");
					break;
				case "ach":
					Achievements.HandleConsole(array);
					break;
				case "coop":
					UCS.Logic.Clan.AllianceManager.HandleCoopConsole(array);
					break;
				case "hashtag":
					if (array.Length == 2)
					{
						long logicLong = Convert.ToInt64(array[1]);
						int higherInt = logicLong.GetHigherInt();
						Logger.Print("HashTag: " + LongCodeGenerator.ToCode(Convert.ToInt64(array[1])));
						Logger.Print($"HigherInt: {logicLong.GetHigherInt()}");
						Logger.Print($"LowerInt: {logicLong.GetLowerInt()}");
						Logger.Print($"What: {(logicLong.GetLowerInt() << 8) | (uint)higherInt}");
					}
					else
					{
						Logger.Print("/hashtag <longid>");
					}
					break;
				case "time":
					Logger.Print($"System.DateTime.UtcNow: {DateTime.UtcNow}");
					Logger.Print($"System.DateTime.UtcNow.Ticks: {DateTime.UtcNow.Ticks}");
					Logger.Print($"System.DateTime.Now: {DateTime.Now}");
					Logger.Print($"System.DateTime.Now.Ticks: {DateTime.Now.Ticks}");
					Logger.Print($"UCS.Logic.Manager.TimeManager.getLocalTimeStamp: {TimeManager.getLocalTimeStamp()}");
					Logger.Print($"UCS.Logic.Manager.TimeManager.getDateTimeByTimeStamp(UCS.Logic.Manager.TimeManager.getLocalTimeStamp()): {TimeManager.getDateTimeByTimeStamp(TimeManager.getLocalTimeStamp())}");
					Logger.Print($"DayOfWeek: {DateTime.UtcNow.DayOfWeek.GetHashCode()}");
					break;
				case "testtime":
					if (array.Length == 3)
					{
						Logger.Print($"秒这段时间需要 {GamePlayUtil.getSpeedUpCostWithMultiplier(100, Convert.ToInt32(array[1]), Convert.ToInt32(array[2]))} 钻石。");
					}
					else
					{
						Logger.Print("/testtime <总时间> <剩余时间>");
						Logger.Print("获得秒时间所需钻石。");
					}
					break;
				case "replay":
					foreach (Level item in ResourcesManager.m_vInMemoryLevels.Values.ToList())
					{
						new HomeBattleReplayDataMessage(item.Client).Send();
					}
					break;
				case "testinput":
					Logger.Print("Input: " + text);
					break;
				case "testres":
					if (array.Length == 5)
					{
						Logger.Print($"购买这些资源需要 {GamePlayUtil.getResourceBundlePrice(Convert.ToInt32(array[1]), Convert.ToInt32(array[2]), Convert.ToInt32(array[3]), Convert.ToInt32(array[4]))} 钻石。");
					}
					else
					{
						Logger.Print("/testres <黄金> <木材> <石材> <钢材>");
						Logger.Print("获得购买资源所需钻石。");
					}
					break;
				case "maxstoredresourcetoarray":
					if (array.Length == 3)
					{
						int[] array2 = GamePlayUtil.MaxStoredResourceToArray(Convert.ToInt32(array[1]), Convert.ToInt32(array[2]));
						Logger.Print($"Result: [{array2[0]},{array2[1]},{array2[2]},{array2[3]},{array2[4]}]");
					}
					break;
				case "saveall":
					Console.ForegroundColor = ConsoleColor.Yellow;
					Console.WriteLine("----------------------------------------------------->");
					Logger.Say($"Starting saving of all Players... ({ResourcesManager.m_vInMemoryLevels.Count})");
					UCS.Core.Resources.DatabaseManager.Save(ResourcesManager.m_vInMemoryLevels.Values.ToList()).Wait();
					Logger.Say("Finished saving of all Players!");
					Console.ForegroundColor = ConsoleColor.Yellow;
					Console.WriteLine("----------------------------------------------------->");
					Console.ResetColor();
					break;
				case "migratejsonsavesmysql":
				{
					Logger.Say("Starting migration of JSON player saves to MySQL player_saves...");
					var result = PlayerSaveMysqlMirror.MigrateJsonSavesToMysql();
					Logger.Say($"Finished JSON -> MySQL migration. saved={result.Saved}, skipped={result.Skipped}, failed={result.Failed}");
					break;
				}
				case "getdebug":
					foreach (Level value4 in ResourcesManager.m_vInMemoryLevels.Values)
					{
						Logger.Say($"{value4.Avatar.AvatarLevel}");
					}
					break;
				case "id2tag":
					if (array.Length == 2)
					{
						string text2 = HashTagCodeGenerator.m_instance.ToCode(Convert.ToInt64(array[1]));
						Logger.Say("Tag: " + text2);
					}
					break;
				case "tag2id":
					if (array.Length == 2)
					{
						string value2 = array[1].ToUpper();
						long num = HashTagCodeGenerator.m_instance.ToId(value2);
						Logger.Say($"ID: {num}");
						Logger.Say($"HigherInt-LowerInt: {num.GetHigherInt()}-{num.GetLowerInt()}");
					}
					break;
				case "isonline":
					if (array.Length == 2)
					{
						long num5 = Convert.ToInt64(array[1]);
						if (ResourcesManager.IsPlayerOnline(num5))
						{
							Logger.Say($"玩家 {num5} 在线。");
						}
						else
						{
							Logger.Say($"玩家 {num5} 离线。");
						}
					}
					break;
				case "op":
					if (array.Length == 2)
					{
						long player_id4 = Convert.ToInt64(array[1]);
						Level level4 = ResourcesManager.FindOnlinePlayer(player_id4);
						if (level4 != null)
						{
							level4.Avatar.IsAdmin = true;
							level4.Client.SendCommandFeedback("你已获得管理员权限！");
							Logger.Say($"已给予玩家 {player_id4} 管理员权限！");
						}
						else
						{
							Logger.Say($"玩家 {player_id4} 离线，无法通过该命令给予管理员权限，请手动编辑存档文件。");
						}
					}
					break;
				case "deop":
					if (array.Length == 2)
					{
						long player_id3 = Convert.ToInt64(array[1]);
						Level level3 = ResourcesManager.FindOnlinePlayer(player_id3);
						if (level3 != null)
						{
							level3.Avatar.IsAdmin = false;
							level3.Client.SendCommandFeedback("你已被剥夺管理员权限！");
							Logger.Say($"已剥夺玩家 {player_id3} 管理员权限！");
						}
						else
						{
							Logger.Say($"玩家 {player_id3} 离线，无法通过该命令剥夺管理员权限，请手动编辑存档文件。");
						}
					}
					break;
				case "ban":
					if (array.Length == 2)
					{
						long player_id2 = Convert.ToInt64(array[1]);
						Level level2 = ResourcesManager.FindOnlinePlayer(player_id2);
						if (level2 != null)
						{
							level2.Avatar.BanPlayer();
							new ServerErrorMessage(level2.Client, 114).Send();
							level2.Client.SendCommandFeedback("你已被控制台封禁！");
						}
						else
						{
							Logger.Say($"玩家 {player_id2} 离线，无法通过该命令封禁，请手动编辑存档文件。");
						}
					}
					break;
				case "unban":
					if (array.Length == 2)
					{
						long player_id = Convert.ToInt64(array[1]);
						Level level = ResourcesManager.FindOnlinePlayer(player_id);
						if (level != null)
						{
							level.Avatar.UnbanPlayer();
							new ServerErrorMessage(level.Client, 514).Send();
							level.Client.SendCommandFeedback("你已被控制台解除封禁！");
						}
						else
						{
							Logger.Say($"玩家 {player_id} 离线，无法通过该命令解除封禁，请手动编辑存档文件。");
						}
					}
					break;
				case "vint":
					if (array.Length == 2)
					{
						int value3 = 0;
						try
						{
							value3 = Convert.ToInt32(array[1]);
						}
						catch (FormatException)
						{
						}
						List<byte> list = new List<byte>();
						list.AddVInt(value3);
						for (int num4 = 0; num4 < list.Count; num4++)
						{
							Console.WriteLine($"bytes[{num4}] -> {list[num4]}");
						}
					}
					break;
				case "getbd":
					if (array.Length == 2)
					{
						Buildings buildingsWithName = CSVManager.Tables.GetBuildingsWithName(array[1]);
						Logger.Say($"GlobalID: {buildingsWithName.GetGlobalID()}");
						Logger.Say($"Width: {buildingsWithName.Width[0]}");
						Logger.Say($"Height: {buildingsWithName.Height[0]}");
						Logger.Say($"Hitpoints: {buildingsWithName.Hitpoints[0]}");
					}
					break;
				case "getglobal":
					if (array.Length == 2)
					{
						Globals globalsWithName = CSVManager.Tables.GetGlobalsWithName(array[1]);
						Logger.Say($"GlobalID: {globalsWithName.GetGlobalID()}");
						Logger.Say($"NumberValue: {globalsWithName.NumberValue}");
						Logger.Say($"BooleanValue: {globalsWithName.BooleanValue}");
						Logger.Say("TextValue: " + globalsWithName.TextValue);
						Logger.Say($"NumberArray: {globalsWithName.NumberArray}");
						Logger.Say($"StringArray: {globalsWithName.StringArray}");
					}
					break;
				case "bdtest":
				{
					for (int num3 = 0; num3 < CSVManager.Tables.DataTables[1].Datas.Count; num3++)
					{
						Buildings buildings = (Buildings)CSVManager.Tables.DataTables[1].GetDataWithID(num3 + 1000000);
						Logger.Say($"{buildings.Id}: {buildings.ProducesResource}");
					}
					break;
				}
				case "chrtest":
				{
					for (int num2 = 0; num2 < CSVManager.Tables.DataTables[4].Datas.Count; num2++)
					{
						Characters characters = (Characters)CSVManager.Tables.DataTables[4].GetDataWithID(num2 + 4000000);
						Logger.Say($"{characters.Id}: {characters.GetName()}");
					}
					break;
				}
				case "hexa":
					if (array.Length >= 2)
					{
						Logger.Say($"Data: {array[1].HexaToBytes()}");
						Logger.Say("Str: " + Encoding.UTF8.GetString(array[1].HexaToBytes()));
					}
					break;
				case "testvalue":
					if (array.Length == 2)
					{
						JArray jToken = JArray.Parse(array[1]);
						List<byte> packet = TestValueManager.ReadJToken(jToken);
						Logger.WriteDebug("bytes: " + packet.BytesToHexa());
					}
					break;
				case "rand":
					if (array.Length == 2)
					{
						Logger.Say($"Random: {rand.Next()}");
					}
					break;
				case "fingerprint":
					Logger.Say("FingerPrint: " + ObjectManager.FingerPrint.SaveToJson());
					break;
				case "newge":
				{
					string configJSON = File.Exists("Config/new_generator_config.json") ? File.ReadAllText("Config/new_generator_config.json") : null;
					NewBaseGenerator newBaseGenerator = new NewBaseGenerator(configJSON);
					Logger.Say(newBaseGenerator.Generate());
					break;
				}
				case "eval":
					if (array.Length == 2)
					{
						Logger.Say($"Value: {HBEval.eval(array[1].ToUpper())}");
					}
					break;
				case "provider":
				case "value":
					if (array.Length == 2)
					{
						JToken token = JToken.Parse(array[1]);
						ValueProvider valueProvider = new ValueProvider(new Random());
						double value = valueProvider.GetValue(token);
						Logger.WriteDebug($"Value: {value}");
					}
					break;
				case "xlsx":
					BaseEditorManager.XlsxTest();
					break;
				case "maintenance":
					StartMaintenance();
					break;
				case "status":
					Logger.Print("------------------------------------------------------->");
					Logger.Say($"Time:                     {DateTime.Now}");
					Logger.Say($"IPv6 Address:               {Dns.GetHostEntry(Dns.GetHostName()).AddressList[0]}");
					Logger.Say($"IPv4 Address:               {Dns.GetHostEntry(Dns.GetHostName()).AddressList.Where((IPAddress ip) => ip.AddressFamily == AddressFamily.InterNetwork).ToList().FirstOrDefault()}");
					Logger.Say("HostName:                  " + Dns.GetHostEntry(Dns.GetHostName()).HostName);
					Logger.Say($"Online Players:           {ResourcesManager.GetOnlinePlayerCount()}");
					Logger.Say($"Connected Players:        {ResourcesManager.GetConnectedClients().Count}");
					Logger.Say($"In Memory Players:        {ResourcesManager.m_vInMemoryLevels.Values.ToList().Count}");
					Logger.Say("Client Version:           " + ConfigurationManager.AppSettings["ClientVersion"]);
					Logger.Print("------------------------------------------------------->");
					break;
				case "clear":
					Console.Clear();
					break;
				case "exit":
					UCSControl.UCSClose();
					break;
				case "restart":
					UCSControl.UCSRestart();
					break;
				case "info":
					if (array.Length == 1)
					{
						Console.WriteLine("------------------------------------->");
						Logger.Say("UCS Version:         " + Constants.Version);
						Logger.Say("Build:               " + Constants.Build);
						Logger.Say("CoC Version from SC: " + VersionChecker.LatestBBVersion());
						Logger.Say("");
						Logger.Say($"\ufffdUltrapowa 2014 - {DateTime.Now.Year}");
						Console.WriteLine("------------------------------------->");
					}
					else if (array.Length == 2)
					{
						switch (array[1])
						{
						case "addpremium":
							Logger.Print("------------------------------------------------------------------------------->");
							Logger.Say("/addpremium > Adds a Premium Player, which will get more Privileges.");
							Logger.Print("------------------------------------------------------------------------------->");
							break;
						case "maintenance":
							Logger.Print("------------------------------------------------------------------------------>");
							Logger.Say("/maintenance > Enables Maintenance which will do the following:");
							Logger.Say("     - All Online Users will be notified (Attacks will be disabled),");
							Logger.Say("     - All new connections get a Maintenace Message at the Login. ");
							Logger.Say("     - After 5min all Players will be kicked.");
							Logger.Say("     - After the Maintenance Players will be able to connect again.");
							Logger.Print("------------------------------------------------------------------------------>");
							break;
						case "status":
							Logger.Print("----------------------------------------------------------------->");
							Logger.Say("/status > Shows current state of server including:");
							Logger.Say("     - Online Status");
							Logger.Say("     - Server IP Address");
							Logger.Say("     - Amount of Online Players");
							Logger.Say("     - Amount of Connected Players");
							Logger.Say("     - Amount of Players in Memory");
							Logger.Say("     - Amount of Alliances in Memory");
							Logger.Say("     - Clash of Clans Version.");
							Logger.Print("----------------------------------------------------------------->");
							break;
						case "exit":
							Logger.Print("---------------------------------------------------------------------------->");
							Logger.Say("/exit > Shuts Down UCS instantly after doing the following:");
							Logger.Say("     - Throws all Players an 'Client Out of Sync Message'");
							Logger.Say("     - Disconnects All Players From the Server");
							Logger.Say("     - Saves all Players in Database");
							Logger.Say("     - Shutsdown UCS.");
							Logger.Print("---------------------------------------------------------------------------->");
							break;
						case "gui":
							Logger.Print("------------------------------------------------------------------------------->");
							Logger.Say("/gui > Starts the UCS Gui which includes many features listed here:");
							Logger.Say("     - Status Controler/Manager");
							Logger.Say("     - Player Editor");
							Logger.Say("     - Config.UCS editor.");
							Logger.Print("------------------------------------------------------------------------------->");
							break;
						case "restart":
							Logger.Print("---------------------------------------------------------------------------->");
							Logger.Say("/shutdown > Restarts UCS instantly after doing the following:");
							Logger.Say("     - Throws all Players an 'Client Out of Sync Message'");
							Logger.Say("     - Disconnects All Players From the Server");
							Logger.Say("     - Saves all Players in Database");
							Logger.Say("     - Restarts UCS.");
							Logger.Print("---------------------------------------------------------------------------->");
							break;
						}
					}
					break;
				default:
					Logger.Say("Unknown command, type \"/help\" for a list containing all available commands.");
					break;
				case "gui":
					break;
				}
			}
		});
		T.Start();
	}

	public static void StartMaintenance()
	{
		Logger.Print("------------------------------------------------------------------->");
		Logger.Say("Please type in now your Time for the Maintenance");
		Logger.Say("(Seconds): ");
		string text = Console.ReadLine();
		Time = Convert.ToInt32(text + 0 + 0 + 0);
		Logger.Say("Server will be restarted in 5min and will start with the");
		Logger.Say("Maintenance Mode (" + Time + ")");
		Logger.Print("------------------------------------------------------------------->");
		foreach (Level vOnlinePlayer in ResourcesManager.GetOnlinePlayersSnapshot())
		{
			new ShutdownStartedMessage(vOnlinePlayer.Client)
			{
				SecondsUntilShutdown = 300
			}.Send();
		}
		Timer.Elapsed += ShutdownMessage;
		Timer.Interval = 30000.0;
		Timer.Start();
		Timer2.Elapsed += ActivateFullMaintenance;
		Timer2.Interval = 300000.0;
		Timer2.Start();
		MaintenanceMode = true;
	}

	private static void ShutdownMessage(object sender, EventArgs e)
	{
		foreach (Level vOnlinePlayer in ResourcesManager.GetOnlinePlayersSnapshot())
		{
		}
	}

	private static void ActivateFullMaintenance(object sender, EventArgs e)
	{
		Timer.Stop();
		Timer2.Stop();
		Timer3.Elapsed += DisableMaintenance;
		Timer3.Interval = Time;
		Timer3.Start();
		Console.ForegroundColor = ConsoleColor.Yellow;
		Logger.Say("Full Maintenance has been started!");
		Console.ResetColor();
		if (Time >= 7000)
		{
			Logger.Say();
			Logger.Error("Please type in a valid time!");
			Logger.Error("20min = 1200, 10min = 600");
			Logger.Say();
			StartMaintenance();
		}
		foreach (Level item in ResourcesManager.m_vInMemoryLevels.Values.ToList())
		{
			ResourcesManager.DropClient(item.Client.SocketHandle);
		}
	}

	private static void DisableMaintenance(object sender, EventArgs e)
	{
		Time = 0;
		MaintenanceMode = false;
		Timer3.Stop();
		Logger.Say("Maintenance Mode has been stopped.");
	}

	public static bool GetMaintenanceMode()
	{
		return MaintenanceMode;
	}

	public static void SetMaintenanceMode(bool m)
	{
		MaintenanceMode = m;
	}

	public static int GetMaintenanceTime()
	{
		return Time;
	}
}
