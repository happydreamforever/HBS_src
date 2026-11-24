using System.IO;
using System.Text;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Mvc;
using Newtonsoft.Json.Linq;

namespace UCS.WebAPI.Controllers;

[Route("api")]
public sealed class AuthController : ApiControllerBase
{
	private readonly AuthService _auth;

	public AuthController(AuthService auth) { _auth = auth; }

	[HttpPost("register")]
	public Task<IActionResult> Register() => HandleAsync(register: true);

	[HttpPost("login")]
	public Task<IActionResult> Login() => HandleAsync(register: false);

	private async Task<IActionResult> HandleAsync(bool register)
	{
		string body;
		try
		{
			using StreamReader reader = new StreamReader(Request.Body, Encoding.UTF8, false, 1024, leaveOpen: true);
			body = await reader.ReadToEndAsync().ConfigureAwait(false);
		}
		catch (IOException)
		{
			// Includes Kestrel's request-too-large and aborted-body failures.
			return Error(400, "bad_request");
		}
		JObject response = register
			? _auth.HandleRegister(body, ClientKey(), out int status)
			: _auth.HandleLogin(body, ClientKey(), out status);
		return Json(status, response);
	}
}
