using System;
using System.Collections.Generic;
using System.Threading;
using MongoDB.Driver;
using Newtonsoft.Json.Linq;

namespace UCS.Core.Distribution.Native;

internal sealed class NativeFrameContext : IDisposable
{
    private static readonly AsyncLocal<NativeFrameContext> Slot = new AsyncLocal<NativeFrameContext>();
    private readonly NativeFrameContext previous;
    private int effectIndex;
    internal static NativeFrameContext Current => Slot.Value;
    internal readonly IClientSessionHandle Session;
    internal readonly long PlayerId;
    internal readonly string OperationId;
    internal readonly bool IsSharedService;
    internal readonly string SessionId;
    internal readonly List<byte[]> Packets = new List<byte[]>();
    internal readonly List<string> ClosedSessions = new List<string>();
    internal bool Close;
    internal Exception Failure;
    internal bool SharedMutationIssued;
    internal readonly List<NativeEffect> Effects = new List<NativeEffect>();
    internal NativeFrameContext(IClientSessionHandle session, long playerId, string operationId, bool shared = false, string sessionId = null)
    {
        Session = session; PlayerId = playerId; OperationId = operationId; IsSharedService = shared; SessionId = sessionId;
        previous = Slot.Value; Slot.Value = this;
    }
    internal static string NextEffectId()
    {
        var context = Current ?? throw new InvalidOperationException("Native mutations require a transaction context");
        return context.OperationId + ":effect:" + context.effectIndex++;
    }
    internal static void EnqueuePlayerEffect(long playerId, string type, JObject payload)
    {
        var context = Current ?? throw new InvalidOperationException("Native effects require a transaction context");
        if (playerId <= 0 || string.IsNullOrWhiteSpace(type)) throw new ArgumentException("Invalid native player effect");
        context.Effects.Add(new NativeEffect { Id = NextEffectId(), PlayerId = playerId, Type = type, Payload = (JObject)payload.DeepClone() });
    }
    internal static void RecordPacket(string sessionId, byte[] packet)
    {
        var context = Current ?? throw new InvalidOperationException("Native packets require a transaction");
        if (context.SessionId != sessionId) throw new InvalidOperationException("Cross-player packets must use the native effect queue");
        context.Packets.Add((byte[])packet.Clone());
    }
    internal static void RecordClose(string sessionId)
    {
        var context = Current;
        if (context == null) return;
        if (context.SessionId == sessionId) context.Close = true;
        else context.ClosedSessions.Add(sessionId);
    }
    public void Dispose() { Slot.Value = previous; }
}

internal sealed class NativeEffect
{
    public string Id;
    public long PlayerId;
    public string Type;
    public JObject Payload;
}
