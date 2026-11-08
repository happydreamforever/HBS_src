using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.ExceptionServices;
using System.Text;
using System.Text.RegularExpressions;
using StackExchange.Redis;

namespace HBS.Distributed.Messaging;

/// <summary>
/// Partitioned at-least-once command transport. Mongo ownership fencing and operation
/// receipts remain mandatory: Redis primary failover may overlap worker execution.
/// A handler must return only after authoritative state and its receipt have committed.
/// </summary>
public sealed class RedisStreamBus : IAsyncDisposable
{
    private readonly MessagingOptions options;
    private readonly ConnectionMultiplexer connection;
    private readonly IDatabase database;
    private readonly SemaphoreSlim executions;
    private static readonly Regex Identifier = new("^[a-zA-Z0-9_-]{1,100}$", RegexOptions.Compiled);
    private const string Enqueue = """
        if redis.call('XLEN', KEYS[1]) >= tonumber(ARGV[1]) then return 0 end
        redis.call('XADD', KEYS[1], '*', 'operation', ARGV[2], 'entity', ARGV[3], 'payload', ARGV[4], 'correlation', ARGV[5])
        return 1
        """;
    private const string Renew = """
        if redis.call('GET', KEYS[1]) ~= ARGV[1] then return 0 end
        return redis.call('PEXPIRE', KEYS[1], ARGV[2])
        """;
    private const string Release = """
        if redis.call('GET', KEYS[1]) == ARGV[1] then return redis.call('DEL', KEYS[1]) end
        return 0
        """;
    private const string CompleteCommand = """
        if redis.call('GET', KEYS[2]) ~= ARGV[1] then return 0 end
        if ARGV[4] ~= '' then redis.call('SET', KEYS[3], ARGV[5], 'EX', ARGV[6]) end
        redis.call('XACK', KEYS[1], ARGV[2], ARGV[3])
        redis.call('XDEL', KEYS[1], ARGV[3])
        return 1
        """;
    private const string CompleteEvent = """
        if redis.call('GET', KEYS[2]) ~= ARGV[1] then return 0 end
        return redis.call('XACK', KEYS[1], ARGV[2], ARGV[3])
        """;
    private const string TrimEvents = """
        local function decimalLess(a,b)
            if #a ~= #b then return #a < #b end
            return a < b
        end
        local function increment(value)
            local carry = 1
            local result = ''
            for i=#value,1,-1 do
                local digit = tonumber(string.sub(value,i,i)) + carry
                if digit > 9 then digit=0 else carry=0 end
                result = tostring(digit) .. result
            end
            if carry == 1 then result='1' .. result end
            return result
        end
        local function successor(id)
            local ms,seq = string.match(id, '^(%d+)%-(%d+)$')
            if seq == '18446744073709551615' then
                if ms == '18446744073709551615' then return id end
                return increment(ms) .. '-0'
            end
            return ms .. '-' .. increment(seq)
        end
        local function less(a,b)
            local am,as = string.match(a, '^(%d+)%-(%d+)$')
            local bm,bs = string.match(b, '^(%d+)%-(%d+)$')
            return decimalLess(am,bm) or (am == bm and decimalLess(as,bs))
        end
        local groups = redis.call('XINFO', 'GROUPS', KEYS[1])
        local watermark = nil
        for _,required in ipairs(ARGV) do
            local found = nil
            for _,group in ipairs(groups) do
                local name,id
                for i=1,#group,2 do
                    if group[i] == 'name' then name=group[i+1] end
                    if group[i] == 'last-delivered-id' then id=group[i+1] end
                end
                if name == required then found=id end
            end
            if not found then return 0 end
            local pending = redis.call('XPENDING', KEYS[1], required, '-', '+', 1)
            if #pending > 0 then found=pending[1][1] else found=successor(found) end
            if not watermark or less(found,watermark) then watermark=found end
        end
        if not watermark then return 0 end
        return redis.call('XTRIM', KEYS[1], 'MINID', watermark)
        """;

