using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using UCS.Core;
using UCS.Database;
using UCS.Logic.Clan;

namespace UCS.WebAPI;

// Read-side projections behind GET /api/players, /api/player/{id} and
// /api/alliances: the shapes the web front end consumes.
public sealed class ApiQueries
{
	private readonly AuthService _auth;

	public ApiQueries(AuthService auth) { _auth = auth; }

	public string BuildPlayersJson(int page, int pageSize)
	{
		JArray result = new JArray();
		const string dir = "Saves/pp";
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

	// Null when the player does not exist; throws when the stored document cannot be read.
	public string BuildPlayerJson(long playerId)
	{
		string path = $"Saves/pp/{playerId}.json";
		if (!GameStateStore.Exists(path)) return null;
		JObject raw = JObject.Parse(GameStateStore.ReadAllText(path));
		JObject shaped = ProjectPlayer(playerId, raw);
		shaped["stats"] = new JObject
		{
			{ "hqLevel", raw.Value<int?>("HQLevel") ?? 0 },
			{ "exp", raw.Value<int?>("Exp") ?? 0 },
			{ "victoryPoint", raw.Value<int?>("VictoryPoint") ?? 0 },
			{ "accountBanned", raw.Value<bool?>("AccountBanned") ?? false },
			{ "accountBanReason", raw.Value<string>("AccountBanReason") ?? "" },
			{ "isAdmin", raw.Value<bool?>("IsAdmin") ?? false },
		};
		return shaped.ToString(Formatting.None);
	}

	public string BuildAlliancesJson(int page, int pageSize)
	{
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

	// Null when the alliance does not exist.
	public string BuildAllianceJson(long allianceId)
	{
		Alliance alliance = AllianceManager.Get(allianceId);
		if (alliance == null) return null;
		alliance.RefreshMemberStats();
		return ProjectAllianceDetail(alliance).ToString(Formatting.None);
	}

	private JObject ProjectPlayer(long id, JObject raw)
	{
		Alliance alliance = AllianceManager.FindByMember(id);
		bool online = ResourcesManager.m_vInMemoryLevels.ContainsKey(id);
		DateTime? lastLogin = _auth.GetLastLoginById(id);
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
}
