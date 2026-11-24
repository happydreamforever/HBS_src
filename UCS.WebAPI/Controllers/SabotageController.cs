using System.Linq;
using Microsoft.AspNetCore.Mvc;
using Newtonsoft.Json.Linq;
using UCS.Core;
using UCS.Packets;
using UCS.Packets.Messages.Server;

namespace UCS.WebAPI.Controllers;

[Route("api")]
public sealed class SabotageController : ApiControllerBase
{
	// Server-side sabotage cheat: push the full success sequence to an online
	// client's socket without the client pressing the button. Trigger it from the
	// PC while the phone is VIEWING the coop base - the effect command's tile must
	// match the viewed level or the client drops it silently. heal=1 re-arms a
	// drained base first (State 2 bases answer NothingLeft otherwise).
	[HttpGet("sabotage")]
	public IActionResult Push()
	{
		if (!long.TryParse(Request.Query["player"].LastOrDefault(), out long playerId))
		{
			return Error(400, "player query parameter required (e.g. ?player=100026)");
		}
		int baseIndex = QueryInt("base", 0);
		bool heal = QueryInt("heal", 0) != 0;
		Device device = ResourcesManager.m_vClients.Values.FirstOrDefault(d => d.Player != null && d.Player.Avatar != null && d.Player.Avatar.UserID == playerId);
		if (device == null)
		{
			return Error(404, "player not online");
		}
		string outcome = CoopSabotagePush.CheatSabotage(device, baseIndex, heal);
		return Json(200, new JObject
		{
			{ "player", playerId.ToString() },
			{ "base", baseIndex.ToString() },
			{ "heal", heal },
			{ "result", outcome }
		});
	}
}
