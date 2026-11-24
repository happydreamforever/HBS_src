using System;
using System.IO;
using System.Net;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using UCS.Core;

namespace UCS.WebAPI;

// The server statistics page (WebAPI/HTML/Statistics.html) and the JSON the
// catch-all /api/<anything> route returns.
public sealed class StatisticsService
{
	private volatile string _lastRequestPath;

	// Shown on the page as the "test value": the path of the previous request.
	internal void RecordRequest(string path) { _lastRequestPath = path; }

	public string BuildHtml()
	{
		try
		{
			return ReadTemplate()
				.Replace("%ONLINEPLAYERS%", ResourcesManager.GetOnlinePlayerCount().ToString())
				.Replace("%INMEMORYPLAYERS%", ResourcesManager.m_vInMemoryLevels.Count.ToString())
				.Replace("%INMEMORYALLIANCES%", null)
				.Replace("%TOTALCONNECTIONS%", ResourcesManager.GetConnectedClients().Count.ToString())
				// The path is request-controlled and is rendered for the next visitor.
				.Replace("%TEST_VALUE_STRING%", WebUtility.HtmlEncode(_lastRequestPath));
		}
		catch (Exception)
		{
			return "The server encountered an internal error or misconfiguration and was unable to complete your request. (500)";
		}
	}

	public string BuildJson()
	{
		JObject value = new JObject
		{
			{ "test_value_string", _lastRequestPath },
			{ "online_players", ResourcesManager.GetOnlinePlayerCount().ToString() },
			{ "in_mem_players", ResourcesManager.m_vInMemoryLevels.Count.ToString() },
			{ "connected_sockets", ResourcesManager.GetConnectedClients().Count.ToString() },
			{ "all_players", ObjectManager.MaxPlayerID },
			{ "all_clans", ObjectManager.MaxAllianceID }
		};
		return JsonConvert.SerializeObject(value, Formatting.Indented);
	}

	private static string ReadTemplate()
	{
		try
		{
			using StreamReader reader = new StreamReader("WebAPI/HTML/Statistics.html");
			return reader.ReadToEnd();
		}
		catch (Exception)
		{
			return "File not Found";
		}
	}
}