    public RedisStreamBus(MessagingOptions options)
    {
        this.options = options;
        ValidateName(options.Namespace);
        if (options.PartitionCount is < 1 or > 65536 || options.QueueCapacity < 1 || options.EventCapacity < 1 ||
            options.MaxPayloadBytes < 1 || options.MaxConcurrentEntities < 1 || options.MaxInFlightPerPartition < 1 ||
            options.LeaseMilliseconds < 300 || options.PollMilliseconds < 1 || options.ResponseRetentionSeconds < 1)
            throw new ArgumentOutOfRangeException(nameof(options));
        executions = new SemaphoreSlim(options.MaxConcurrentEntities, options.MaxConcurrentEntities);
        connection = ConnectionMultiplexer.Connect(options.RedisConfiguration);
        database = connection.GetDatabase();
        try
        {
            database.Ping();
            string manifestKey = "hbs:{" + options.Namespace + "}:transport-manifest";
            string manifest = "v1:partitions=" + options.PartitionCount;
            database.StringSet(manifestKey, manifest, when: When.NotExists);
            if (database.StringGet(manifestKey) != manifest)
                throw new InvalidOperationException("Redis namespace transport manifest differs; partition count changes require a drained migration to a new namespace.");
        }
        catch
        {
            connection.Dispose();
            executions.Dispose();
            throw;
        }
    }

    public int GetPartition(string entityId)
    {
        ArgumentException.ThrowIfNullOrEmpty(entityId);
        uint hash = 2166136261;
        foreach (byte value in Encoding.UTF8.GetBytes(entityId)) hash = unchecked((hash ^ value) * 16777619);
        return (int)(hash % options.PartitionCount);
    }

    public string StreamKey(string domain, int partition, bool events = false)
    {
        ValidateName(domain);
        if (partition < 0 || partition >= options.PartitionCount) throw new ArgumentOutOfRangeException(nameof(partition));
        return $"hbs:{{{options.Namespace}-{domain}-{partition:D4}}}:" + (events ? "events" : "commands");
    }

    public Task EnqueueAsync(string domain, string entityId, string operationId, string payload, CancellationToken ct = default) =>
        EnqueueCoreAsync(domain, entityId, operationId, payload, "", false, ct);

    public async Task<string> RequestAsync(string domain, string entityId, string operationId, string payload,
        TimeSpan timeout, CancellationToken ct = default)
    {
        if (timeout <= TimeSpan.Zero || timeout > TimeSpan.FromMinutes(10)) throw new ArgumentOutOfRangeException(nameof(timeout));
        string correlation = Guid.NewGuid().ToString("N");
        string responseKey = StreamKey(domain, GetPartition(entityId)) + ":reply:" + correlation;
        var clock = Stopwatch.StartNew();
        await EnqueueCoreAsync(domain, entityId, operationId, payload, correlation, false, ct).ConfigureAwait(false);
        while (clock.Elapsed < timeout)
        {
            ct.ThrowIfCancellationRequested();
            RedisValue result = await database.StringGetAsync(responseKey).ConfigureAwait(false);
            if (result.HasValue) return result.ToString();
            await Task.Delay(options.PollMilliseconds, ct).ConfigureAwait(false);
        }
        // Do not remove accepted commands: an HTTP timeout is an unknown result,
        // not a cancellation of a potentially committed gameplay mutation.
        throw new TimeoutException("Command result is unknown; retry using the same operation ID.");
    }

    public Task PublishEventAsync(string domain, string entityId, string eventId, string payload, CancellationToken ct = default) =>
        EnqueueCoreAsync(domain, entityId, eventId, payload, "", true, ct);

    private async Task EnqueueCoreAsync(string domain, string entityId, string operationId, string payload,
        string correlation, bool events, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrEmpty(operationId);
        ArgumentException.ThrowIfNullOrEmpty(entityId);
        if (operationId.Length > 256 || entityId.Length > 256 || payload == null || Encoding.UTF8.GetByteCount(payload) > options.MaxPayloadBytes)
            throw new ArgumentException("Message exceeds configured limits.");
        ct.ThrowIfCancellationRequested();
        string key = StreamKey(domain, GetPartition(entityId), events);
        RedisResult accepted = await database.ScriptEvaluateAsync(Enqueue, [key],
            [events ? options.EventCapacity : options.QueueCapacity, operationId, entityId, payload, correlation]).ConfigureAwait(false);
        if ((int)accepted == 0) throw new QueueCapacityException($"{domain} partition is full; apply admission control.");
    }

    public Task RunCommandsAsync(string domain, IReadOnlyCollection<int> partitions, string consumerId,
        Func<RedisDelivery, CancellationToken, Task<string>> durableHandler, CancellationToken ct) =>
        RunAsync(domain, partitions, "commands", consumerId, false, durableHandler, ct);

    public Task RunEventsAsync(string domain, IReadOnlyCollection<int> partitions, string group, string consumerId,
        Func<RedisDelivery, CancellationToken, Task> durableHandler, CancellationToken ct) =>
        RunAsync(domain, partitions, group, consumerId, true, async (delivery, token) =>
        {
            await durableHandler(delivery, token).ConfigureAwait(false);
            return "";
        }, ct);

