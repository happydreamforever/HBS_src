using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using UCS.Core;
using UCS.Database;
using UCS.Core.Network;
using UCS.Helpers;
using UCS.Logic.Clan;
using UCS.Logic.Manager;
using UCS.Packets;
using UCS.Packets.Messages.Server;

namespace UCS.WebAPI;

internal class API
{
	private static TcpListener Listener;

	private static volatile bool IsRunning;

	private static int Port = Utils.ParseConfigInt("APIPort");

	private static string URL = BuildUrl();

	private static string test_value_string;

	private static AuthService _auth;

	public static string GetHTML
	{
		get
		{
			try
			{
				return HTML().Replace("%ONLINEPLAYERS%", ResourcesManager.GetOnlinePlayerCount().ToString()).Replace("%INMEMORYPLAYERS%", ResourcesManager.m_vInMemoryLevels.Count.ToString()).Replace("%INMEMORYALLIANCES%", null)
					.Replace("%TOTALCONNECTIONS%", ResourcesManager.GetConnectedClients().Count.ToString())
					.Replace("%TEST_VALUE_STRING%", test_value_string);
			}
			catch (Exception)
			{
				return "The server encountered an internal error or misconfiguration and was unable to complete your request. (500)";
			}
		}
	}

	public static string GetjsonAPI
	{
		get
		{
			JObject value = new JObject
			{
				{ "test_value_string", test_value_string },
				{
					"online_players",
					ResourcesManager.GetOnlinePlayerCount().ToString()
				},
				{
					"in_mem_players",
					ResourcesManager.m_vInMemoryLevels.Count.ToString()
				},
				{
					"connected_sockets",
					ResourcesManager.GetConnectedClients().Count.ToString()
				},
				{
					"all_players",
					ObjectManager.MaxPlayerID
				},
				{
					"all_clans",
					ObjectManager.MaxAllianceID
				}
			};
			return JsonConvert.SerializeObject(value, Formatting.Indented);
		}
	}

	public static string HTML()
	{
		try
		{
			using StreamReader streamReader = new StreamReader("WebAPI/HTML/Statistics.html");
			return streamReader.ReadToEnd();
		}
		catch (Exception)
		{
			return "File not Found";
		}
	}

	public static string[] HTTPUrlProcessor(string urlString)
	{
		string stripped = Regex.Replace(urlString, "^https?://", "");
		return stripped.Split(new[] { '/' }, StringSplitOptions.RemoveEmptyEntries);
	}

	private static string BuildUrl()
	{
		string host = Utils.ParseConfigString("APIHost", "*");
		if (string.IsNullOrWhiteSpace(host))
		{
			host = "*";
		}
		return "http://" + host + ":" + Port + "/";
	}

	private static IPAddress ResolveBindAddress()
	{
		string host = Utils.ParseConfigString("APIHost", "*");
		if (string.IsNullOrWhiteSpace(host) || host == "*" || host == "+" || host == "0.0.0.0")
		{
			return IPAddress.Any;
		}
		if (host.Equals("localhost", StringComparison.OrdinalIgnoreCase))
		{
			return IPAddress.Loopback;
		}
		if (IPAddress.TryParse(host, out IPAddress address))
		{
			return address;
		}

		return Dns.GetHostAddresses(host).First(x => x.AddressFamily == AddressFamily.InterNetwork);
	}

	private static bool TryStartListener()
	{
		try
		{
			Logger.Write("[WebAPI] startup trace: resolving bind address");
			Logger.Write("[WebAPI] startup trace: URL=" + URL);
			Logger.Write("[WebAPI] startup trace: Port=" + Port);
			Logger.Write("[WebAPI] startup trace: OS=" + Environment.OSVersion);
			Logger.Write("[WebAPI] startup trace: Runtime=" + Environment.Version);
			Logger.Write("[WebAPI] startup trace: Is64BitProcess=" + Environment.Is64BitProcess);
			Logger.Write("[WebAPI] startup trace: Is64BitOS=" + Environment.Is64BitOperatingSystem);
			IPAddress address = ResolveBindAddress();
			Logger.Write("[WebAPI] startup trace: resolved bind address=" + address);
			Logger.Write("[WebAPI] startup trace: creating TcpListener");
			Listener = new TcpListener(address, Port);
			Logger.Write("[WebAPI] startup trace: starting TcpListener");
			Listener.Start();
			Logger.Write("[WebAPI] startup trace: TcpListener started successfully");
			IsRunning = true;
			return true;
		}
		catch (Exception ex)
		{
			Logger.WriteError($"WebAPI failed to start {URL}: {ex.Message}");
			Logger.WriteError("The game socket will keep running. Check APIHost/APIPort, or whether another process uses the port.");
			return false;
		}
	}

