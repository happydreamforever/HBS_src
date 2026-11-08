using System.Diagnostics.Metrics;

namespace HBS.Distributed.Hosting;

public sealed class ServiceMetrics : IDisposable
{
    private readonly Meter meter = new("HBS.Distributed", "1.0");
    private readonly Counter<long> commands;
    private readonly Counter<long> failures;
    private readonly Histogram<double> duration;
    public ServiceMetrics()
    {
        commands = meter.CreateCounter<long>("hbs.commands");
        failures = meter.CreateCounter<long>("hbs.command_failures");
        duration = meter.CreateHistogram<double>("hbs.command_duration_ms");
    }
    public void Command(string service, string type, bool success, TimeSpan elapsed)
    {
        var tags = new KeyValuePair<string, object?>[] { new("service", service), new("command", type) };
        commands.Add(1, tags); if (!success) failures.Add(1, tags); duration.Record(elapsed.TotalMilliseconds, tags);
    }
    public void Dispose() => meter.Dispose();
}