    private async Task RunAsync(string domain, IReadOnlyCollection<int> partitions, string group, string consumerId,
        bool events, Func<RedisDelivery, CancellationToken, Task<string>> handler, CancellationToken ct)
    {
        ValidateName(group);
        ValidateName(consumerId);
        if (partitions.Count == 0 || partitions.Distinct().Count() != partitions.Count) throw new ArgumentException("Unique partitions required.");
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        Task[] loops = partitions.Select(partition => RunPartitionAsync(domain, partition, group, consumerId, events, handler, stop.Token)).ToArray();
        Exception? failure = null;
        try { await (await Task.WhenAny(loops).ConfigureAwait(false)).ConfigureAwait(false); }
        catch (Exception error) { failure = error; }
        finally
        {
            stop.Cancel();
            try { await Task.WhenAll(loops).ConfigureAwait(false); }
            catch (Exception error) { failure ??= error; }
        }
        if (failure != null) ExceptionDispatchInfo.Capture(failure).Throw();
        ct.ThrowIfCancellationRequested();
        throw new InvalidOperationException("Redis partition consumer ended unexpectedly.");
    }

    private async Task RunPartitionAsync(string domain, int partition, string group, string consumerId, bool events,
        Func<RedisDelivery, CancellationToken, Task<string>> handler, CancellationToken ct)
    {
        string stream = StreamKey(domain, partition, events);
        string lease = stream + ":owner:" + group;
        try { await database.StreamCreateConsumerGroupAsync(stream, group, "0-0", true).ConfigureAwait(false); }
        catch (RedisServerException error) when (error.Message.StartsWith("BUSYGROUP", StringComparison.Ordinal)) { }
        while (!ct.IsCancellationRequested)
        {
            string ownerToken = Guid.NewGuid().ToString("N");
            if (!await database.StringSetAsync(lease, ownerToken, TimeSpan.FromMilliseconds(options.LeaseMilliseconds), When.NotExists).ConfigureAwait(false))
            {
                await Task.Delay(options.PollMilliseconds, ct).ConfigureAwait(false);
                continue;
            }
            using var owner = CancellationTokenSource.CreateLinkedTokenSource(ct);
            Task renewal = RenewAsync(lease, ownerToken, owner);
            var tails = new Dictionary<string, Task>();
            var inFlight = new List<Task>();
            try
            {
                // Claim pending entries in ID order before reading new deliveries.
                // The previous worker may still compute; its Mongo epoch must fence it.
                RedisValue? pendingCursor = null;
                while (!owner.IsCancellationRequested)
                {
                    StreamPendingMessageInfo[] pending = await database.StreamPendingMessagesAsync(stream, group,
                        options.MaxInFlightPerPartition, RedisValue.Null, pendingCursor, null).ConfigureAwait(false);
                    if (pending.Length == 0) break;
                    StreamEntry[] recovered = await database.StreamClaimAsync(stream, group, consumerId, 0,
                        pending.Select(message => message.MessageId).ToArray()).ConfigureAwait(false);
                    foreach (StreamEntry entry in recovered)
                        await ScheduleAsync(entry).ConfigureAwait(false);
                    pendingCursor = "(" + pending[^1].MessageId;
                }
                while (!owner.IsCancellationRequested)
                {
                    await ReapAsync(false).ConfigureAwait(false);
                    int available = options.MaxInFlightPerPartition - inFlight.Count;
                    if (available == 0) { await ReapAsync(true).ConfigureAwait(false); continue; }
                    StreamEntry[] fresh = await database.StreamReadGroupAsync(stream, group, consumerId, ">", Math.Min(32, available)).ConfigureAwait(false);
                    foreach (StreamEntry entry in fresh) await ScheduleAsync(entry).ConfigureAwait(false);
                    if (fresh.Length == 0) await Task.Delay(options.PollMilliseconds, owner.Token).ConfigureAwait(false);
                }
            }
            finally
            {
                owner.Cancel();
                try { await Task.WhenAll(inFlight).ConfigureAwait(false); }
                finally
                {
                    await renewal.ConfigureAwait(false);
                    await database.ScriptEvaluateAsync(Release, [lease], [ownerToken]).ConfigureAwait(false);
                }
            }

            async Task ScheduleAsync(StreamEntry entry)
            {
                await ReapAsync(false).ConfigureAwait(false);
                while (inFlight.Count >= options.MaxInFlightPerPartition) await ReapAsync(true).ConfigureAwait(false);
                RedisDelivery delivery = Decode(entry, partition);
                tails.TryGetValue(delivery.EntityId, out Task? predecessor);
                Task task = ExecuteAsync(delivery, predecessor);
                tails[delivery.EntityId] = task;
                inFlight.Add(task);
            }

            async Task ExecuteAsync(RedisDelivery delivery, Task? predecessor)
            {
                if (predecessor != null) await predecessor.ConfigureAwait(false);
                await executions.WaitAsync(owner.Token).ConfigureAwait(false);
                try
                {
                    owner.Token.ThrowIfCancellationRequested();
                    string result = await handler(delivery, owner.Token).ConfigureAwait(false);
                    if (Encoding.UTF8.GetByteCount(result) > options.MaxPayloadBytes) throw new InvalidOperationException("Reply exceeds configured limit.");
                    RedisResult completed = events
                        ? await database.ScriptEvaluateAsync(CompleteEvent, [stream, lease], [ownerToken, group, delivery.EntryId]).ConfigureAwait(false)
                        : await database.ScriptEvaluateAsync(CompleteCommand,
                            [stream, lease, stream + ":reply:" + delivery.CorrelationId],
                            [ownerToken, group, delivery.EntryId, delivery.CorrelationId, result, options.ResponseRetentionSeconds]).ConfigureAwait(false);
                    if ((int)completed == 0) { owner.Cancel(); throw new OperationCanceledException("Partition ownership was lost.", owner.Token); }
                }
                finally { executions.Release(); }
            }

            async Task ReapAsync(bool wait)
            {
                if (wait && inFlight.Count > 0) await Task.WhenAny(inFlight).ConfigureAwait(false);
                foreach (Task task in inFlight.Where(task => task.IsCompleted).ToArray())
                {
                    await task.ConfigureAwait(false); // A failed predecessor must block later entity commands.
                    inFlight.Remove(task);
                }
                foreach (string entity in tails.Where(pair => pair.Value.IsCompletedSuccessfully).Select(pair => pair.Key).ToArray()) tails.Remove(entity);
            }
        }
    }

