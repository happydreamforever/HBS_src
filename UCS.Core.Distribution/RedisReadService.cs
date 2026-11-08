using System;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using StackExchange.Redis;
using UCS.Helpers;

namespace UCS.Core.Distribution;

// At-least-once transport for READ-ONLY services. A failed owner may finish
// computing, but cannot publish a response or remove another owner's work.
// Mutating game commands require Mongo fencing and transactional deduplication.
internal sealed class RedisReadService : IDisposable
{
    private readonly ConnectionMultiplexer connection;
    private readonly IDatabase db;
    private readonly string prefix;
    private readonly int capacity;
    private readonly int timeoutMs;
    private const int LeaseMs = 15000;
    private const string Enqueue = @"
if redis.call('XLEN',KEYS[1]) >= tonumber(ARGV[1]) then return 0 end
redis.call('XADD',KEYS[1],'*','id',ARGV[2],'body',ARGV[3],'deadline',ARGV[4])
return 1";
    private const string Complete = @"
if redis.call('GET',KEYS[2]) ~= ARGV[1] then return 0 end
redis.call('SET',KEYS[3],ARGV[3],'PX',ARGV[4])
redis.call('XDEL',KEYS[1],ARGV[2])
return 1";
    private const string Renew = @"
if redis.call('GET',KEYS[1]) ~= ARGV[1] then return 0 end
return redis.call('PEXPIRE',KEYS[1],ARGV[2])";
    private const string Release = @"
if redis.call('GET',KEYS[1]) == ARGV[1] then return redis.call('DEL',KEYS[1]) end
return 0";

    internal RedisReadService(string configuration, string serviceNamespace, int queueCapacity = 1024, int requestTimeoutMs = 3000)
    {
        if (string.IsNullOrWhiteSpace(serviceNamespace) || !System.Text.RegularExpressions.Regex.IsMatch(serviceNamespace, "^[a-zA-Z0-9_-]+$"))
            throw new ArgumentException("Redis service namespace must contain letters, numbers, underscores or hyphens.");
        if (queueCapacity < 1 || requestTimeoutMs < 100 || requestTimeoutMs > 60000) throw new ArgumentOutOfRangeException();
        capacity = queueCapacity;
        timeoutMs = requestTimeoutMs;
        // Hash tag keeps all Lua keys in one Redis Cluster slot.
        prefix = "hbs:{" + serviceNamespace + "}:";
        connection = ConnectionMultiplexer.Connect(configuration);
        db = connection.GetDatabase();
        db.Ping();
    }

    internal static RedisReadService FromConfig() => new RedisReadService(
        Utils.ParseConfigString("RedisCommunication", "127.0.0.1:6379,abortConnect=true"),
        Utils.ParseConfigString("RedisServiceNamespace", "hbs"),
        int.Parse(Utils.ParseConfigString("RedisQueueCapacity", "1024")),
        int.Parse(Utils.ParseConfigString("RedisRequestTimeoutMs", "3000")));

    private string Queue(string service)
    {
        if (!System.Text.RegularExpressions.Regex.IsMatch(service, "^[a-zA-Z0-9_-]+$")) throw new ArgumentException("Invalid service");
        return prefix + service;
    }

    internal async Task<string> RequestAsync(string service, string body, CancellationToken cancellation = default)
    {
        if (body == null || Encoding.UTF8.GetByteCount(body) > 65536) throw new ArgumentException("Request exceeds 64 KiB");
        string id = Guid.NewGuid().ToString("N");
        string queue = Queue(service);
        long deadline = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() + timeoutMs;
        cancellation.ThrowIfCancellationRequested();
        var accepted = await db.ScriptEvaluateAsync(Enqueue, new RedisKey[] { queue },
            new RedisValue[] { capacity, id, body, deadline }).ConfigureAwait(false);
        if ((int)accepted != 1) throw new InvalidOperationException("Redis service queue is full");
        var clock = System.Diagnostics.Stopwatch.StartNew();
        while (clock.ElapsedMilliseconds < timeoutMs)
        {
            cancellation.ThrowIfCancellationRequested();
            RedisValue response = await db.StringGetAsync(prefix + "reply:" + id).ConfigureAwait(false);
            if (response.HasValue)
            {
                string value = response.ToString();
                if (value.StartsWith("ok:", StringComparison.Ordinal)) return value.Substring(3);
                throw new InvalidOperationException("Remote read service failed: " + value.Substring(4));
            }
            await Task.Delay(20, cancellation).ConfigureAwait(false);
        }
        throw new TimeoutException("Redis service request timed out");
    }

