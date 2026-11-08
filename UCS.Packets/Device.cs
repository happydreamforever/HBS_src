using System;
using System.Net.Sockets;
using System.Threading;
using UCS.Core.Distribution.Native;
using UCS.Core;
using UCS.Core.Network;
using UCS.Helpers;
using UCS.Helpers.Binary;
using UCS.Logic;
using UCS.Logic.Clan.StreamEntry;
using UCS.Logic.StreamEntry;
using UCS.Logic.Enums;
using UCS.Packets.Messages.Server;

namespace UCS.Packets;

internal class Device
{
    private static long _nextNativeHandle;
    internal INativeSessionTransport NativeTransport;
    internal string NativeSessionId;
    internal long NativeAuthenticatedPlayerId;
    internal string NativePassToken;
    internal Action<Exception> NativeFailure;

    internal Device(string sessionId, long playerId, string passToken, INativeSessionTransport transport)
    {
        if (string.IsNullOrEmpty(sessionId) || playerId <= 0 || string.IsNullOrEmpty(passToken) || transport == null)
            throw new ArgumentException("A native session requires authenticated player binding");
        NativeSessionId = sessionId;
        NativeAuthenticatedPlayerId = playerId;
        NativePassToken = passToken;
        NativeTransport = transport;
        Keys = new Crypto();
        SocketHandle = new IntPtr(-Interlocked.Increment(ref _nextNativeHandle));
    }

    internal void CloseTransport()
    {
        if (NativeTransport != null) { NativeTransport.Close(); return; }
        if (TlsConnection != null) { TlsConnection.Dispose(); return; }
        Socket?.Dispose();
    }

	private readonly object _preLoginSyncRoot = new object();
	internal readonly object SendSyncRoot = new object();

	internal int ClientMajorVersion = 30;

	internal int ClientBuild = 125;

	internal int ClientContentVersion;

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
	internal Boom.Connection.GameTlsConnection TlsConnection;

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
	internal bool PendingBattleBonusEligible;

	// High-Scores "Visit" scout: set in VisitedHomeDataMessage when a ranking
	// visit (TileIndex -1) was answered with the sentinel placement tile, so
	// AttackTileMessage can route the Attack! press to the VISITED player
	// instead of resolving the sentinel tile's own placement. Only honoured
	// while PlayerState stays VISIT.
	internal bool   PendingBattleIsVisit     = false;

	// Live Hammerman defence uses its own action/result tracking and never
	// enters the normal NPC/PvP loot or attack-history settlement.
	internal bool   PendingBattleIsHammermanDefence = false;
	internal int PendingHammermanActionCount;
	internal int PendingHammermanLastTick;
	internal System.Collections.Generic.List<Newtonsoft.Json.Linq.JObject> PendingHammermanActions;

	// Coop (Task Force) attack in progress: arms CoopReplayManager recording
	// of the battle commands so the fight can be replayed by alliance members.
	internal bool   PendingBattleIsCoop = false;

	// Megabase ("super crab") battle in progress: the level json path served
	// for this fight (octobase.json or level/megabase/stageN.json).
	// MissionProgressCommand reads it to print the client-mirrored win reward;
	// the megabase mission completing IS the win.
	internal string PendingMegabaseLevelFile = null;

	// The coop recording being captured for this device's in-flight battle.
	// Held on the Device (not a static table) so it lives exactly as long as
	// the other PendingBattle* state of the same fight; consumed by Finish.
	internal UCS.Logic.Manager.CoopReplayManager.Recording PendingCoopRecording;

	// Sculptor session clock (SculptorRandom). Every 24101 reloads the client's
	// level: its subtick counter restarts at 0 and its startTime is the unix
	// time sent in that 24101. HomeClientUnixTime = that sent time (seeds a
	// sculptor that has no saved r-keys); SculptorTimerEndSubtick = the
	// production timer's end in the current level's subticks (60 per second),
	// so 523's speed-up cost uses the client's exact remaining seconds.
	// -1 = no production timer known.
	internal int    HomeClientUnixTime       = 0;
	internal int    SculptorTimerEndSubtick  = -1;

	// Clears the battle-scoped pending state. Called whenever a new fight is armed
	// so a target can never inherit the previous one's flags.
	internal void ClearPendingBattle()
	{
		PendingBattleTargetId = 0L;
		PendingBattleIsNpc = false;
		PendingBattleBonusEligible = false;
		PendingBattleIsVisit = false;
		PendingBattleIsHammermanDefence = false;
		PendingBattleIsCoop = false;
		PendingMegabaseLevelFile = null;
		PendingCoopRecording = null;
		PendingHammermanActionCount = 0;
		PendingHammermanLastTick = 0;
		PendingHammermanActions = null;
	}

	// Set true after the first ExecuteCommandsMessage (14102) is processed.
	// Used to notify the client app that gameplay has started and loading is done.
	internal bool FirstExecuteCommandsProcessed = false;

    // Durable native spectator subscription generations; included in session snapshots.
    internal string PendingLiveSpectateSubscription;
    internal string ActiveLiveSpectateSubscription;

	// Consecutive client frames that failed to decrypt even after the nonce
	// resync probe. A session whose key line is truly foreign (observed after
	// the client re-logged on a second socket while keeping the first) can
	// never recover - Device.Process drops it after a few misses so the client
	// reconnects immediately instead of tapping against a dead session until
	// its own timeout.
	internal int ConsecutiveDecryptFailures;

