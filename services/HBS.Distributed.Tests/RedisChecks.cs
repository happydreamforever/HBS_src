using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using HBS.Distributed.Messaging;
using StackExchange.Redis;

namespace HBS.Distributed.Tests;

public static class RedisChecks
{
    private static int assertions;
    private static void Check(bool condition, string description)
    {
        if (!condition) throw new InvalidOperationException(description);
        Interlocked.Increment(ref assertions);
    }

    private static MessagingOptions Options(string redis, string ns, int capacity = 64) => new()
    {
        RedisConfiguration = redis, Namespace = ns, PartitionCount = 2,
        QueueCapacity = capacity, EventCapacity = 64, MaxConcurrentEntities = 4,
        MaxInFlightPerPartition = 8, LeaseMilliseconds = 600, PollMilliseconds = 10,
        ResponseRetentionSeconds = 30
    };

    public static async Task RunAsync(string redis)
    {
        string ns = "test_" + Guid.NewGuid().ToString("N");
        await using var bus = new RedisStreamBus(Options(redis, ns));
        using var connection = await ConnectionMultiplexer.ConnectAsync(redis);
        IDatabase db = connection.GetDatabase();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        CancellationToken ct = deadline.Token;
        Check(bus.StreamKey("player", 0) != bus.StreamKey("player", 1), "Partitions have independent Redis keys.");
        Check(bus.StreamKey("player", 0).Contains("{" + ns + "-player-0000}"), "Hash tag includes the partition.");
        Check(bus.GetPartition("12345") == bus.GetPartition("12345"), "Entity routing is stable.");
        await ThrowsAsync<InvalidOperationException>(() =>
        {
            var mismatched = new RedisStreamBus(new MessagingOptions { RedisConfiguration = redis, Namespace = ns, PartitionCount = 3 });
            return mismatched.DisposeAsync().AsTask();
        });

        // FIFO within an entity, parallel progress across independent entities.
        using var workers = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var observed = new ConcurrentDictionary<string, List<int>>();
        int active = 0, peak = 0;
        Task running = bus.RunCommandsAsync("player", [0, 1], "worker1", async (delivery, token) =>
        {
            int current = Interlocked.Increment(ref active);
            int before;
            do { before = peak; } while (current > before && Interlocked.CompareExchange(ref peak, current, before) != before);
            try
            {
                await Task.Delay(10, token);
                observed.GetOrAdd(delivery.EntityId, _ => []).Add(int.Parse(delivery.Payload));
                return delivery.EntityId + ":" + delivery.Payload;
            }
            finally { Interlocked.Decrement(ref active); }
        }, workers.Token);
        var requests = new List<Task<string>>();
        for (int i = 0; i < 12; i++)
        {
            requests.Add(bus.RequestAsync("player", "a", "a" + i, i.ToString(), TimeSpan.FromSeconds(10), ct));
            requests.Add(bus.RequestAsync("player", "b", "b" + i, i.ToString(), TimeSpan.FromSeconds(10), ct));
        }
        string[] replies = await Task.WhenAll(requests);
        for (int i = 0; i < 12; i++)
            Check(replies[i * 2] == "a:" + i && replies[i * 2 + 1] == "b:" + i, "Replies correlate to requests.");
        Check(observed["a"].SequenceEqual(Enumerable.Range(0, 12)) && observed["b"].SequenceEqual(Enumerable.Range(0, 12)), "Each entity retains FIFO order.");
        Check(peak >= 2 && peak <= 4, "Independent entities execute in parallel within the configured bound.");
        await StopAsync(running, workers);

        // A failed partition must surface rather than hide behind infinite sibling loops.
        using var failedStop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        Task failed = bus.RunCommandsAsync("failure", [0, 1], "failed-worker",
            (delivery, token) => throw new InvalidOperationException("durable handler failed"), failedStop.Token);
        await bus.EnqueueAsync("failure", "one", "failure1", "{}", ct);
        await ThrowsAsync<InvalidOperationException>(() => failed.WaitAsync(TimeSpan.FromSeconds(5), ct));
        var failedPending = await db.StreamPendingAsync(bus.StreamKey("failure", bus.GetPartition("one")), "commands");
        Check(failedPending.PendingMessageCount == 1, "Handler failure leaves the command pending for safe recovery.");

        // Pending deliveries still count towards bounded capacity; timeout does not cancel work.
        await using var bounded = new RedisStreamBus(Options(redis, ns, 1));
        await bounded.EnqueueAsync("bounded", "one", "1", "{}", ct);
        await ThrowsAsync<QueueCapacityException>(() => bounded.EnqueueAsync("bounded", "one", "2", "{}", ct));
        await ThrowsAsync<ArgumentException>(() => bounded.EnqueueAsync("bounded", "two", "oversize", new string('x', 300000), ct));
        Task<string> timed = bus.RequestAsync("timeout", "one", "timeout1", "{}", TimeSpan.FromMilliseconds(100), ct);
        await ThrowsAsync<TimeoutException>(async () => await timed);
        Check(await db.StreamLengthAsync(bus.StreamKey("timeout", bus.GetPartition("one"))) == 1, "Timeout leaves the accepted command recoverable.");

        // Each event group receives every message. Trimming cannot pass an unstarted group.
        await bus.PublishEventAsync("player", "a", "event1", "1", ct);
        await bus.PublishEventAsync("player", "a", "event2", "2", ct);
        int partition = bus.GetPartition("a");
        Check(await bus.TrimEventsAsync("player", partition, ["ranking", "notifications"], ct) == 0, "Missing consumer group prevents retention loss.");
        using var events = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var ranking = new ConcurrentBag<string>();
        var notifications = new ConcurrentBag<string>();
        Task rankWorker = bus.RunEventsAsync("player", [partition], "ranking", "rank1", (delivery, token) => { ranking.Add(delivery.OperationId); return Task.CompletedTask; }, events.Token);
        Task notifyWorker = bus.RunEventsAsync("player", [partition], "notifications", "notify1", (delivery, token) => { notifications.Add(delivery.OperationId); return Task.CompletedTask; }, events.Token);
        await UntilAsync(() => ranking.Count == 2 && notifications.Count == 2, ct);
        await StopAsync(Task.WhenAll(rankWorker, notifyWorker), events);
        Check(ranking.Order().SequenceEqual(notifications.Order()), "Both event consumer groups receive both committed events.");
        Check(await bus.TrimEventsAsync("player", partition, ["ranking", "notifications"], ct) == 2, "Caught-up groups permit trimming all acknowledged events.");

        // A full event stream must become writable once all required groups catch up,
        // including capacity one where retaining the last ACK would deadlock forever.
        foreach (int eventCapacity in new[] { 1, 2 })
        {
            await using var eventBus = new RedisStreamBus(new MessagingOptions { RedisConfiguration = redis, Namespace = ns,
                PartitionCount = 2, EventCapacity = eventCapacity, PollMilliseconds = 10 });
            string domain = "capacity" + eventCapacity;
            for (int i = 0; i < eventCapacity; i++) await eventBus.PublishEventAsync(domain, "one", "event" + i, "{}", ct);
            await ThrowsAsync<QueueCapacityException>(() => eventBus.PublishEventAsync(domain, "one", "overflow", "{}", ct));
            int eventPartition = eventBus.GetPartition("one");
            string eventStream = eventBus.StreamKey(domain, eventPartition, true);
            await db.StreamCreateConsumerGroupAsync(eventStream, "fast", "0-0", true);
            await db.StreamCreateConsumerGroupAsync(eventStream, "slow", "0-0", true);
            StreamEntry[] fast = await db.StreamReadGroupAsync(eventStream, "fast", "fast1", ">", eventCapacity);
            await db.StreamAcknowledgeAsync(eventStream, "fast", fast.Select(entry => entry.Id).ToArray());
            Check(await eventBus.TrimEventsAsync(domain, eventPartition, ["fast", "slow"], ct) == 0,
                "A required slow group protects unread events from trimming.");
            StreamEntry[] slow = await db.StreamReadGroupAsync(eventStream, "slow", "slow1", ">", eventCapacity);
            Check(await eventBus.TrimEventsAsync(domain, eventPartition, ["fast", "slow"], ct) == 0,
                "A required group's pending events cannot be trimmed.");
            await db.StreamAcknowledgeAsync(eventStream, "slow", slow.Select(entry => entry.Id).ToArray());
            Check(await eventBus.TrimEventsAsync(domain, eventPartition, ["fast", "slow"], ct) == eventCapacity,
                "A full stream trims all events after every required group acknowledges.");
            await eventBus.PublishEventAsync(domain, "one", "after-drain", "{}", ct);
            Check(await db.StreamLengthAsync(eventStream) == 1, "A previously full stream accepts new events after safe retention.");
        }

        // A stale Redis owner cannot acknowledge/remove a replacement's delivery or overwrite its reply.
        using var staleStop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finish = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        Task stale = bus.RunCommandsAsync("stale", [0, 1], "old", (delivery, token) => { entered.TrySetResult(); return finish.Task; }, staleStop.Token);
        Task<string> pendingReply = bus.RequestAsync("stale", "one", "stale1", "{}", TimeSpan.FromSeconds(10), ct);
        await entered.Task.WaitAsync(ct);
        int stalePartition = bus.GetPartition("one");
        string staleStream = bus.StreamKey("stale", stalePartition);
        StreamEntry original = (await db.StreamRangeAsync(staleStream))[0];
        string correlation = original.Values.Single(field => field.Name == "correlation").Value.ToString();
        await db.KeyDeleteAsync(staleStream + ":owner:commands");
        using var replacementStop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        Task replacement = bus.RunCommandsAsync("stale", [stalePartition], "new", (delivery, token) => Task.FromResult("new"), replacementStop.Token);
        Check(await pendingReply == "new", "Replacement claims pending work and publishes reply.");
        finish.TrySetResult("old");
        await StopAsync(stale, staleStop);
        await StopAsync(replacement, replacementStop);
        Check(await db.StringGetAsync(staleStream + ":reply:" + correlation) == "new", "Stale owner cannot overwrite replacement reply.");

        // Real process termination leaves pending work for a replacement worker.
        string signal = Path.Combine(Path.GetTempPath(), "hbs-redis-" + Guid.NewGuid().ToString("N"));
        var start = new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = false };
        if (Path.GetFileNameWithoutExtension(Environment.ProcessPath) == "dotnet") start.ArgumentList.Add(typeof(RedisChecks).Assembly.Location);
        start.ArgumentList.Add("redis-worker"); start.ArgumentList.Add(redis); start.ArgumentList.Add(ns); start.ArgumentList.Add(signal);
        using Process child = Process.Start(start) ?? throw new InvalidOperationException("Could not start test worker.");
        Task<string> crashReply = bus.RequestAsync("crash", "one", "crash1", "payload", TimeSpan.FromSeconds(15), ct);
        try
        {
            await UntilAsync(() => File.Exists(signal), ct);
            Task<string> followingReply = bus.RequestAsync("crash", "one", "crash2", "later", TimeSpan.FromSeconds(15), ct);
            child.Kill(true);
            await child.WaitForExitAsync(ct);
            using var recoveredStop = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var recoveredOrder = new List<string>();
            Task recovered = bus.RunCommandsAsync("crash", [0, 1], "recovered", (delivery, token) =>
            {
                recoveredOrder.Add(delivery.OperationId);
                return Task.FromResult("recovered:" + delivery.Payload);
            }, recoveredStop.Token);
            Check(await crashReply == "recovered:payload", "Killed process's PEL delivery is recovered by another process owner.");
            Check(await followingReply == "recovered:later" && recoveredOrder.SequenceEqual(new[] { "crash1", "crash2" }),
                "Unfinished command is recovered before a newer command for the same entity.");
            await StopAsync(recovered, recoveredStop);
        }
        finally
        {
            if (!child.HasExited) { child.Kill(true); await child.WaitForExitAsync(CancellationToken.None); }
            File.Delete(signal);
        }
        Console.WriteLine(JsonSerializer.Serialize(new { suite = "redis", assertions, pass = true }));
    }

    public static async Task RunChildAsync(string redis, string ns, string signalPath)
    {
        await using var bus = new RedisStreamBus(Options(redis, ns));
        await bus.RunCommandsAsync("crash", [0, 1], "child", async (delivery, token) =>
        {
            await File.WriteAllTextAsync(signalPath, delivery.EntryId, token);
            await Task.Delay(Timeout.Infinite, token);
            return "unreachable";
        }, CancellationToken.None);
    }

    private static async Task UntilAsync(Func<bool> predicate, CancellationToken ct)
    {
        while (!predicate()) await Task.Delay(10, ct);
    }

    private static async Task StopAsync(Task task, CancellationTokenSource cancellation)
    {
        cancellation.Cancel();
        try { await task.WaitAsync(TimeSpan.FromSeconds(5)); } catch (OperationCanceledException) { }
    }

    private static async Task ThrowsAsync<T>(Func<Task> action) where T : Exception
    {
        try { await action(); } catch (T) { assertions++; return; }
        throw new InvalidOperationException("Expected " + typeof(T).Name);
    }
}
