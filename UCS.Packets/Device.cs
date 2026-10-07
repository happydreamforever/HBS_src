using System;
using System.Collections.Generic;
using System.Net.Sockets;
using System.Threading;
using UCS.Core;
using UCS.Core.Network;
using UCS.Helpers;
using UCS.Helpers.Binary;
using UCS.Logic;
using UCS.Logic.Clan.StreamEntry;
using UCS.Logic.StreamEntry;
using UCS.Logic.Enums;
using UCS.Packets.Commands.Server;
using UCS.Packets.Messages.Server;

namespace UCS.Packets;

internal class Device
{
	private readonly object _preLoginSyncRoot = new object();
	private System.Threading.Timer _diamondAddTestTimer;
	private int _diamondAddTestLoopRunning;
	private int _diamondAddTestGrantNumber;

	internal readonly object SendSyncRoot = new object();

	internal string AdvertiseID;

	internal string AndroidID;

	internal uint ClientSeed;

	internal string Interface;

	internal string IPAddress;

	internal Crypto Keys;

	internal string MACAddress;

	internal string Model;

	internal string OpenUDID;

	internal string OSVersion;

	internal Level Player;

	internal State PlayerState = State.DISCONNECTED;

	internal Socket Socket;

	internal IntPtr SocketHandle;

	internal Token Token;

	internal string VendorID;

	// Outpost battle tracking: set in NpcDataMessage when attacking an outpost tile,
	// consumed in EndCombatCommand to capture it.
	internal int    PendingOutpostLevelId    = 0;
	internal string PendingOutpostNpcName    = null;
	internal string PendingOutpostLevelFile  = null;
	internal int    PendingOutpostRes        = 0;
	internal int    PendingOutpostProduction = 0;

	// PvP battle tracking (P1/P2): set in VisitedHomeDataMessage when the player visits
	// another player, consumed in HomeBattleReplayDataMessage to record a real replay.
	// For NPC attacks, this holds the NPC level id (negative to distinguish).
	internal long   PendingBattleTargetId    = 0L;
	internal bool   PendingBattleIsNpc       = false;

	// npc raid reward settle: the building count of the level 24133 actually
	// served for the fight (captured in NpcDataMessage.Encode, attacks only).
	// GoHomeMessage's settle rolls the per-building "chance to get" drops
	// (NpcChanceLoot) against this exact layout — the client rolls them on the
	// device per destroyed building and never reports the outcome.
	internal int    PendingNpcBuildingCount  = 0;

	// The npc row gid (the 24133 tail's num8) the fight's level loaded with.
	// The client seeds its battle-time chance rolls from getInstanceID of this
	// row (gid % 1e6) plus the map node's seed — capturing num8 (it can deviate
	// from the csv-resolved row: mercenary/empire overrides, LayoutOverride,
	// the tile specials) lets GoHomeMessage's settle replay the device's exact
	// drops instead of an independent roll (NpcChanceLoot).
	internal int    PendingBattleNpcGlobalId = 0;

	// NPC battle KIND, resolved from the npcs.csv row of the level 24133 served
	// (mirrors the client's LogicNpcData flags the achievement reader keys on):
	// 0 = plain npc/none, 1 = Hammerman Lt. boss base (level/bossfight/bossN,
	// client win_boss), 2 = Dr. T event island (IsEvent, client win_event),
	// 3 = War Factory (IsGearheartEvent, client gearheart points). Consumed by
	// AttackResultMessage's achievement hooks; cleared with the other pending
	// battle fields at settle.
	internal int    PendingBattleNpcKind     = 0;
	internal string PendingBattleNpcName     = null;

	// Sculptor session clock (SculptorRandom). Every 24101 reloads the client's
	// level: its subtick counter restarts at 0 and its startTime is the unix
	// time sent in that 24101. HomeClientUnixTime = that sent time (seeds a
	// sculptor that has no saved r-keys); SculptorTimerEndSubtick = the
	// production timer's end in the current level's subticks (60 per second),
	// so 523's speed-up cost uses the client's exact remaining seconds.
	// -1 = no production timer known.
	internal int    HomeClientUnixTime       = 0;
	internal int    SculptorTimerEndSubtick  = -1;

	// Coop (operation) raid tracking: set in AttackCoopBaseMessage right after the
	// 24133 goes out — NpcDataMessage.Encode overwrites PendingBattleTargetId with
	// the tile LevelID, so the coop raid needs its own marker — and consumed in
	// GoHomeMessage (30.125 never sends 14116, coming home is the only battle-end
	// signal the server gets).
	internal bool   PendingBattleIsCoop      = false;
	internal int    PendingCoopBaseId        = 0;