	// Serialized server->client sends: Gateway drains this queue with exactly
	// one outstanding SendAsync on the socket (see Gateway.PumpSends).
	internal readonly System.Collections.Concurrent.ConcurrentQueue<Message> PendingSends = new System.Collections.Concurrent.ConcurrentQueue<Message>();
	internal bool SendChainActive;

	// The activity replay fixture is pushed once after gameplay finishes loading.
	// Sending it during authentication is too early for the native activity UI.
	internal bool ActivityReplayEntrySent = false;

	public byte _AddBool_BoolCounter;

	internal bool Connected => NativeTransport != null ? NativeTransport.IsConnected : TlsConnection != null ? TlsConnection.IsConnected
		: Socket.Connected && (!Socket.Poll(1000, SelectMode.SelectRead) || Socket.Available != 0);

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
        if (NativeTransport != null) return NativeTransport.IsConnected;
		if (TlsConnection != null) return TlsConnection.IsConnected;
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
			// Consume complete frames from the front of the accumulated bytes
			// and leave any partial tail in Token.Packet for the next arrival.
			// The previous recursive version returned early on a partial frame
			// WITHOUT clearing the token, so a client burst split across TCP
			// segments re-processed every already-handled message on the next
			// arrival — each pass bumped Keys.SNonce again and every following
			// message failed "Tried to decrypt an incomplete message" for the
			// rest of the session (live 10/17, 11:12 session: all taps lost).
			int offset = 0;
			while (Buffer.Length - offset >= 7)
			{
				Reader header = new Reader(Buffer);
				header.BaseStream.Position = offset;
				int identifier = header.ReadUInt16();
				int length = header.ReadInt24();
				int version = header.ReadUInt16();
				if (Buffer.Length - offset - 7 < length)
				{
					break; // the frame's tail is still in flight
				}
				offset += 7 + length;
				// Hand each message a reader positioned AT ITS PAYLOAD with the
				// rest of the buffer still visible — the exact contract the
				// old whole-buffer reader had (Decrypt reads Length bytes;
				// a Decode that overreads past its declared length still sees
				// the following bytes instead of hitting a sliced stream).
				using Reader reader = new Reader(Buffer);
				reader.BaseStream.Position = offset - length;
				if (MessageFactory.Messages.ContainsKey(identifier))
				{
					Message message = Activator.CreateInstance(MessageFactory.Messages[identifier], this, reader) as Message;
					message.Identifier = (ushort)identifier;
					message.Length = length;
					message.Version = (ushort)version;
					message.Reader = reader;
					try
					{
						Logger.Write($"Message {message.GetType().Name} ({identifier}) is handled");
						message.Decrypt();
						message.Decode();
						message.Process();
					}
					catch (System.Security.Cryptography.CryptographicException ex)
					{
                        if (NativeTransport != null) { NativeFailure?.Invoke(ex); throw; }
						// A frame the resync probe could not open. Log the first
						// miss of a streak in full, then one line each; after a
						// handful the session is cryptographically dead - kill the
						// socket so the client reconnects with fresh keys (its
						// relogin is clean; only the superseded session is lost).
						ConsecutiveDecryptFailures++;
						if (ConsecutiveDecryptFailures == 1)
						{
							Logger.WriteDebug("接收来自客户端的消息时发生异常！");
							Logger.WriteDebug("【异常类型】 " + ex.ToString());
							Logger.WriteDebug("【异常来源】 " + ex.Message);
						}
						Logger.Write($"[Crypto] player {Player?.Avatar?.UserID}: undecryptable frame #{identifier} " +
							$"({ConsecutiveDecryptFailures} consecutive, len={length}).");
						if (ConsecutiveDecryptFailures >= 6)
						{
							Logger.Write($"[Crypto] player {Player?.Avatar?.UserID}: {ConsecutiveDecryptFailures} consecutive undecryptable frames - " +
								"dropping the socket so the client reconnects with fresh keys.");
							Token.Aborting = true;
							try
							{
								Resources.Gateway.Disconnect(Token.Args);
							}
							catch
							{
							}
							try
							{
								Socket.Close(2);
							}
							catch
							{
							}
							return;
						}
					}
					catch (Exception ex)
					{
                        if (NativeTransport != null) { NativeFailure?.Invoke(ex); throw; }
						Logger.WriteDebug("接收来自客户端的消息时发生异常！");
						Logger.WriteDebug("【异常类型】 " + ex.ToString());
						Logger.WriteDebug("【异常来源】 " + ex.Message);
						Logger.WriteDebug("【错误源】 " + ex.Source);
						Logger.WriteDebug("【堆栈信息】 " + ex.StackTrace);
					}
				}
				else
				{
					byte[] unhandledPayload = reader.ReadBytes(length);
					Logger.Write($"Message {identifier} is unhandled (len={length}, hex={BitConverter.ToString(unhandledPayload).Replace("-", "")})");
					Keys.SNonce.Increment();
				}
			}
			Token.KeepTail(Buffer, offset);
		}
	}

	internal void SendAllianceStreamEntry(AllianceStreamEntry entry)
	{
		new AllianceStreamEntryMessage(this)
		{
			Entry = entry
		}.Send();
	}

	internal void SendAvatarStreamEntry(AvatarStreamEntry entry, int streamType = 1)
	{
		new AvatarStreamEntryMessage(this)
		{
			Entry = entry,
			StreamType = streamType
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
