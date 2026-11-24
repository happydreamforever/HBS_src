using Microsoft.AspNetCore.Mvc;

namespace UCS.WebAPI.Controllers;

[Route("api")]
public sealed class AlliancesController : ApiControllerBase
{
	private readonly ApiQueries _queries;

	public AlliancesController(ApiQueries queries) { _queries = queries; }

	// /api/alliances lists; /api/alliances/{numeric id} returns one. A
	// non-numeric id has always fallen back to the list.
	[HttpGet("alliances/{id?}")]
	public IActionResult Get(string id)
	{
		if (long.TryParse(id, out long allianceId))
		{
			string detail = _queries.BuildAllianceJson(allianceId);
			return detail == null ? Error(404, "not_found") : JsonText(200, detail);
		}
		var (page, pageSize) = Paging();
		return JsonText(200, _queries.BuildAlliancesJson(page, pageSize));
	}
}
