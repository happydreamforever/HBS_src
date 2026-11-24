using System;
using System.IO;
using System.Net;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using UCS.Core;

namespace UCS.WebAPI;

// Request pipeline of the WebAPI:
//   /api/register, /api/login          POST   Controllers/AuthController
//   /api/players                       GET    Controllers/PlayersController
//   /api/player/{id}                   any    Controllers/PlayersController
//   /api/alliances[/{id}]              GET    Controllers/AlliancesController
//   /api/sabotage?player=              GET    Controllers/SabotageController
//   any other /api/<x>[/...]                  statistics JSON
//   everything else                           statistics HTML page
public sealed class ApiStartup
{
	public void ConfigureServices(IServiceCollection services)
	{
		services.AddSingleton<StatisticsService>();
		services.AddSingleton<ApiQueries>();
		services.AddControllers();
	}

	public void Configure(IApplicationBuilder app)
	{
		app.UseMiddleware<ApiPipelineMiddleware>();
		app.UseRouting();
		app.UseEndpoints(endpoints =>
		{
			endpoints.MapControllers();
			// Lowest-priority catch-all, deliberately without the "nonfile"
			// constraint of MapFallback(handler): /favicon.ico and other dotted
			// paths have always received the statistics page too.
			endpoints.MapFallback("{**path}", context =>
			{
				string html = context.RequestServices.GetRequiredService<StatisticsService>().BuildHtml();
				return WriteAsync(context.Response, 200, "text/html; charset=utf-8", html);
			});
		});
	}

	internal static Task WriteAsync(HttpResponse response, int status, string contentType, string body)
	{
		response.StatusCode = status;
		response.ContentType = contentType;
		return response.WriteAsync(body);
	}
}

// Cross-cutting behavior every WebAPI response had before the move to Kestrel:
// open CORS headers, a bodiless 204 for any OPTIONS request, the "last request
// path" shown on the statistics page, and a JSON 503 when a handler fails.
internal sealed class ApiPipelineMiddleware
{
	private readonly RequestDelegate _next;

	public ApiPipelineMiddleware(RequestDelegate next) { _next = next; }

	public async Task InvokeAsync(HttpContext context, StatisticsService statistics)
	{
		HttpResponse response = context.Response;
		AddCorsHeaders(response);
		if (HttpMethods.IsOptions(context.Request.Method))
		{
			response.StatusCode = StatusCodes.Status204NoContent;
			response.ContentType = "text/plain; charset=utf-8";
			return;
		}

		string rawTarget = context.Features.Get<IHttpRequestFeature>()?.RawTarget ?? context.Request.Path.Value;
		int query = rawTarget.IndexOf('?');
		statistics.RecordRequest(query >= 0 ? rawTarget.Substring(0, query) : rawTarget);

		try
		{
			await _next(context).ConfigureAwait(false);
		}
		catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
		{
			// Client went away mid-request.
		}
		catch (Exception ex)
		{
			bool api = context.Request.Path.StartsWithSegments("/api") && context.Request.Path.Value.Trim('/').IndexOf('/') > 0;
			if (api) Logger.WriteError("WebAPI persistence request failed: " + ex.Message);
			else Logger.WriteDebug("WebAPI request failed: " + ex.Message);
			if (response.HasStarted) throw;
			response.Clear();
			AddCorsHeaders(response);
			if (api)
			{
				await ApiStartup.WriteAsync(response, 503, "application/json; charset=utf-8",
					new JObject { { "error", "server_error" } }.ToString(Formatting.None)).ConfigureAwait(false);
			}
			else
			{
				response.StatusCode = 500;
			}
		}
	}

	private static void AddCorsHeaders(HttpResponse response)
	{
		response.Headers["Access-Control-Allow-Origin"] = "*";
		response.Headers["Access-Control-Allow-Methods"] = "GET, POST, PUT, DELETE, OPTIONS";
		response.Headers["Access-Control-Allow-Headers"] = "Content-Type";
	}
}

// Optional patch file server: serves the deployment's working directory as
// downloads, with a directory listing. Dot-files and hidden/system files are
// never served (PhysicalFileProvider's default exclusion filter).
public sealed class PatchStartup
{
	public void ConfigureServices(IServiceCollection services)
	{
		services.AddDirectoryBrowser();
	}

	public void Configure(IApplicationBuilder app)
	{
		var files = new PhysicalFileProvider(Directory.GetCurrentDirectory());
		app.UseStaticFiles(new StaticFileOptions
		{
			FileProvider = files,
			ServeUnknownFileTypes = true,
			DefaultContentType = "application/octet-stream",
			OnPrepareResponse = context =>
				context.Context.Response.Headers["Content-Disposition"] = "attachment; filename=" + context.File.Name
		});
		app.UseDirectoryBrowser(new DirectoryBrowserOptions { FileProvider = files });
	}
}
