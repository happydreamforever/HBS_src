using Microsoft.AspNetCore.Mvc;

namespace UCS.WebAPI.Controllers;

public sealed class StatisticsController : ApiControllerBase
{
	private readonly StatisticsService _statistics;

	public StatisticsController(StatisticsService statistics) { _statistics = statistics; }

	// Any /api/<name>[/...] that no other route claims, with any method (for
	// example GET /api/register), answers with the server statistics. A bare
	// /api is not here: it has always been the HTML page.
	[Route("api/{name}/{**rest}")]
	public IActionResult Index() => JsonText(200, _statistics.BuildJson());
}
