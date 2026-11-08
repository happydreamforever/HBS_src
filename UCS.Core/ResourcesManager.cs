using UCS.Helpers.List;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using MongoDB.Driver;
using UCS.Core.Network;
using UCS.Helpers;
using UCS.Logic;
using UCS.Logic.Clan.StreamEntry;
using UCS.Logic.Combat;
using UCS.Logic.Manager;
using UCS.Packets;

namespace UCS.Core;

internal class ResourcesManager : IDisposable
{
	internal static ConcurrentDictionary<IntPtr, Device> m_vClients = new ConcurrentDictionary<IntPtr, Device>();

	internal static ConcurrentDictionary<long, Level> m_vInMemoryLevels = new ConcurrentDictionary<long, Level>();

	// A disconnected player's only dirty copy must survive a MongoDB outage.
	internal static readonly ConcurrentDictionary<long, Level> PendingPlayerSaves = new ConcurrentDictionary<long, Level>();

	internal static ConcurrentDictionary<long, object> m_vPlayerLocks = new ConcurrentDictionary<long, object>();

	internal static Dictionary<long, Level> m_vOnlinePlayers = new Dictionary<long, Level>();

	private static readonly object OnlinePlayersLock = new object();

	private static readonly object FallbackPlayerLock = new object();

	private static DatabaseManager m_vDatabase;

	public ResourcesManager(bool cleanupSharedState = true)
	{
		m_vDatabase = new DatabaseManager();
		// P4: purge expired shield/guard/revenge entries on startup
        if (cleanupSharedState) CombatStateManager.Cleanup();
	}

	internal static object GetPlayerLock(long playerId)
	{
		if (playerId <= 0)
		{
			return FallbackPlayerLock;
		}
		return m_vPlayerLocks.GetOrAdd(playerId, _ => new object());
	}

	internal static int GetOnlinePlayerCount()
	{
		lock (OnlinePlayersLock)
		{
			return m_vOnlinePlayers.Count;
		}
	}

	internal static Level FindOnlinePlayer(long playerId)
	{
#if HBS_NATIVE
        var native = UCS.Core.Distribution.Native.NativeFrameContext.Current;
        if (native != null && (native.IsSharedService || native.PlayerId != playerId)) return null;
#endif
		lock (OnlinePlayersLock)
		{
			return m_vOnlinePlayers.TryGetValue(playerId, out Level player) ? player : null;
		}
	}

	internal static List<Level> GetOnlinePlayersSnapshot()
	{
		lock (OnlinePlayersLock)
		{
			return m_vOnlinePlayers.Values.ToList();
		}
	}

	public static void AddClient(Socket _Socket)
	{
		Device device = new Device(_Socket)
		{
			IPAddress = ((IPEndPoint)_Socket.RemoteEndPoint).Address.ToString()
		};
		m_vClients.TryAdd(device.Socket.Handle, device);
	}

	public static void AddClient(Device Client)
	{
		m_vClients.TryAdd(Client.SocketHandle, Client);
	}

	public static void DropClient(IntPtr socketHandle)
	{
		try
		{
			Device value = null;
			m_vClients.TryRemove(socketHandle, out value);
			CoopSpectateManager.OnDeviceGone(value);
			// Only the socket that still owns the player may log them out:
			// after a relog (LogPlayerIn supersedes the old socket and points
			// level.Client at the new device) the dying OLD socket must not
			// save its stale Level twin over the live session.
			if (value?.Player != null && value.Player.Client == value)
			{
				LogPlayerOut(value.Player);
			}
		}
		catch (Exception ex)
		{
			Logger.WriteError("[MongoDB] client cleanup failed; unsaved state retained: " + ex.Message);
		}
	}

