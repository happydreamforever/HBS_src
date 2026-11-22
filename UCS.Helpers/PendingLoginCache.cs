#nullable enable
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Threading;

namespace UCS.Helpers;

internal static class PendingLoginCache
{
    private static readonly TimeSpan Ttl = TimeSpan.FromSeconds(120);

    private static readonly ConcurrentDictionary<string, (long PlayerId, string PassToken, DateTime ExpiresAt)>
        _pending = new();

    private static readonly Timer CleanupTimer = new Timer(Cleanup, null,
        TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(1));
    private static int _cleanupRunning;

    public static void Record(string ip, long playerId, string passToken)
    {
        if (string.IsNullOrEmpty(ip)) return;
        _pending[ip] = (playerId, passToken, DateTime.UtcNow + Ttl);
    }

    public static bool TryConsume(string ip, out long playerId, out string passToken)
    {
        playerId = 0;
        passToken = "";
        if (string.IsNullOrEmpty(ip)) return false;
        if (!_pending.TryRemove(ip, out var entry)) return false;
        if (DateTime.UtcNow > entry.ExpiresAt) return false;
        playerId = entry.PlayerId;
        passToken = entry.PassToken;
        return true;
    }

    private static void Cleanup(object? state)
    {
        if (Interlocked.Exchange(ref _cleanupRunning, 1) != 0) return;
        try { PruneExpired(DateTime.UtcNow); }
        finally { Volatile.Write(ref _cleanupRunning, 0); }
    }

    internal static void PruneExpired(DateTime now)
    {
        var entries = (ICollection<KeyValuePair<string, (long PlayerId, string PassToken, DateTime ExpiresAt)>>)_pending;
        foreach (var entry in _pending)
            if (now > entry.Value.ExpiresAt)
                entries.Remove(entry); // Preserve a newer pairing for the same IP.
    }
}
