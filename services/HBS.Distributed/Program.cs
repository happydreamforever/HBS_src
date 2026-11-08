using HBS.Distributed.Hosting;
using HBS.Distributed.Messaging;

using var logging = LoggerFactory.Create(builder => builder.AddSimpleConsole(options => options.SingleLine = true));
var logger = logging.CreateLogger("HBS.Distributed");
using var stop = new CancellationTokenSource();
Console.CancelKeyPress += (_, args) => { args.Cancel = true; stop.Cancel(); };
using var termination = OperatingSystem.IsWindows() ? null : System.Runtime.InteropServices.PosixSignalRegistration.Create(System.Runtime.InteropServices.PosixSignal.SIGTERM,
    context => { context.Cancel = true; stop.Cancel(); });
try
{
    var settings = ServiceSettings.Load(args);
    await using var bus = new RedisStreamBus(new MessagingOptions { RedisConfiguration = settings.RedisConfiguration, Namespace = settings.Namespace,
        PartitionCount = settings.PartitionCount, QueueCapacity = settings.QueueCapacity, MaxConcurrentEntities = settings.MaxConcurrentEntities });
    logger.LogInformation("Starting role {Role}, incarnation {WorkerId}, partitions {Partitions}", settings.Role, settings.WorkerId, string.Join(',', settings.Partitions));
    await new ServiceHost(settings, bus, logger).RunAsync(stop.Token);
    return 0;
}
catch (OperationCanceledException) when (stop.IsCancellationRequested) { return 0; }
catch (Exception error)
{
    // Only the exception type is logged: command content and connection strings
    // can contain credentials. Diagnose configuration locally without exporting it.
    logger.LogError("Service stopped with {ErrorType}", error.GetType().Name);
    return 1;
}