	public API()
	{
		new Thread((ThreadStart)delegate
		{
			try
			{
				if (Port == 80)
				{
					Logger.Say("Can't start the API on Port 80 using now default Port(8088)");
					Port = 8088;
					URL = BuildUrl();
				}

				_auth = new AuthService(string.Empty);

				if (!TryStartListener())
				{
					return;
				}

				Logger.Say("The WebAPI has been started on '" + Port + "'");
				while (IsRunning)
				{
					try
					{
						TcpClient client = Listener.AcceptTcpClient();
						ThreadPool.QueueUserWorkItem(delegate(object c)
						{
							HandleClient((TcpClient)c);
						}, client);
					}
					catch (SocketException)
					{
						break;
					}
					catch (ObjectDisposedException)
					{
						break;
					}
				}
			}
			catch (Exception ex2)
			{
				Logger.WriteDebug("【异常类型】 " + ex2.ToString());
				Logger.WriteDebug("【异常来源】 " + ex2.Message);
				Logger.WriteDebug("【错误源】 " + ex2.Source);
				Logger.WriteDebug("【堆栈信息】 " + ex2.StackTrace);
				Logger.Say("Please check if the Port '" + Port + "' is not in use.");
			}
		}).Start();
	}

	private static void HandleClient(TcpClient client)
	{
		using (client)
		{
			try
			{
				using NetworkStream stream = client.GetStream();
				HttpRequest request = ReadRequest(stream);
				if (request == null)
				{
					return;
				}

				if (request.Method == "OPTIONS")
				{
					WriteResponse(stream, 204, "text/plain; charset=utf-8", Array.Empty<byte>());
					return;
				}

				string path = request.Path;
				string queryString = "";
				int queryIndex = path.IndexOf('?');
				if (queryIndex >= 0)
				{
					queryString = path.Substring(queryIndex + 1);
					path = path.Substring(0, queryIndex);
				}

				test_value_string = path;
				string[] segments = path.Split(new[] { '/' }, StringSplitOptions.RemoveEmptyEntries);
				string remoteIp = ((IPEndPoint)client.Client.RemoteEndPoint).Address.ToString();

				if (segments.Length >= 2 && segments[0].Equals("api", StringComparison.OrdinalIgnoreCase))
				{
					try { HandleApi(stream, request, segments, remoteIp, queryString); }
					catch (Exception ex)
					{
						Logger.WriteError("WebAPI persistence request failed: " + ex.Message);
						WriteJson(stream, 503, new JObject { { "error", "server_error" } });
					}
					return;
				}

				WriteResponse(stream, 200, "text/html; charset=utf-8", GetHTML);
			}
			catch (Exception ex)
			{
				Logger.WriteDebug("WebAPI request failed: " + ex.Message);
			}
		}
	}

