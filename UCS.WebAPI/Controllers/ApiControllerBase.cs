using System.Linq;
using System.Net;
using Microsoft.AspNetCore.Mvc;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace UCS.WebAPI.Controllers;

// The WebAPI composes its JSON by hand (JObject projections) so the field
// names and error bodies stay byte-for-byte what existing clients parse; the
// controllers only route, read input and pick the status code.
public abstract class ApiControllerBase : ControllerBase
{
	private const string JsonContentType = "application/json; charset=utf-8";

	protected IActionResult JsonText(int status, string json) =>
		new ContentResult { StatusCode = status, ContentType = JsonContentType, Content = json };

	protected IActionResult Json(int status, JObject body) =>
		JsonText(status, body.ToString(Formatting.None));

	protected IActionResult Error(int status, string error) =>
		Json(status, new JObject { { "error", error } });

	protected int QueryInt(string key, int fallback) =>
		int.TryParse(Request.Query[key].LastOrDefault(), out int parsed) ? parsed : fallback;

	// 1-based page and a page size capped at 200, defaulting to 50.
	protected (int Page, int PageSize) Paging() =>
		(System.Math.Max(1, QueryInt("page", 1)), System.Math.Min(200, System.Math.Max(1, QueryInt("pageSize", 50))));

	// The address the game gateway will later see for this player. The game
	// listener is IPv4 and records Device.IPAddress as a plain dotted quad, so an
	// IPv4-mapped IPv6 peer address must be unwrapped to match PendingLoginCache.
	protected string ClientKey()
	{
		IPAddress address = HttpContext.Connection.RemoteIpAddress;
		if (address == null) return "unknown";
		if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
		return address.ToString();
	}
}