    internal async Task RunAsync(string service, Func<string, CancellationToken, Task<string>> readOnlyHandler, CancellationToken cancellation)
    {
        string queue = Queue(service);
        string lease = queue + ":owner";
        while (!cancellation.IsCancellationRequested)
        {
            string token = Guid.NewGuid().ToString("N");
            if (!await db.StringSetAsync(lease, token, TimeSpan.FromMilliseconds(LeaseMs), When.NotExists).ConfigureAwait(false))
            {
                await Task.Delay(100, cancellation).ConfigureAwait(false);
                continue;
            }
            using var owner = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
            Task renewal = RenewAsync(lease, token, owner);
            try
            {
                while (!owner.IsCancellationRequested)
                {
                    StreamEntry[] entries = await db.StreamRangeAsync(queue, count: 1).ConfigureAwait(false);
                    if (entries.Length == 0) { await Task.Delay(20, owner.Token).ConfigureAwait(false); continue; }
                    StreamEntry entry = entries[0];
                    string id = null, body = null;
                    long deadline = 0;
                    foreach (var field in entry.Values)
                    {
                        if (field.Name == "id") id = field.Value;
                        if (field.Name == "body") body = field.Value;
                        if (field.Name == "deadline") long.TryParse(field.Value, out deadline);
                    }
                    string result;
                    if (deadline <= DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()) result = "err:expired";
                    else
                    {
                        try
                        {
                            using var request = CancellationTokenSource.CreateLinkedTokenSource(owner.Token);
                            request.CancelAfter(TimeSpan.FromMilliseconds(Math.Max(1, deadline - DateTimeOffset.UtcNow.ToUnixTimeMilliseconds())));
                            result = "ok:" + await readOnlyHandler(body, request.Token).ConfigureAwait(false);
                            if (Encoding.UTF8.GetByteCount(result) > 1048576) result = "err:response exceeds 1 MiB";
                        }
                        catch (OperationCanceledException) when (owner.IsCancellationRequested) { throw; }
                        catch (Exception) { result = "err:handler failed"; }
                    }
                    await db.ScriptEvaluateAsync(Complete, new RedisKey[] { queue, lease, prefix + "reply:" + id },
                        new RedisValue[] { token, entry.Id, result, 60000 }).ConfigureAwait(false);
                }
            }
            finally
            {
                owner.Cancel();
                try { await renewal.ConfigureAwait(false); } catch (OperationCanceledException) { }
                await db.ScriptEvaluateAsync(Release, new RedisKey[] { lease }, new RedisValue[] { token }).ConfigureAwait(false);
            }
        }
    }

    private async Task RenewAsync(string lease, string token, CancellationTokenSource owner)
    {
        try
        {
            while (!owner.IsCancellationRequested)
            {
                await Task.Delay(LeaseMs / 3, owner.Token).ConfigureAwait(false);
                var result = await db.ScriptEvaluateAsync(Renew, new RedisKey[] { lease }, new RedisValue[] { token, LeaseMs }).ConfigureAwait(false);
                if ((int)result != 1) { owner.Cancel(); return; }
            }
        }
        catch (OperationCanceledException) { }
        catch { owner.Cancel(); }
    }

    public void Dispose() => connection.Dispose();
}
