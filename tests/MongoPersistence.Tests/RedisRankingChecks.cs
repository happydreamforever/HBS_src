using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using UCS.Core.Distribution;
using UCS.Helpers;
using UCS.Logic.Manager;

namespace MongoPersistence.Tests;

internal static class RedisRankingChecks
{
    internal static async Task Run(Action<bool, string> check)
    {
        string redis = Environment.GetEnvironmentVariable("HBS_TEST_REDIS_URI");
        if (string.IsNullOrEmpty(redis)) return;
        var settings = ConfigurationManager.AppSettings;
        ConfigurationManager.AppSettings = new Dictionary<string, string>(settings)
        {
            ["RedisRankingsEnabled"] = "true", ["RedisCommunication"] = redis,
            ["RedisServiceNamespace"] = "ranking_test_" + Guid.NewGuid().ToString("N"),
            ["RedisRequestTimeoutMs"] = "10000"
        };
        using var cancellation = new CancellationTokenSource();
        using var transport = RedisReadService.FromConfig();
        Task worker = transport.RunAsync("rankings", (body, token) =>
        {
            var request = Newtonsoft.Json.Linq.JObject.Parse(body);
            var ids = request["AvatarIds"]?.ToObject<List<long>>();
            return Task.FromResult(JsonConvert.SerializeObject(RankingListManager.BuildCachedEntries(
                request.Value<int>("RankingType"), request.Value<long>("AllianceId"), ids)));
        }, cancellation.Token);
        try
        {
            RankingService.StartClient();
            for (int type = 0; type <= 5; type++)
            {
                var ids = new List<long> { 10001, 10002 };
                var local = RankingListManager.BuildEntries(type, 0, ids);
                var remote = RankingService.GetEntries(type, 0, ids);
                check(JsonConvert.SerializeObject(local) == JsonConvert.SerializeObject(remote),
                    "Redis ranking JSON preserves all wire fields for ranking type " + type);
            }
        }
        finally
        {
            RankingService.StopClient();
            cancellation.Cancel();
            try { await worker; } catch (OperationCanceledException) { }
            ConfigurationManager.AppSettings = settings;
        }
    }
}
