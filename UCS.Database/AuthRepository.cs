#nullable enable
using System;
using Newtonsoft.Json.Linq;

namespace UCS.Database;

// Preserve the caller API while credentials use only the shared Mongo database.
internal sealed class AuthRepository
{
    private readonly AuthMongoRepository _mongo = new AuthMongoRepository(null);
    public AuthRepository(string connectionString) { }

    public sealed class User
    {
        public User(long id, string username, string passToken, bool provisioningPending)
        { Id = id; Username = username; PassToken = passToken; ProvisioningPending = provisioningPending; }
        public long Id { get; }
        public string Username { get; }
        public string PassToken { get; }
        public bool ProvisioningPending { get; }
    }
    public enum RegisterResult { Ok, UsernameTaken, Failure }
    public RegisterResult Register(string username, string password, out User? user)
    {
        var result = _mongo.Register(username, password, out var created);
        user = created == null ? null : new User(created.Id, created.Username, created.PassToken, created.ProvisioningPending);
        return (RegisterResult)result;
    }
    // Null means wrong credentials. Storage failures propagate to HTTP handling.
    public User? Login(string username, string password)
    {
        var found = _mongo.Login(username, password);
        return found == null ? null : new User(found.Id, found.Username, found.PassToken, found.ProvisioningPending);
    }
    public bool VerifyToken(long playerId, string passToken) => _mongo.VerifyToken(playerId, passToken);
    public DateTime? GetLastLoginById(long playerId) => _mongo.GetLastLoginById(playerId);
    public bool CanProvisionPlayer(long playerId) => _mongo.CanProvisionPlayer(playerId);
    public void CompletePlayerProvisioning(long playerId) => _mongo.CompletePlayerProvisioning(playerId);
    // Explicit migration; runtime auth never opens SQL or JSON credential files.
    public int ImportCredentialsJson(JArray users) => _mongo.ImportCredentialsJson(users);
    public JArray ExportCredentialsJson() => _mongo.ExportCredentialsJson();
}