	// Coop raid replay recording: PendingCoopReplayId is armed in
	// AttackCoopBaseMessage together with the battle markers, the raw 14102
	// command blobs land in PendingReplayCommands (ExecuteCommandsMessage), and
	// GoHomeMessage's settle freezes the store entry. The type-30 battle-log
	// entry carries the same id, so the client's Watch Replay (14366) resolves
	// to the recorded raid.
	internal long   PendingCoopReplayId      = 0;
	internal List<byte[]> PendingReplayCommands;
	internal int    PendingReplayEndSubtick  = 0;

	// Hammerman Strikes Back LIVE defence recording: StartHammerManAttackMessage
	// arms PendingHammermanCmds (live mode), ExecuteCommandsMessage turns each
	// executed battle command into its replay-JSON form ({ct, c:{base:{t},..}}),
	// and GoHomeMessage's Finish writes the recording so the next 24114 for this
	// stage replays the real fight instead of the synthetic ladder.
	internal int    PendingHammermanStage    = 0;
	internal List<Newtonsoft.Json.Linq.JObject> PendingHammermanCmds;
	internal int    PendingHammermanEndTick  = 0;

	// The ContentVersion the client sent at login (Authentication 10101); the
	// server echoes it back on 20104, and the client holds it at GameMain+0xc8.
	// BattleLogPopover::isReplayEnabled (@0x229ea9) only shows the Watch Replay
	// button on a type-30 entry whose contentVersion field equals that value.
	internal int    LoginContentVersion      = 0;

	// Set true after the first ExecuteCommandsMessage (14102) is processed.
	// Used to notify the client app that gameplay has started and loading is done.
	internal bool FirstExecuteCommandsProcessed = false;

	public byte _AddBool_BoolCounter;

	internal bool Connected => Socket.Connected && (!Socket.Poll(1000, SelectMode.SelectRead) || Socket.Available != 0);

	public Device(Socket so)
	{
		Socket = so;
		Keys = new Crypto();
		SocketHandle = so.Handle;
	}

	public Device(Socket so, Token token)
	{
		Socket = so;
		Keys = new Crypto();
		Token = token;
		SocketHandle = so.Handle;
	}

	public bool IsClientSocketConnected()
	{
		try
		{
			return (!Socket.Poll(1000, SelectMode.SelectRead) || Socket.Available != 0) && Socket.Connected;
		}
		catch
		{
			return false;
		}
	}

	private object GetProcessingLock()
	{
		if (Player != null && Player.Avatar != null && Player.Avatar.UserID > 0)
		{
			return ResourcesManager.GetPlayerLock(Player.Avatar.UserID);
		}
		return _preLoginSyncRoot;
	}

	internal void Process(byte[] Buffer)
	{
		lock (GetProcessingLock())
		{
			if (Buffer.Length < 7)
			{
				return;
			}
			int[] array = new int[3];
			using Reader reader = new Reader(Buffer);
			array[0] = reader.ReadUInt16();
			array[1] = reader.ReadInt24();
			array[2] = reader.ReadUInt16();
			if (Buffer.Length - 7 < array[1])
			{
				return;
			}
			if (MessageFactory.Messages.ContainsKey(array[0]))
			{
				Message message = Activator.CreateInstance(MessageFactory.Messages[array[0]], this, reader) as Message;
				message.Identifier = (ushort)array[0];
				message.Length = array[1];
				message.Version = (ushort)array[2];
				message.Reader = reader;
				try
				{
					Logger.Write($"Message {message.GetType().Name} ({array[0]}) is handled");
					message.Decrypt();
					message.Decode();
					message.Process();
				}
				catch (Exception ex)
				{
					Logger.WriteDebug("接收来自客户端的消息时发生异常！");
					Logger.WriteDebug("【异常类型】 " + ex.ToString());
					Logger.WriteDebug("【异常来源】 " + ex.Message);
					Logger.WriteDebug("【错误源】 " + ex.Source);
					Logger.WriteDebug("【堆栈信息】 " + ex.StackTrace);
				}
			}
			else
			{
				byte[] unhandledPayload = reader.ReadBytes(array[1]);
				Logger.Write($"Message {array[0]} is unhandled (len={array[1]}, hex={BitConverter.ToString(unhandledPayload).Replace("-", "")})");
				Keys.SNonce.Increment();
			}
			if (Buffer.Length - 7 - array[1] >= 7)
			{
				Process(reader.ReadBytes(Buffer.Length - 7 - array[1]));
			}
			else
			{
				Token.Reset();
			}
		}
	}

