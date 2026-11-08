using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using UCS.Helpers;
using UCS.Logic.Manager;

namespace UCS.Core.Distribution;

internal static class RankingService
{
    private sealed class Request
    {
        public int RankingType;
        public long AllianceId;
        public List<long> AvatarIds;
    }

    internal static bool Enabled => bool.Parse(Utils.ParseConfigString("RedisRankingsEnabled", "false"));
    private static RedisReadService client;
    internal static void StartClient() { if (Enabled) client = RedisReadService.FromConfig(); }
    internal static void StopClient() { client?.Dispose(); client = null; }

    internal static List<AvatarRankingEntryData> GetEntries(int type, long alliance, List<long> ids)
    {
        if (!Enabled) return RankingListManager.BuildEntries(type, alliance, ids);
        if (client == null) throw new InvalidOperationException("Redis ranking client has not started");
        string result = client.RequestAsync("rankings", JsonConvert.SerializeObject(new Request
        { RankingType = type, AllianceId = alliance, AvatarIds = ids })).GetAwaiter().GetResult();
        return JsonConvert.DeserializeObject<List<AvatarRankingEntryData>>(result);
    }

    internal static int RunWorker()
    {
        using var stop = new CancellationTokenSource();
        ConsoleCancelEventHandler cancel = (sender, args) => { args.Cancel = true; stop.Cancel(); };
        Console.CancelKeyPress += cancel;
        try
        {
            using var transport = RedisReadService.FromConfig();
            transport.RunAsync("rankings", (body, cancellation) =>
            {
                var request = JsonConvert.DeserializeObject<Request>(body);
                if (request == null || request.RankingType < 0 || request.RankingType > 5 || request.AvatarIds?.Count > 1000)
                    throw new ArgumentException("Invalid ranking request");
                cancellation.ThrowIfCancellationRequested();
                var entries = RankingListManager.BuildCachedEntries(request.RankingType, request.AllianceId, request.AvatarIds);
                return Task.FromResult(JsonConvert.SerializeObject(entries));
            }, stop.Token).GetAwaiter().GetResult();
            return 0;
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { return 0; }
        finally { Console.CancelKeyPress -= cancel; }
    }
}