	private static void HandleApi(NetworkStream stream, HttpRequest request, string[] segments, string remoteIp, string queryString)
	{
		string route = segments[1].ToLowerInvariant();
		if (route == "register" && request.Method == "POST")
		{
			JObject body = _auth.HandleRegister(request.Body, remoteIp, out int status);
			WriteJson(stream, status, body);
			return;
		}
		if (route == "login" && request.Method == "POST")
		{
			JObject body = _auth.HandleLogin(request.Body, remoteIp, out int status);
			WriteJson(stream, status, body);
			return;
		}
		if (route == "players" && request.Method == "GET")
		{
			Dictionary<string, string> query = ParseQueryString(queryString);
			WriteResponse(stream, 200, "application/json; charset=utf-8", BuildPlayersJson(query));
			return;
		}
		if (route == "player")
		{
			if (segments.Length < 3 || !long.TryParse(segments[2], out long playerId) || !GameStateStore.Exists($"Saves/pp/{playerId}.json"))
			{
				WriteJson(stream, 404, new JObject { { "error", "not_found" } });
				return;
			}
			JObject shaped;
			try
			{
				JObject raw = JObject.Parse(GameStateStore.ReadAllText($"Saves/pp/{playerId}.json"));
				shaped = ProjectPlayer(playerId, raw);
				shaped["stats"] = new JObject
				{
					{ "hqLevel", raw.Value<int?>("HQLevel") ?? 0 },
					{ "exp", raw.Value<int?>("Exp") ?? 0 },
					{ "victoryPoint", raw.Value<int?>("VictoryPoint") ?? 0 },
					{ "accountBanned", raw.Value<bool?>("AccountBanned") ?? false },
					{ "accountBanReason", raw.Value<string>("AccountBanReason") ?? "" },
					{ "isAdmin", raw.Value<bool?>("IsAdmin") ?? false },
				};
			}
			catch (Exception ex)
			{
				Logger.WriteDebug($"WebAPI: failed to read player {playerId}: {ex.Message}");
				WriteJson(stream, 500, new JObject { { "error", "server_error" } });
				return;
			}
			WriteResponse(stream, 200, "application/json; charset=utf-8", shaped.ToString(Formatting.None));
			return;
		}
		if (route == "alliances" && request.Method == "GET")
		{
			if (segments.Length >= 3 && long.TryParse(segments[2], out long allianceId))
			{
				Alliance alliance = AllianceManager.Get(allianceId);
				if (alliance == null)
				{
					WriteJson(stream, 404, new JObject { { "error", "not_found" } });
					return;
				}
				alliance.RefreshMemberStats();
				WriteResponse(stream, 200, "application/json; charset=utf-8", ProjectAllianceDetail(alliance).ToString(Formatting.None));
				return;
			}
			Dictionary<string, string> query = ParseQueryString(queryString);
			WriteResponse(stream, 200, "application/json; charset=utf-8", BuildAlliancesJson(query));
			return;
		}

		if (route == "sabotage" && request.Method == "GET")
		{
			Dictionary<string, string> query = ParseQueryString(queryString);
			if (!query.TryGetValue("player", out string playerText) || !long.TryParse(playerText, out long sabotagePlayerId))
			{
				WriteJson(stream, 400, new JObject { { "error", "player query parameter required (e.g. ?player=100026)" } });
				return;
			}
			int sabotageBase = ParseIntOrDefault(query, "base", 0);
			bool sabotageHeal = ParseIntOrDefault(query, "heal", 0) != 0;
			// Server-side sabotage cheat: push the full success sequence to an
			// online client's socket without the client pressing the button.
			// Trigger it from the PC while the phone is VIEWING the coop base -
			// the effect command's tile must match the viewed level or the
			// client drops it silently. heal=1 re-arms a drained base first
			// (State 2 bases answer NothingLeft otherwise).
			Device sabotageDevice = ResourcesManager.m_vClients.Values.FirstOrDefault(d => d.Player != null && d.Player.Avatar != null && d.Player.Avatar.UserID == sabotagePlayerId);
			if (sabotageDevice == null)
			{
				WriteJson(stream, 404, new JObject { { "error", "player not online" } });
				return;
			}
			string sabotageOutcome = CoopSabotagePush.CheatSabotage(sabotageDevice, sabotageBase, sabotageHeal);
			WriteJson(stream, 200, new JObject
			{
				{ "player", sabotagePlayerId.ToString() },
				{ "base", sabotageBase.ToString() },
				{ "heal", sabotageHeal },
				{ "result", sabotageOutcome }
			});
			return;
		}

		// User search (branch feat/user-search): scan the ranking pool by name
		// and store the matches for THIS searcher — the next 14404 they send is
		// hijacked (AskForAvatarLocalRankingListMessage) to render them on the
		// High-Scores Local tab with a working Visit. player= keys the store to
		// the searcher's own id (the Java dialog reads it from boomsm_login).
		if (route == "usersearch" && request.Method == "GET")
		{
			Dictionary<string, string> query = ParseQueryString(queryString);
			if (!query.TryGetValue("q", out string searchQuery) || string.IsNullOrWhiteSpace(searchQuery))
			{
				WriteJson(stream, 400, new JObject { { "error", "q query parameter required (e.g. ?player=103207&q=omm)" } });
				return;
			}
			long searcherId = 0;
			if (query.TryGetValue("player", out string searcherText))
			{
				long.TryParse(searcherText, out searcherId);
			}
			List<AvatarRankingEntryData> matches = RankingListManager.SearchByName(searchQuery, UserSearchStore.MaxResults);
			UserSearchStore.Store(searcherId, matches.Select(m => m.PlayerID).ToList());
			Logger.Write($"[UserSearch] api: '{searchQuery.Trim()}' by player {searcherId} -> {matches.Count} matches " +
				$"(stored; their next 14404 serves them for {UserSearchStore.TtlSeconds}s).");
			JArray rows = new JArray();
			foreach (AvatarRankingEntryData match in matches)
			{
				rows.Add(new JObject
				{
					{ "userId", match.PlayerID },
					{ "name", match.PlayerName },
					{ "level", match.Level },
					{ "vp", match.Score },
					{ "alliance", match.AllianceName ?? "" }
				});
			}
			WriteJson(stream, 200, new JObject
			{
				{ "query", searchQuery.Trim() },
				{ "count", matches.Count },
				{ "hint", "open High Scores -> Local tab within 5 minutes to see these rows (Visit works)" },
				{ "matches", rows }
			});
			return;
		}

		WriteResponse(stream, 200, "application/json; charset=utf-8", GetjsonAPI);
	}