	internal void SendAllianceStreamEntry(AllianceStreamEntry entry)
	{
		new AllianceStreamEntryMessage(this)
		{
			Entry = entry
		}.Send();
	}

	internal void SendAvatarStreamEntry(AvatarStreamEntry entry)
	{
		new AvatarStreamEntryMessage(this)
		{
			Entry = entry
		}.Send();
	}

	internal void SendRemoveAvatarStreamEntry(long entryId)
	{
		new RemoveAvatarStreamEntryMessage(this)
		{
			EntryID = entryId
		}.Send();
	}

	internal void SendAvatarStreamUnreadCount(int count)
	{
		new AvatarStreamUnreadCountMessage(this)
		{
			UnreadCount = count
		}.Send();
	}

	internal void SendServerCommand(Command server_command, bool forceExecute = false)
	{
		new AvailableServerCommandMessage(this)
		{
			server_command = server_command,
			ForceExecute = forceExecute
		}.Send();
	}

	// kkk diamond repeat-grant test (+500 every 10 s after login). DISABLED —
	// flip to true to resume the loop; all the loop code below is kept.
	internal const bool DiamondAddTestEnabled = false;

	internal void StartDiamondAddTestLoop()
	{
		if (!DiamondAddTestEnabled)
		{
			return;
		}
		if (Player?.Avatar == null || Player.Avatar.UserID != 100026L)
		{
			return;
		}
		if (Interlocked.CompareExchange(ref _diamondAddTestLoopRunning, 1, 0) != 0)
		{
			return;
		}

		System.Threading.Timer timer = new System.Threading.Timer(DiamondAddTestTick, null, Timeout.Infinite, Timeout.Infinite);
		_diamondAddTestTimer = timer;
		if (Volatile.Read(ref _diamondAddTestLoopRunning) == 1)
		{
			timer.Change(TimeSpan.FromSeconds(10), Timeout.InfiniteTimeSpan);
			Logger.Write("[Diamonds] kkk repeat test started: +500 every 10 seconds until disconnect.");
		}
		else
		{
			timer.Dispose();
		}
	}

	internal void StopDiamondAddTestLoop()
	{
		if (Interlocked.Exchange(ref _diamondAddTestLoopRunning, 0) == 0)
		{
			return;
		}

		System.Threading.Timer timer = Interlocked.Exchange(ref _diamondAddTestTimer, null);
		timer?.Dispose();
		Logger.Write($"[Diamonds] kkk repeat test stopped after {_diamondAddTestGrantNumber} grant(s).");
	}

	private void DiamondAddTestTick(object state)
	{
		if (Volatile.Read(ref _diamondAddTestLoopRunning) == 0)
		{
			return;
		}
		if (!IsClientSocketConnected() || Player?.Avatar == null || Player.Avatar.UserID != 100026L)
		{
			StopDiamondAddTestLoop();
			return;
		}

		if (!DiamondsAddedCommand.GrantFreeAndSend(this, 500, out int balance, out string error))
		{
			Logger.WriteError("[Diamonds] kkk repeat test stopped after a failed grant: " + error);
			StopDiamondAddTestLoop();
			return;
		}

		int grantNumber = Interlocked.Increment(ref _diamondAddTestGrantNumber);
		Logger.Write($"[Diamonds] kkk repeat grant #{grantNumber}: +500, balance={balance}");

		if (Volatile.Read(ref _diamondAddTestLoopRunning) == 1)
		{
			try
			{
				_diamondAddTestTimer?.Change(TimeSpan.FromSeconds(10), Timeout.InfiniteTimeSpan);
			}
			catch (ObjectDisposedException)
			{
			}
		}
	}

	internal void SendServerErrorMessage(int Reason)
	{
		new ServerErrorMessage(this, 404).Send();
	}

	internal void SendCommandFeedback(string message)
	{
		new CommandFeedback(this)
		{
			FeedbackMessage = message
		}.Send();
	}

	internal void CommandFailedNoPermission(int PunishmentBanSeconds)
	{
		if (PunishmentBanSeconds > 0)
		{
			SendCommandFeedback($"你没有权限这么做！奖励封禁{PunishmentBanSeconds}秒 O(∩_∩)O哈哈~");
			Player.Avatar.BanPlayer(180);
			new ServerErrorMessage(this, 403).Send();
		}
		else
		{
			SendCommandFeedback("你没有权限这么做！");
		}
	}
}
