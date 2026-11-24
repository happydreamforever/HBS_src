using System;
using Microsoft.AspNetCore.Mvc;
using UCS.Core;

namespace UCS.WebAPI.Controllers;

[Route("api")]
public sealed class PlayersController : ApiControllerBase
{
	private readonly ApiQueries _queries;

	public PlayersController(ApiQueries queries) { _queries = queries; }

	[HttpGet("players")]
	public IActionResult List()
	{
		var (page, pageSize) = Paging();
		return JsonText(200, _queries.BuildPlayersJson(page, pageSize));
	}

	// Any HTTP method, as before; the id is optional so a bare /api/player is a 404 body too.
	[Route("player/{id?}")]
	public IActionResult Get(string id)
	{
		if (!long.TryParse(id, out long playerId))
		{
			return Error(404, "not_found");
		}
		string json;
		try
		{
			json = _queries.BuildPlayerJson(playerId);
		}
		catch (Exception ex)
		{
			Logger.WriteDebug($"WebAPI: failed to read player {playerId}: {ex.Message}");
			return Error(500, "server_error");
		}
		return json == null ? Error(404, "not_found") : JsonText(200, json);
	}
}
