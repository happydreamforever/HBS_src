using HBS.Distributed.Tests;
using HBS.Distributed.Hosting;
using HBS.Distributed.Messaging;
using Microsoft.Extensions.Logging;

if (args.Length > 0 && args[0] == "redis-worker")
{
    await RedisChecks.RunChildAsync(args[1], args[2], args[3]);
    return 0;
}
if (args.Length > 0 && args[0] == "role")
{
    using var logging = LoggerFactory.Create(builder => builder.AddSimpleConsole());
    using var stop = new CancellationTokenSource();
    Console.CancelKeyPress += (_, eventArgs) => { eventArgs.Cancel = true; stop.Cancel(); };
    var settings = ServiceSettings.Load(args[1..]);
    await using var bus = new RedisStreamBus(new MessagingOptions { RedisConfiguration = settings.RedisConfiguration, Namespace = settings.Namespace,
        PartitionCount = settings.PartitionCount, QueueCapacity = settings.QueueCapacity, MaxConcurrentEntities = settings.MaxConcurrentEntities });
    await new ServiceHost(settings, bus, logging.CreateLogger("integration-role")).RunAsync(stop.Token);
    return 0;
}
string mongo = Environment.GetEnvironmentVariable("HBS_TEST_MONGO_URI") ?? throw new ArgumentException("HBS_TEST_MONGO_URI required");
string redis = Environment.GetEnvironmentVariable("HBS_TEST_REDIS_URI") ?? throw new ArgumentException("HBS_TEST_REDIS_URI required");
if (new MongoDB.Driver.MongoUrl(mongo).Servers.Any(s => s.Host is not ("127.0.0.1" or "localhost" or "::1")))
    throw new ArgumentException("Tests refuse non-loopback Mongo");
string suffix = Guid.NewGuid().ToString("N");
if (args.Length > 0 && args[0] == "process")
{
    Console.WriteLine("Process integration checks: " + await ProcessChecks.RunAsync(mongo, redis));
    return 0;
}
await MalformedChecks.RunAsync(mongo, "hbs_test_dist_malformed_" + suffix);
DomainChecks.Run();
Console.WriteLine("Domain workflow checks passed");
Console.WriteLine("Persistence checks: " + await PersistenceChecks.RunAsync(mongo, "hbs_test_dist_store_" + suffix));
await RedisChecks.RunAsync(redis);
Console.WriteLine("Activity checks: " + await ActivityChecks.RunAsync(mongo, "hbs_test_dist_activity_" + suffix));
Console.WriteLine("Hosting checks: " + await HostingChecks.RunAsync(redis));
Console.WriteLine("Process integration checks: " + await ProcessChecks.RunAsync(mongo, redis));
return 0;
