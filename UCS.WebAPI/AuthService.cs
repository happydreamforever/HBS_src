#nullable enable
using System;
using System.IO;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using UCS.Core;
using UCS.Database;
using UCS.Helpers;

namespace UCS.WebAPI;

internal sealed class AuthService
{
    private readonly AuthRepository _repo;
    private readonly RateLimiter _limiter = new(maxRequests: 10, window: TimeSpan.FromMinutes(1));
    private static readonly Regex UsernameRegex = new(@"^[A-Za-z0-9_.-]{3,32}$", RegexOptions.Compiled);

    // Retain the constructor used by existing callers; Mongo owns persistence.
    public AuthService(string connectionString) { _repo = new AuthRepository(connectionString); }
    public void HandleRegister(HttpListenerContext ctx) => Handle(ctx, true);
    public void HandleLogin(HttpListenerContext ctx) => Handle(ctx, false);
    public JObject HandleRegister(string body, string clientKey, out int statusCode) => Handle(body, clientKey, true, out statusCode);
    public JObject HandleLogin(string body, string clientKey, out int statusCode) => Handle(body, clientKey, false, out statusCode);
    public DateTime? GetLastLoginById(long playerId) => _repo.GetLastLoginById(playerId);

    private void Handle(HttpListenerContext ctx, bool register)
    {
        string body;
        try
        {
            using var reader = new StreamReader(ctx.Request.InputStream, ctx.Request.ContentEncoding ?? Encoding.UTF8);
            body = reader.ReadToEnd();
        }
        catch (Exception ex)
        {
            Logger.WriteError("auth: read body failed: " + ex.Message);
            Write(ctx, 400, new JObject { ["error"] = "bad_request" });
            return;
        }
        string clientKey = ctx.Request.RemoteEndPoint?.Address?.ToString() ?? "unknown";
        var response = Handle(body, clientKey, register, out int status);
        Write(ctx, status, response);
    }

    private JObject Handle(string body, string clientKey, bool register, out int statusCode)
    {
        if (!_limiter.Allow(string.IsNullOrEmpty(clientKey) ? "unknown" : clientKey))
        { statusCode = 429; return new JObject { ["error"] = "rate_limited" }; }
        string username, password;
        try
        {
            JObject request = JObject.Parse(body);
            username = request.Value<string>("username") ?? "";
            password = request.Value<string>("password") ?? "";
        }
        catch (JsonException)
        { statusCode = 400; return new JObject { ["error"] = "malformed_json" }; }
        if (!UsernameRegex.IsMatch(username))
        { statusCode = 400; return new JObject { ["error"] = "invalid_username" }; }
        if (password.Length < 6 || password.Length > 128)
        { statusCode = 400; return new JObject { ["error"] = "invalid_password" }; }
        try
        {
            return register ? Register(username, password, clientKey, out statusCode)
                : Login(username, password, clientKey, out statusCode);
        }
        catch (Exception ex)
        {
            // A missing Mongo server/invalid saved document is not bad credentials.
            Logger.WriteError("auth: Mongo persistence failed: " + ex.Message);
            statusCode = 503;
            return new JObject { ["error"] = "server_error" };
        }
    }

    private JObject Register(string username, string password, string clientIp, out int statusCode)
    {
        var result = _repo.Register(username, password, out var user);
        if (result == AuthRepository.RegisterResult.UsernameTaken)
        { statusCode = 409; return new JObject { ["error"] = "username_taken" }; }
        if (result != AuthRepository.RegisterResult.Ok || user == null)
        { statusCode = 503; return new JObject { ["error"] = "server_error" }; }
        EnsurePlayerSave(user.Id, user.PassToken, user.Username);
#if !HBS_NATIVE
        PendingLoginCache.Record(clientIp ?? "", user.Id, user.PassToken);
#endif
        Logger.Write($"auth: registered user '{user.Username}' as PlayerID {user.Id} (paired IP {clientIp})");
        statusCode = 200;
        return Response(user);
    }

    private JObject Login(string username, string password, string clientIp, out int statusCode)
    {
        var user = _repo.Login(username, password);
        if (user == null)
        { statusCode = 401; return new JObject { ["error"] = "invalid_credentials" }; }
        EnsurePlayerSave(user.Id, user.PassToken, user.Username);
#if !HBS_NATIVE
        PendingLoginCache.Record(clientIp ?? "", user.Id, user.PassToken);
#endif
        Logger.Write($"auth: login user '{user.Username}' PlayerID {user.Id} (paired IP {clientIp})");
        statusCode = 200;
        return Response(user);
    }

    private static JObject Response(AuthRepository.User user) => new JObject
    { ["playerId"] = user.Id, ["passToken"] = user.PassToken, ["username"] = user.Username };

    private void EnsurePlayerSave(long playerId, string passToken, string username)
    {
        // False means no document; a corrupt/incomplete existing pair must throw
        // rather than resetting a player's state to a starting home.
        if (!GameStateStore.TryReadPlayer(playerId, out _, out _))
        {
            // An imported account may be awaiting its real game-data import.
            // Only a newly registered account's explicit pending flag permits
            // recovery from a failed first save by provisioning a starting pair.
            if (!_repo.CanProvisionPlayer(playerId))
                throw new InvalidDataException("Mongo credentials exist but player state is missing; import or repair the saved player explicitly.");
            var avatar = JObject.Parse(GameStateStore.ReadAssetOrState("Gamefiles/starting_pp.json"));
            avatar["PlayerID"] = playerId;
            avatar["PlayerName"] = username;
            avatar["UserToken"] = passToken;
            avatar["RegistrationTime"] = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            string home = GameStateStore.ReadAssetOrState("Gamefiles/level/starting_home.json");
            // One Mongo document, atomic set-on-insert; a concurrent game login
            // can create it first without losing either avatar or home state.
            GameStateStore.EnsurePlayer(playerId, avatar.ToString(Formatting.None), home);
            if (!GameStateStore.TryReadPlayer(playerId, out _, out _))
                throw new InvalidDataException("Initial Mongo player creation did not produce a complete saved pair.");
        }
        // A failed initial write keeps the pending flag set. Clear it only after
        // reading a valid pair, so a later missing save can never be reset on login.
        _repo.CompletePlayerProvisioning(playerId);
    }

    private static void Write(HttpListenerContext ctx, int status, JObject body)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(body.ToString(Formatting.None));
        ctx.Response.StatusCode = status;
        ctx.Response.ContentType = "application/json; charset=utf-8";
        ctx.Response.ContentLength64 = bytes.Length;
        ctx.Response.OutputStream.Write(bytes, 0, bytes.Length);
        ctx.Response.OutputStream.Close();
    }
}