	private static Dictionary<string, string> ParseQueryString(string query)
	{
		Dictionary<string, string> result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
		if (string.IsNullOrEmpty(query))
		{
			return result;
		}
		foreach (string pair in query.Split('&'))
		{
			if (string.IsNullOrEmpty(pair))
			{
				continue;
			}
			int eq = pair.IndexOf('=');
			string key = eq >= 0 ? pair.Substring(0, eq) : pair;
			string value = eq >= 0 ? Uri.UnescapeDataString(pair.Substring(eq + 1)) : "";
			result[key] = value;
		}
		return result;
	}

	private static int ParseIntOrDefault(Dictionary<string, string> query, string key, int fallback)
	{
		return query.TryGetValue(key, out string value) && int.TryParse(value, out int parsed) ? parsed : fallback;
	}

	private static JObject ProjectPlayer(long id, JObject raw)
	{
		Alliance alliance = AllianceManager.FindByMember(id);
		bool online = ResourcesManager.m_vInMemoryLevels.ContainsKey(id);
		DateTime? lastLogin = _auth?.GetLastLoginById(id);
		return new JObject
		{
			{ "id", id.ToString() },
			{ "username", raw.Value<string>("PlayerName") ?? "" },
			{ "level", raw.Value<int?>("Level") ?? 1 },
			{ "clan", alliance?.AllianceName ?? "" },
			{ "onlineStatus", online ? "online" : "offline" },
			{ "lastLogin", lastLogin.HasValue ? lastLogin.Value.ToString("o") : null },
		};
	}

	private static string BuildPlayersJson(Dictionary<string, string> query)
	{
		int page = Math.Max(1, ParseIntOrDefault(query, "page", 1));
		int pageSize = Math.Min(200, Math.Max(1, ParseIntOrDefault(query, "pageSize", 50)));
		JArray result = new JArray();
		string dir = "Saves/pp";
		IEnumerable<long> ids = GameStateStore.GetPlayerIds()
			.OrderBy(id => id)
			.Skip((page - 1) * pageSize)
			.Take(pageSize);

		foreach (long id in ids)
		{
			try
			{
				JObject raw = JObject.Parse(GameStateStore.ReadAllText($"{dir}/{id}.json"));
				result.Add(ProjectPlayer(id, raw));
			}
			catch (Exception ex) when (ex is JsonException || ex is FileNotFoundException)
			{
				Logger.WriteDebug($"WebAPI: failed to read player {id}: {ex.Message}");
			}
		}
		return result.ToString(Formatting.None);
	}

	private static JObject ProjectAlliance(Alliance alliance)
	{
		List<AllianceMember> members = alliance.Members;
		int level = members.Count > 0 ? (int)Math.Round(members.Average(m => (double)m.Level)) : 1;
		return new JObject
		{
			{ "id", alliance.AllianceId.ToString() },
			{ "name", alliance.AllianceName },
			{ "level", level },
			{ "memberCount", alliance.NumberOfMembers },
			{ "leader", alliance.Leader?.Name ?? "" },
			{ "status", alliance.AllianceType == 0 ? "active" : "closed" },
		};
	}

	private static JObject ProjectAllianceDetail(Alliance alliance)
	{
		JObject shaped = ProjectAlliance(alliance);
		shaped["description"] = alliance.AllianceDescription;
		shaped["members"] = new JArray(alliance.Members.Select(m => new JObject
		{
			{ "id", m.AvatarId.ToString() },
			{ "username", m.Name },
			{ "level", m.Level },
		}));
		shaped["territories"] = new JArray();
		return shaped;
	}