    // A failed native transaction must discard its mutable Level and crypto
    // session rather than run the legacy logout-save path outside that transaction.
    internal static void ForgetNativeClient(Device client)
    {
        if (client == null) return;
        m_vClients.TryRemove(client.SocketHandle, out _);
        Level level = client.Player;
        if (level?.Avatar == null) return;
        lock (GetPlayerLock(level.Avatar.UserID))
        {
            bool removedOnline = false;
            lock (OnlinePlayersLock)
            {
                if (m_vOnlinePlayers.TryGetValue(level.Avatar.UserID, out Level online) && online == level && online.Client == client)
                    removedOnline = m_vOnlinePlayers.Remove(level.Avatar.UserID);
            }
            if (removedOnline) Program.TitleD();
            if (m_vInMemoryLevels.TryGetValue(level.Avatar.UserID, out Level memory) && memory == level && level.Client == client)
                m_vInMemoryLevels.TryRemove(level.Avatar.UserID, out _);
            if (PendingPlayerSaves.TryGetValue(level.Avatar.UserID, out Level dirty) && dirty == level)
                PendingPlayerSaves.TryRemove(level.Avatar.UserID, out _);
            if (level.Client == client) level.Client = null;
            client.Player = null;
        }
    }

	public static void DropClient(Device client)
	{
		try
		{
			CoopSpectateManager.OnDeviceGone(client);
			m_vClients.TryRemove(client.SocketHandle);
			if (client.Player != null && client.Player.Client == client)
			{
				LogPlayerOut(client.Player);
			}
		}
		catch (Exception ex)
		{
			Logger.WriteDebug("在 DropClient(Device client) 发生异常！");
			Logger.WriteDebug("ExceptionTracer发现了异常！");
			Logger.WriteDebug("【异常类型】 " + ex.ToString());
			Logger.WriteDebug("【异常来源】 " + ex.Message);
			Logger.WriteDebug("【错误源】 " + ex.Source);
			Logger.WriteDebug("【堆栈信息】 " + ex.StackTrace);
			Logger.WriteDebug("异常报告完毕！");
		}
	}

	public static List<long> GetAllPlayerIds()
	{
		return m_vDatabase.GetAllPlayerIds();
	}

	public static Device GetClient(IntPtr socketHandle)
	{
		return m_vClients.ContainsKey(socketHandle) ? m_vClients[socketHandle] : null;
	}

	public static List<Device> GetConnectedClients()
	{
		return m_vClients.Values.ToList();
	}

	public static Level GetPlayer(long id, string token)
	{
#if HBS_NATIVE
        UCS.Core.Distribution.Native.NativePersistence.AssertPlayerWrite(id);
#endif
		lock (GetPlayerLock(id))
		{
			if (PendingPlayerSaves.TryGetValue(id, out Level pending))
			{
				// Refuse a stale reload if the last disconnect could not commit.
				PlayerSaveMysqlMirror.Save(pending);
				PendingPlayerSaves.TryRemove(id, out _);
			}
			Level online = FindOnlinePlayer(id);
			if (online != null)
			{
				// A replacement login must not load an older autosave and erase
				// the superseded socket's still-uncommitted actions.
				online.homeBaseManager.ProcessHomeBase();
				PlayerSaveMysqlMirror.Save(online);
			}
			return new Level(id, token);
		}
	}

	public static void DisconnectClient(Device _Client)
	{
		DropClient(_Client.SocketHandle);
	}

	public static bool IsClientConnected(IntPtr socketHandle)
	{
		return m_vClients[socketHandle] != null && m_vClients[socketHandle].IsClientSocketConnected();
	}

	public static bool IsPlayerOnline(Level l)
	{
		lock (OnlinePlayersLock)
		{
			return l?.Avatar != null && m_vOnlinePlayers.TryGetValue(l.Avatar.UserID, out Level current) && current == l;
		}
	}

	public static bool IsPlayerOnline(long player_id)
	{
		lock (OnlinePlayersLock)
		{
			return m_vOnlinePlayers.ContainsKey(player_id);
		}
	}

	public static void LoadLevel(Level level)
	{
		m_vInMemoryLevels.TryAdd(level.Avatar.UserID, level);
	}

