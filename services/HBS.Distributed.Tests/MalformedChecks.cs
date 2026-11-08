using System.Text.Json.Nodes;
using HBS.Distributed.Contracts;
using HBS.Distributed.Hosting;
using HBS.Distributed.Projections;

namespace HBS.Distributed.Tests;

public static class MalformedChecks
{
    public static async Task RunAsync(string mongo, string database)
    {
        var auth = new AuthHandler();
        var command = new CommandEnvelope { Service = "auth", EntityId = "alice", Type = "auth.register", OperationId = "bad-password",
            Payload = new JsonObject { ["username"] = "alice", ["password"] = 123 } };
        if (auth.Handle(command, new(), DateTimeOffset.UtcNow).Result.Code != "invalid_credentials_format")
            throw new Exception("Malformed password must reject instead of poisoning the auth stream");
        var rankings = new RankingProjection(mongo, database);
        var invalid = await rankings.QueryAsync(new CommandEnvelope { Type = "rankings.get", Payload = new() { ["limit"] = "wrong" } }, CancellationToken.None);
        if (invalid.Code != "invalid_limit") throw new Exception("Malformed ranking limit must not crash a consumer");
        invalid = await rankings.QueryAsync(new CommandEnvelope { Type = "rankings.get", Payload = new() { ["allianceId"] = 123 } }, CancellationToken.None);
        if (invalid.Code != "invalid_alliance_id") throw new Exception("Malformed alliance filter must not crash a consumer");
        string secret = "integration-auth-transport-secret-at-least32";
        var credentials = command with { OperationId = "sealed-password", Payload = new JsonObject { ["username"] = "alice", ["password"] = "secret-password-never-in-redis" } };
        var sealedCommand = AuthPayloadCipher.Seal(credentials, secret);
        if (WireJson.Serialize(sealedCommand).Contains("secret-password-never-in-redis", StringComparison.Ordinal))
            throw new Exception("Broker command must not retain plaintext credentials");
        if (AuthPayloadCipher.Open(sealedCommand, secret).Payload["password"]!.GetValue<string>() != "secret-password-never-in-redis")
            throw new Exception("Authentication payload must round-trip");
        try { AuthPayloadCipher.Open(sealedCommand with { OperationId = "different" }, secret); throw new Exception("Expected authentication context binding"); }
        catch (System.Security.Cryptography.CryptographicException) { }
        Console.WriteLine("Malformed and credential transport checks: 6");
    }
}