	private static string BuildAlliancesJson(Dictionary<string, string> query)
	{
		int page = Math.Max(1, ParseIntOrDefault(query, "page", 1));
		int pageSize = Math.Min(200, Math.Max(1, ParseIntOrDefault(query, "pageSize", 50)));
		List<Alliance> all = AllianceManager.All();
		foreach (Alliance alliance in all)
		{
			alliance.RefreshMemberStats();
		}
		JArray result = new JArray(all.OrderBy(a => a.AllianceId)
			.Skip((page - 1) * pageSize)
			.Take(pageSize)
			.Select(ProjectAlliance));
		return result.ToString(Formatting.None);
	}

	private static HttpRequest ReadRequest(NetworkStream stream)
	{
		byte[] buffer = new byte[8192];
		using MemoryStream ms = new MemoryStream();
		int headerEnd = -1;
		int contentLength = 0;

		while (ms.Length < 1024 * 1024)
		{
			int read = stream.Read(buffer, 0, buffer.Length);
			if (read <= 0)
			{
				return null;
			}
			ms.Write(buffer, 0, read);

			byte[] data = ms.ToArray();
			headerEnd = FindHeaderEnd(data);
			if (headerEnd < 0)
			{
				continue;
			}

			string headerText = Encoding.ASCII.GetString(data, 0, headerEnd);
			contentLength = ParseContentLength(headerText);
			if (data.Length >= headerEnd + 4 + contentLength)
			{
				break;
			}
		}

		if (headerEnd < 0)
		{
			return null;
		}

		byte[] requestBytes = ms.ToArray();
		string headers = Encoding.ASCII.GetString(requestBytes, 0, headerEnd);
		string firstLine = headers.Split(new[] { "\r\n" }, StringSplitOptions.None)[0];
		string[] parts = firstLine.Split(' ');
		if (parts.Length < 2)
		{
			return null;
		}

		string body = contentLength > 0
			? Encoding.UTF8.GetString(requestBytes, headerEnd + 4, contentLength)
			: "";

		return new HttpRequest
		{
			Method = parts[0].ToUpperInvariant(),
			Path = parts[1],
			Body = body
		};
	}

	private static int FindHeaderEnd(byte[] data)
	{
		for (int i = 0; i <= data.Length - 4; i++)
		{
			if (data[i] == '\r' && data[i + 1] == '\n' && data[i + 2] == '\r' && data[i + 3] == '\n')
			{
				return i;
			}
		}
		return -1;
	}

	private static int ParseContentLength(string headers)
	{
		foreach (string line in headers.Split(new[] { "\r\n" }, StringSplitOptions.None))
		{
			int colon = line.IndexOf(':');
			if (colon <= 0)
			{
				continue;
			}
			string name = line.Substring(0, colon).Trim();
			if (!name.Equals("Content-Length", StringComparison.OrdinalIgnoreCase))
			{
				continue;
			}
			if (int.TryParse(line.Substring(colon + 1).Trim(), out int length))
			{
				return Math.Max(0, length);
			}
		}
		return 0;
	}

	private static void WriteJson(NetworkStream stream, int status, JObject body)
	{
		WriteResponse(stream, status, "application/json; charset=utf-8", body.ToString(Formatting.None));
	}

	private static void WriteResponse(NetworkStream stream, int status, string contentType, string body)
	{
		WriteResponse(stream, status, contentType, Encoding.UTF8.GetBytes(body));
	}

	private static void WriteResponse(NetworkStream stream, int status, string contentType, byte[] body)
	{
		string statusText = status == 200 ? "OK" : status == 204 ? "No Content" : "Error";
		string headers = "HTTP/1.1 " + status + " " + statusText + "\r\n"
			+ "Content-Type: " + contentType + "\r\n"
			+ "Content-Length: " + body.Length + "\r\n"
			+ "Access-Control-Allow-Origin: *\r\n"
			+ "Access-Control-Allow-Methods: GET, POST, PUT, DELETE, OPTIONS\r\n"
			+ "Access-Control-Allow-Headers: Content-Type\r\n"
			+ "Connection: close\r\n\r\n";
		byte[] headerBytes = Encoding.ASCII.GetBytes(headers);
		stream.Write(headerBytes, 0, headerBytes.Length);
		stream.Write(body, 0, body.Length);
	}

	public static void Stop()
	{
		IsRunning = false;
		Listener?.Stop();
	}

	private sealed class HttpRequest
	{
		public string Method { get; set; }

		public string Path { get; set; }

		public string Body { get; set; }
	}
}