	public static void LogPlayerIn(Level l, Device c)
	{
		lock (GetPlayerLock(l.Avatar.UserID))
		{
			// The client sometimes opens a second socket without closing the
			// first (observed live 10/17: two full logins, the old socket never
			// dropped). GetPlayer builds a fresh Level per login, so without
			// this the online list holds TWO Level twins for one player and
			// m_vInMemoryLevels keeps answering with the stale one - keepalive,
			// WebAPI and exit-saves would all act on the dead twin. Supersede:
			// unregister and close the previous socket WITHOUT saving its twin
			// (the new Level was just loaded from the same disk state).
			Level stale = null;
			lock (OnlinePlayersLock)
			{
				m_vOnlinePlayers.TryGetValue(l.Avatar.UserID, out stale);
				if (stale == l) stale = null;
				if (stale != null)
				{
					m_vOnlinePlayers.Remove(stale.Avatar.UserID);
				}
			}
			if (stale != null)
			{
				m_vInMemoryLevels.TryRemove(stale.Avatar.UserID, out Level _);
				if (stale.Client != null)
				{
					m_vClients.TryRemove(stale.Client.SocketHandle);
					stale.Client.Player = null;
					try
					{
						stale.Client.CloseTransport();
					}
					catch (Exception)
					{
					}
				}
				Logger.Write($"[Login] player {l.Avatar.UserID} re-logged from a new socket; the previous socket was closed.");
			}
			l.Client = c;
			c.Player = l;
			lock (OnlinePlayersLock)
			{
				if (!m_vOnlinePlayers.ContainsKey(l.Avatar.UserID))
				{
					m_vOnlinePlayers.Add(l.Avatar.UserID, l);
					LoadLevel(l);
					Program.TitleU();
				}
				else
				{
					m_vOnlinePlayers[l.Avatar.UserID] = l;
				}
			}
		}
	}

	public static void LogPlayerOut(Level level)
	{
		if (level?.Avatar == null) return;
		// Every logout path funnels here (socket drop, kick, shutdown): an
		// attacker dying mid-coop-battle must not leave a zombie spectate
		// session, and a spectator leaving must free their slot.
		try
		{
			CoopSpectateManager.OnDeviceGone(level?.Client);
		}
		catch (Exception)
		{
		}
		lock (GetPlayerLock(level.Avatar.UserID))
		{
			long playerId = level.Avatar.UserID;
			if (m_vInMemoryLevels.TryGetValue(playerId, out Level current) && current != level)
				return; // A superseded socket cannot overwrite the replacement session.
			PendingPlayerSaves[playerId] = level;
			try
			{
				level.homeBaseManager.ProcessHomeBase();
				PlayerSaveMysqlMirror.Save(level);
				PendingPlayerSaves.TryRemove(playerId, out _);
				Logger.Write($"玩家 {level.Avatar.UserID} 退出了游戏。");
			}
			catch (Exception ex)
			{
				Logger.WriteError($"[MongoDB] logout save failed for player {playerId}; dirty state retained for retry: {ex.Message}");
			}
			lock (OnlinePlayersLock)
			{
				m_vOnlinePlayers.Remove(playerId);
			}
			m_vInMemoryLevels.TryRemove(level.Avatar.UserID);
			if (level.Client != null) m_vClients.TryRemove(level.Client.SocketHandle);
			Program.TitleD();
		}
	}

	internal static void RetryPendingPlayerSaves()
	{
		foreach (KeyValuePair<long, Level> entry in PendingPlayerSaves.ToArray())
		{
			lock (GetPlayerLock(entry.Key))
			{
				if (!PendingPlayerSaves.TryGetValue(entry.Key, out Level pending) || pending != entry.Value)
					continue;
				try
				{
					PlayerSaveMysqlMirror.Save(pending);
					PendingPlayerSaves.TryRemove(entry.Key, out _);
					Logger.Write($"[MongoDB] recovered pending logout save for player {entry.Key}.");
				}
				catch (Exception ex)
				{
					Logger.WriteError($"[MongoDB] retry failed for player {entry.Key}; dirty state retained: {ex.Message}");
					// Avoid one network deadline per pending player during an outage.
					if (ex is MongoConnectionException || ex is TimeoutException) return;
				}
			}
		}
	}

	private static Level GetInMemoryPlayer(long id)
	{
		return m_vInMemoryLevels.ContainsKey(id) ? m_vInMemoryLevels[id] : null;
	}