    private async Task RenewAsync(string lease, string token, CancellationTokenSource owner)
    {
        try
        {
            while (!owner.IsCancellationRequested)
            {
                await Task.Delay(options.LeaseMilliseconds / 3, owner.Token).ConfigureAwait(false);
                RedisResult result = await database.ScriptEvaluateAsync(Renew, [lease], [token, options.LeaseMilliseconds]).ConfigureAwait(false);
                if ((int)result == 0) { owner.Cancel(); return; }
            }
        }
        catch (OperationCanceledException) when (owner.IsCancellationRequested) { }
        catch { owner.Cancel(); throw; }
    }

    public async Task<long> TrimEventsAsync(string domain, int partition, IReadOnlyCollection<string> requiredGroups, CancellationToken ct = default)
    {
        if (requiredGroups.Count == 0) throw new ArgumentException("At least one durable consumer group is required.");
        foreach (string group in requiredGroups) ValidateName(group);
        ct.ThrowIfCancellationRequested();
        string stream = StreamKey(domain, partition, true);
        if (!await database.KeyExistsAsync(stream).ConfigureAwait(false)) return 0;
        return (long)await database.ScriptEvaluateAsync(TrimEvents, [stream], requiredGroups.Select(group => (RedisValue)group).ToArray()).ConfigureAwait(false);
    }

    private static RedisDelivery Decode(StreamEntry entry, int partition)
    {
        string? operation = null, entity = null, payload = null;
        string correlation = "";
        foreach (NameValueEntry field in entry.Values)
        {
            if (field.Name == "operation") operation = field.Value.ToString();
            else if (field.Name == "entity") entity = field.Value.ToString();
            else if (field.Name == "payload") payload = field.Value.ToString();
            else if (field.Name == "correlation") correlation = field.Value.ToString();
        }
        if (string.IsNullOrEmpty(operation) || string.IsNullOrEmpty(entity) || payload == null)
            throw new InvalidDataException("Malformed Redis message requires operator repair; it was not acknowledged.");
        return new RedisDelivery(operation, entity, payload, partition, entry.Id.ToString(), correlation);
    }

    private static void ValidateName(string value)
    {
        if (value == null || !Identifier.IsMatch(value)) throw new ArgumentException("Redis names must contain only letters, digits, underscores or hyphens.");
    }

    public async ValueTask DisposeAsync()
    {
        await connection.CloseAsync().ConfigureAwait(false);
        connection.Dispose();
        executions.Dispose();
    }
}
