using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using StackExchange.Redis;
using UCS.Core.Distribution;

namespace UCS.Helpers
{
    internal static class Utils { internal static string ParseConfigString(string key, string value) => value; }
}

internal static class Program
{
    private static int assertions;
    private static void Check(bool condition, string message)
    {
        if (!condition) throw new Exception(message);
        assertions++;
    }
    private static async Task Fails<T>(Func<Task> operation) where T : Exception
    {
        try { await operation(); } catch (T) { assertions++; return; }
        throw new Exception("Expected " + typeof(T).Name);
    }
    private static async Task Stop(Task worker, CancellationTokenSource cancellation)
    {
        cancellation.Cancel();
        try { await worker.WaitAsync(TimeSpan.FromSeconds(5)); } catch (OperationCanceledException) { }
    }
    private static async Task Main(string[] args)
    {
        if (args.Length > 0 && args[0] == "worker")
        {
            using var child = new RedisReadService(args[1], args[2]);
            await child.RunAsync("process", (body, token) => Task.FromResult("child:" + body), CancellationToken.None);
            return;
        }
        string config = args.Length > 0 ? args[0] : "127.0.0.1:16389,abortConnect=true";
        string ns = "test_" + Guid.NewGuid().ToString("N");
        using var redis = ConnectionMultiplexer.Connect(config);
        var db = redis.GetDatabase();
        using var transport = new RedisReadService(config, ns, 32, 5000);
        using var stop = new CancellationTokenSource();
        var observed = new List<string>();
        Task worker = transport.RunAsync("echo", (body, token) =>
        {
            observed.Add(body);
            return Task.FromResult(body);
        }, stop.Token);
        var calls = new List<Task<string>>();
        for (int i = 0; i < 20; i++) calls.Add(transport.RequestAsync("echo", i.ToString()));
        string[] replies = await Task.WhenAll(calls);
        for (int i = 0; i < 20; i++) Check(replies[i] == i.ToString() && observed[i] == i.ToString(), "FIFO / reply correlation");
        Check(await db.StreamLengthAsync("hbs:{" + ns + "}:echo") == 0, "Completed entries removed");
        await Fails<ArgumentException>(() => transport.RequestAsync("echo", new string('x', 65537)));
        await Stop(worker, stop);

        using var bounded = new RedisReadService(config, ns, 1, 200);
        Task<string> first = bounded.RequestAsync("full", "one");
        while (await db.StreamLengthAsync("hbs:{" + ns + "}:full") == 0) await Task.Delay(5);
        await Fails<InvalidOperationException>(() => bounded.RequestAsync("full", "two"));
        await Fails<TimeoutException>(async () => await first);
        using var drainStop = new CancellationTokenSource();
        int expiredExecutions = 0;
        Task drain = transport.RunAsync("full", (body, token) => { expiredExecutions++; return Task.FromResult(body); }, drainStop.Token);
        while (await db.StreamLengthAsync("hbs:{" + ns + "}:full") != 0) await Task.Delay(5);
        Check(expiredExecutions == 0, "Expired work never executed");
        await Stop(drain, drainStop);

        using var oldStop = new CancellationTokenSource();
        using var newStop = new CancellationTokenSource();
        var entered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        Task old = transport.RunAsync("failover", (body, token) => { entered.TrySetResult(true); return release.Task; }, oldStop.Token);
        Task<string> pending = transport.RequestAsync("failover", "work");
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var originalEntry = (await db.StreamRangeAsync("hbs:{" + ns + "}:failover", count: 1))[0];
        string replyKey = null;
        foreach (var field in originalEntry.Values)
            if (field.Name == "id") replyKey = "hbs:{" + ns + "}:reply:" + field.Value;
        string lease = "hbs:{" + ns + "}:failover:owner";
        await db.KeyDeleteAsync(lease); // Simulate an expired ownership lease.
        Task replacement = transport.RunAsync("failover", (body, token) => Task.FromResult("replacement"), newStop.Token);
        Check(await pending == "replacement", "New owner replays unfinished request");
        oldStop.Cancel();
        release.SetResult("stale");
        await Stop(old, oldStop);
        await Stop(replacement, newStop);
        Check(await db.StringGetAsync(replyKey) == "ok:replacement", "Stale owner cannot replace response");
        var start = new System.Diagnostics.ProcessStartInfo(Environment.ProcessPath) { UseShellExecute = false };
        if (System.IO.Path.GetFileNameWithoutExtension(Environment.ProcessPath) == "dotnet")
            start.ArgumentList.Add(typeof(Program).Assembly.Location);
        start.ArgumentList.Add("worker"); start.ArgumentList.Add(config); start.ArgumentList.Add(ns);
        using var process = System.Diagnostics.Process.Start(start);
        try { Check(await transport.RequestAsync("process", "hello") == "child:hello", "Separate process request/reply"); }
        finally { process.Kill(true); await process.WaitForExitAsync(); }
        Console.WriteLine("Redis integration assertions: " + assertions);
    }
}