	// The connected device of an online player, or null. A login-built Level is
	// a fresh object — the live socket only hangs off the in-memory level — so
	// callers must go through here to push something to another player.
	public static Device GetOnlinePlayerDevice(long playerId)
	{
		return m_vInMemoryLevels.TryGetValue(playerId, out Level level) ? level?.Client : null;
	}

	public static void SendMessageToAllOnlinePlayers(Message msg)
	{
#if HBS_NATIVE
        if (UCS.Core.Distribution.Native.NativeFrameContext.Current != null)
        {
            msg.Encode();
            if (UCS.Core.Distribution.Native.NativePlayerEffects.RouteAllPacket(msg.Identifier, msg.Data.ToArray())) return;
        }
#endif
		foreach (Level item in m_vInMemoryLevels.Values.ToList())
		{
			msg.setDevice(item.Client);
			msg.Send();
		}
	}

	public static void SendAllianceStreamEntryToAllOnlinePlayers(AllianceStreamEntry entry)
	{
#if HBS_NATIVE
        if (UCS.Core.Distribution.Native.NativePlayerEffects.RouteAllPacket(24312, entry.Encode)) return;
#endif
		foreach (Level item in m_vInMemoryLevels.Values.ToList())
		{
			item.Client.SendAllianceStreamEntry(entry);
		}
	}

	// Online members of a given alliance (Task Force) — used to scope chat/events and
	// to push member add/remove updates only to the force, not everyone online.
	public static List<Level> GetOnlineAllianceMembers(long allianceId)
	{
#if HBS_NATIVE
        if (UCS.Core.Distribution.Native.NativeSharedRpc.IsRemote)
        {
            long ownPlayer = UCS.Core.Distribution.Native.NativeFrameContext.Current?.PlayerId ?? 0;
            return m_vInMemoryLevels.Values.Where(l => l.Avatar != null && l.Avatar.UserID == ownPlayer
                && l.Avatar.AllianceId == allianceId && allianceId != 0).ToList();
        }
#endif
		return m_vInMemoryLevels.Values.Where((Level l) => l.Avatar != null && l.Avatar.AllianceId == allianceId && allianceId != 0L).ToList();
	}

	public static void SendAllianceStreamEntryToAllianceMembers(long allianceId, AllianceStreamEntry entry)
	{
#if HBS_NATIVE
        if (UCS.Core.Distribution.Native.NativePlayerEffects.RouteAlliancePacket(allianceId, 24312, entry.Encode)) return;
#endif
		foreach (Level item in GetOnlineAllianceMembers(allianceId))
		{
			item.Client.SendAllianceStreamEntry(entry);
		}
	}

	// AvatarStreamEntry-family entries (battle log, coop attacks/summaries)
	// must ride 24412: the 24312 client decode only constructs entry types
	// 2..6 and null-derefs anything else. Stream 0 is the battle log.
	internal static void SendAvatarStreamEntryToAllianceMembers(long allianceId, UCS.Logic.StreamEntry.AvatarStreamEntry entry, int streamType = 0)
	{
#if HBS_NATIVE
        if (UCS.Core.Distribution.Native.NativeFrameContext.Current != null)
        {
            var body = new List<byte>();
            body.AddInt(entry.StreamEntryType);
            body.AddInt(streamType);
            body.AddRange(entry.Encode);
            if (UCS.Core.Distribution.Native.NativePlayerEffects.RouteAlliancePacket(allianceId, 24412, body.ToArray())) return;
        }
#endif
		foreach (Level item in GetOnlineAllianceMembers(allianceId))
		{
			item.Client.SendAvatarStreamEntry(entry, streamType);
		}
	}

	public static void SetGameObject(Level level, string json)
	{
		lock (GetPlayerLock(level.Avatar.UserID))
		{
			level.Avatar.LoadFromJSON(json);
			LogPlayerOut(level);
		}
	}

	public void Dispose()
	{
		m_vInMemoryLevels.Clear();
		lock (OnlinePlayersLock)
		{
			m_vOnlinePlayers.Clear();
		}
	}
}
