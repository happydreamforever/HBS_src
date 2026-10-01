using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using UCS.Core.Network;
using UCS.Helpers;
using UCS.Logic;
using UCS.Logic.Clan.StreamEntry;
using UCS.Logic.Combat;
using UCS.Logic.StreamEntry;
using UCS.Packets;

namespace UCS.Core;

internal class ResourcesManager : IDisposable
{
	internal static ConcurrentDictionary<IntPtr, Device> m_vClients = new ConcurrentDictionary<IntPtr, Device>();

	internal static ConcurrentDictionary<long, Level> m_vInMemoryLevels = new ConcurrentDictionary<long, Level>();

	internal static ConcurrentDictionary<long, object> m_vPlayerLocks = new ConcurrentDictionary<long, object>();

	internal static List<Level> m_vOnlinePlayers = new List<Level>();

	private static readonly object OnlinePlayersLock = new object();

	private static readonly object FallbackPlayerLock = new object();

	private static DatabaseManager m_vDatabase;

	public ResourcesManager()
	{
		m_vDatabase = new DatabaseManager();
		// P4: purge expired shield/guard/revenge entries on startup
		CombatStateManager.Cleanup();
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
		lock (OnlinePlayersLock)
		{
			return m_vOnlinePlayers.Find((Level p) => p != null && p.Avatar != null && p.Avatar.UserID == playerId);
		}
	}

	internal static List<Level> GetOnlinePlayersSnapshot()
	{
		lock (OnlinePlayersLock)
		{
			return m_vOnlinePlayers.ToList();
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
		m_vClients.TryAdd(Client.Socket.Handle, Client);
	}

	public static void DropClient(IntPtr socketHandle)
	{
		try
		{
			Device value = null;
			m_vClients.TryRemove(socketHandle, out value);
			value?.StopDiamondAddTestLoop();
			if (value?.Player != null)
			{
				LogPlayerOut(value.Player);
			}
		}
		catch (Exception)
		{
		}
	}

	public static void DropClient(Device client)
	{
		try
		{
			client.StopDiamondAddTestLoop();
			m_vClients.TryRemove(client.SocketHandle);
			if (client.Player != null)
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
		return new Level(id, token);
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
			return m_vOnlinePlayers.Contains(l);
		}
	}

	public static bool IsPlayerOnline(long player_id)
	{
		lock (OnlinePlayersLock)
		{
			return m_vOnlinePlayers.Any((Level p) => p != null && p.Avatar != null && p.Avatar.UserID == player_id);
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
			l.Client = c;
			c.Player = l;
			lock (OnlinePlayersLock)
			{
				if (!m_vOnlinePlayers.Contains(l))
				{
					m_vOnlinePlayers.Add(l);
					LoadLevel(l);
					Program.TitleU();
				}
				else
				{
					int index = m_vOnlinePlayers.IndexOf(l);
					m_vOnlinePlayers[index] = l;
				}
			}
		}
	}

	public static void LogPlayerOut(Level level)
	{
		lock (GetPlayerLock(level.Avatar.UserID))
		{
			if (!level.Avatar.AccountBanned)
			{
				File.WriteAllText($"Saves/pp/{level.Avatar.UserID}.json", level.Avatar.SaveTOJSONHBVer);
				level.homeBaseManager.ProcessAndSave();
				PlayerSaveMysqlMirror.Save(level);
				Logger.Write($"玩家 {level.Avatar.UserID} 退出了游戏。");
			}
			else
			{
				Logger.Write($"玩家 {level.Avatar.UserID} 退出了游戏，该玩家被封禁，不会保存存档。");
			}
			lock (OnlinePlayersLock)
			{
				m_vOnlinePlayers.Remove(level);
			}
			m_vInMemoryLevels.TryRemove(level.Avatar.UserID);
			m_vClients.TryRemove(level.Client.SocketHandle);
			Program.TitleD();
		}
	}

	private static Level GetInMemoryPlayer(long id)
	{
		return m_vInMemoryLevels.ContainsKey(id) ? m_vInMemoryLevels[id] : null;
	}

	public static void SendMessageToAllOnlinePlayers(Message msg)
	{
		foreach (Level item in m_vInMemoryLevels.Values.ToList())
		{
			msg.setDevice(item.Client);
			msg.Send();
		}
	}

	public static void SendAllianceStreamEntryToAllOnlinePlayers(AllianceStreamEntry entry)
	{
		foreach (Level item in m_vInMemoryLevels.Values.ToList())
		{
			item.Client.SendAllianceStreamEntry(entry);
		}
	}

	// Online members of a given alliance (Task Force) — used to scope chat/events and
	// to push member add/remove updates only to the force, not everyone online.
	public static List<Level> GetOnlineAllianceMembers(long allianceId)
	{
		return m_vInMemoryLevels.Values.Where((Level l) => l.Avatar != null && l.Avatar.AllianceId == allianceId && allianceId != 0L).ToList();
	}

	public static void SendAllianceStreamEntryToAllianceMembers(long allianceId, AllianceStreamEntry entry)
	{
		foreach (Level item in GetOnlineAllianceMembers(allianceId))
		{
			item.Client.SendAllianceStreamEntry(entry);
		}
	}

	// Coop entries (sabotage type 9, attack type 30, summary type 99) must ride
	// 24412 AvatarStreamEntryMessage: 24312's client factory only builds types
	// 2..6 and its decode derefs the null unchecked (the round-2 device crash),
	// while 24412's AvatarStreamEntryFactory builds 9/30/60/99 and null-checks.
	public static void SendAvatarStreamEntryToAllianceMembers(long allianceId, AvatarStreamEntry entry)
	{
		foreach (Level item in GetOnlineAllianceMembers(allianceId))
		{
			item.Client.SendAvatarStreamEntry(entry);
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
