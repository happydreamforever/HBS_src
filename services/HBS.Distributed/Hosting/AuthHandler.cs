using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using HBS.Distributed.Contracts;

namespace HBS.Distributed.Hosting;

// Pure credential handler: transaction runner owns persistence. Login tokens are
// added by the host after commit so a retry never returns a previously expired token.
public sealed class AuthHandler
{
    public Transition Handle(CommandEnvelope command, JsonObject state, DateTimeOffset now)
    {
        if (command.Type is not ("auth.register" or "auth.login")) return new() { State = state, Result = CommandResult.Reject("unsupported_command") };
        if (command.Payload?["username"] is not JsonValue usernameValue || !usernameValue.TryGetValue<string>(out string? suppliedUsername)
            || command.Payload["password"] is not JsonValue passwordValue || !passwordValue.TryGetValue<string>(out string? password)
            || suppliedUsername is null || password is null)
            return new() { State = state, Result = CommandResult.Reject("invalid_credentials_format") };
        string username = suppliedUsername.ToLowerInvariant();
        if (!Regex.IsMatch(username, "^[a-z0-9_.-]{3,32}$") || password.Length is < 8 or > 128 || command.EntityId != username)
            return new() { State = state, Result = CommandResult.Reject("invalid_credentials_format") };
        var outgoing = new List<OutboundMessage>();
        if (command.Type == "auth.register")
        {
            if (state.ContainsKey("passwordHash")) return new() { State = state, Result = CommandResult.Reject("username_taken") };
            byte[] salt = RandomNumberGenerator.GetBytes(32);
            byte[] hash = Rfc2898DeriveBytes.Pbkdf2(password, salt, 210000, HashAlgorithmName.SHA256, 32);
            long player = BinaryPrimitives.ReadInt64BigEndian(SHA256.HashData(Encoding.UTF8.GetBytes(username))) & long.MaxValue;
            if (player == 0) player = 1;
            state["playerId"] = player.ToString(System.Globalization.CultureInfo.InvariantCulture);
            state["username"] = username;
            state["passwordSalt"] = Convert.ToBase64String(salt);
            state["passwordHash"] = Convert.ToBase64String(hash);
            state["registeredAt"] = now.ToString("O");
            outgoing.Add(new OutboundMessage { Id = "provision:" + username, Kind = "command", Service = "player", EntityId = state["playerId"]!.GetValue<string>(), Type = "player.create", Payload = new JsonObject { ["name"] = username } });
        }
        else
        {
            bool match = false;
            if (state["passwordHash"] is JsonValue saved)
            {
                byte[] hash = Rfc2898DeriveBytes.Pbkdf2(password, Convert.FromBase64String(state["passwordSalt"]!.GetValue<string>()), 210000, HashAlgorithmName.SHA256, 32);
                match = CryptographicOperations.FixedTimeEquals(hash, Convert.FromBase64String(saved.GetValue<string>()));
            }
            else
            {
                // Equalize the expensive part of failed login without storing an account.
                _ = Rfc2898DeriveBytes.Pbkdf2(password, new byte[32], 210000, HashAlgorithmName.SHA256, 32);
            }
            if (!match) return new() { State = state, Result = CommandResult.Reject("invalid_credentials") };
        }
        return new() { State = state, Result = CommandResult.Ok(new JsonObject { ["playerId"] = state["playerId"]!.GetValue<string>(), ["username"] = username }), Outbox = outgoing };
    }
}
