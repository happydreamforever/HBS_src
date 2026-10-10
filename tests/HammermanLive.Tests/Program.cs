using System.Buffers.Binary;
using UCS.Helpers.Binary;
using UCS.Helpers.List;
using UCS.Logic.Manager;
using UCS.Packets;
using UCS.Packets.Messages.Client;
using UCS.Packets.Messages.Server;

string trailerDirectory = args.Length == 2 && args[0] == "--export-trailers"
    ? Path.GetFullPath(args[1]) : null;
if (trailerDirectory != null) Directory.CreateDirectory(trailerDirectory);
// Keep audit records away from real player saves.
string testDirectory = Path.Combine(Path.GetTempPath(), "hammerman-live-tests-" + Guid.NewGuid());
Directory.CreateDirectory(testDirectory);
Directory.SetCurrentDirectory(testDirectory);
int checks = 0;
void Check(bool value, string description)
{
    if (!value) throw new Exception(description);
    checks++;
}
Device Battle(int stage)
{
    var d = new Device();
    d.Player.Avatar.HammermanStage = stage;
    new StartHammerManAttackMessage(d, new Reader(Array.Empty<byte>())).Process();
    return d;
}
byte[] Action(int tick)
{
    byte[] data = new byte[20];
    BinaryPrimitives.WriteInt32BigEndian(data.AsSpan(16), tick);
    return data;
}
byte[] Report(int stage, int result, int tick)
{
    byte[] data = new byte[13];
    BinaryPrimitives.WriteInt32BigEndian(data.AsSpan(1), HammermanLiveDefence.Marker | stage);
    BinaryPrimitives.WriteInt32BigEndian(data.AsSpan(5), result);
    BinaryPrimitives.WriteInt32BigEndian(data.AsSpan(9), tick);
    return data;
}
foreach (int stage in Enumerable.Range(1, 7))
{
    foreach (int result in new[] { 0, 1, 2 })
    {
        var d = Battle(stage);
        var avatar = d.Player.Avatar;
        var msg = (HammermanDefendHomeDataMessage)d.Sent.Single();
        if (trailerDirectory != null && result == 0)
            File.WriteAllBytes(Path.Combine(trailerDirectory, $"stage-{stage}.bin"), msg.Data.TakeLast(32).ToArray());
        Check(msg.Identifier == 24107, "Defend must send a live home load");
        using var wire = new Reader(msg.Data.ToArray());
        Check(wire.ReadInt32() == 0, "seconds since save");
        wire.ReadInt64(); wire.ReadString();
        Check(wire.ReadString().Contains("Home with spaces"), "Home JSON text must survive serialization");
        Check(BitConverter.ToInt32(wire.ReadBytes(4)) == 1000000, "Owner snapshot must be pre-charge");
        Check(BitConverter.ToInt32(wire.ReadBytes(4)) == 1000000, "Visitor snapshot must be pre-charge");
        Check(wire.ReadInt32() == 1 && wire.ReadInt32() == 0 && wire.ReadInt32() == -1 && wire.ReadInt32() == 0,
            "Live direct route, no island or avatar stream entry");
        Check(wire.ReadInt32() == (HammermanLiveDefence.Marker | stage),
            "24107 +0x50 must carry the marker through native routing to LogicLevel+0x110");
        Check(wire.ReadInt32() == ClientTimeManager.GetClientUnixTime(avatar.UserID),
            "24107 +0x54 is the client clock, not the defence marker");
        Check(wire.ReadInt32() == 0 && wire.ReadInt32() == 0 && wire.EndOfStream,
            "Native battle trailer consumes exactly eight ints");
        Check(avatar.Resource_Resource1 == 956000, "Server must charge five times attack cost once");
        int length = msg.Data.Count;
        msg.Encode();
        Check(length == msg.Data.Count, "Send's second Encode must not append a duplicate snapshot");
        new StartHammerManAttackMessage(d, new Reader(Array.Empty<byte>())).Process();
        Check(avatar.Resource_Resource1 == 956000, "A repeated Defend must not charge twice");
        HammermanLiveDefence.Capture(d, 605, Action(25));
        HammermanLiveDefence.Capture(d, 604, Action(140));
        var home = new GoHomeMessage(d, new Reader(Report(stage, result, 4200)));
        home.Decode(); home.Process();
        Check(avatar.HammermanStage == (result == 1 ? Math.Min(stage + 1, 7) : stage), "Only a confirmed win advances");
        Check(avatar.HammermanEventCompleted == (result == 1 && stage == 7), "Stage seven completion");
        Check(avatar.Resource_Resource1 == 956000 && avatar.Resource_Resource2 == 600, "Defence must not loot own resources");
        int parts = avatar.Resource_ProtoPart1 + avatar.Resource_ProtoPart2 + avatar.Resource_ProtoPart3 + avatar.Resource_ProtoPart4;
        Check(parts == (result == 1 ? 1 + stage * 6 / 10 : 0), "Only a win grants the native module count");
        Check(!d.PendingBattleIsHammermanDefence && avatar.HammermanPendingStage == 0, "Battle bookkeeping cleared");
        Check(!HammermanLiveDefence.Finish(d, HammermanLiveDefence.Marker | stage, 1, 4200), "Duplicate result cannot grant rewards");
    }
}
// Exercise the actual 14102 decoder/dispatcher with two adjacent native
// command payloads of different lengths. Capture must preserve the reader cursor.
var streamed = Battle(3);
streamed.Player.Avatar.UserID = UCS.Logic.ClientAvatar.HammermanTestPlayerId;
var turn = new List<byte>();
turn.AddInt(140); turn.AddInt(123); turn.AddInt(0); turn.Add(0); turn.AddInt(2);
foreach (int n in new[] { 605, 10, 20, 28000000, 0, 25, 604, 30, 40, 5000000, 140 }) turn.AddInt(n);
var execute = new ExecuteCommandsMessage(streamed, new Reader(turn.ToArray()));
execute.Decode(); execute.Process();
Check(streamed.PendingHammermanActions.Count == 2, "14102 must capture both adjacent actions");
Check(streamed.PendingHammermanActionCount == 2 && streamed.PendingHammermanLastTick == 140, "14102 records native ticks");
Check(streamed.PendingHammermanActions[0].Value<string>("payload").Length == 40 &&
    streamed.PendingHammermanActions[1].Value<string>("payload").Length == 32, "605 and 604 payload boundaries remain intact");
Check(streamed.Sent.Count == 1, "First 14102 in battle must not resend home data and interrupt defence");
// The native boolean following Seed is sendEndTurn's battle-end flag. Both
// empty running turns and a final flush containing actions must be handled.
void Turn(Device d, bool ended, int count)
{
    var bytes = new List<byte>();
    bytes.AddInt(143); bytes.AddInt(0); bytes.AddInt(0); bytes.Add(ended ? (byte)1 : (byte)0); bytes.AddInt(count);
    if (count == 1) foreach (int n in new[] { 605, 10, 20, 28000000, 0, 141 }) bytes.AddInt(n);
    var m = new ExecuteCommandsMessage(d, new Reader(bytes.ToArray()));
    m.Decode(); m.Process();
}
Turn(streamed, false, 0);
Check(streamed.Sent.Count == 1, "An empty running Hammerman turn must not send CanProceed");
Turn(streamed, true, 1);
Check(streamed.Sent.Count == 2 && streamed.Sent.Last().Identifier == 24117,
    $"A battle-end flush containing an action must enable Return (sent={streamed.Sent.Count}, id={streamed.Sent.Last().Identifier}, state={streamed.PlayerState})");
Turn(streamed, true, 0);
Check(streamed.Sent.Count == 3, "A repeated empty end flush must be acknowledged");
Check(HammermanLiveDefence.Finish(streamed, HammermanLiveDefence.Marker | 3, 1, 4200) &&
    streamed.Player.Avatar.HammermanStage == 4, "Streamed actions allow a confirmed win");
foreach (var input in new[] { Array.Empty<byte>(), Report(3, 1, 4200), Report(2, 1, 0), Report(2, 1, 99999), Report(2, 1, 10) })
{
    var d = Battle(2);
    HammermanLiveDefence.Capture(d, 605, Action(25));
    byte[] payload = input.Length == 0 ? new byte[1] : input;
    var home = new GoHomeMessage(d, new Reader(payload));
    home.Decode(); home.Process();
    Check(d.Player.Avatar.HammermanStage == 2, "Missing, stale or invalid result cannot advance");
}
var noActions = Battle(2);
Check(HammermanLiveDefence.Finish(noActions, HammermanLiveDefence.Marker | 2, 1, 4200), "Abort is consumed");
Check(noActions.Player.Avatar.HammermanStage == 2, "A report without live actions cannot win");
var poor = new Device();
poor.Player.Avatar.Resource_Resource1 = 43999;
new StartHammerManAttackMessage(poor, new Reader(Array.Empty<byte>())).Process();
Check(poor.Sent.Single().Identifier == 24116 && poor.Player.Avatar.Resource_Resource1 == 43999, "Insufficient gold fails without charging");
var complete = new Device();
complete.Player.Avatar.HammermanEventCompleted = true;
new StartHammerManAttackMessage(complete, new Reader(Array.Empty<byte>())).Process();
Check(complete.Sent.Single().Identifier == 24116 && complete.Player.Avatar.Resource_Resource1 == 1000000, "Completed events cannot charge or award stage seven again");
Console.WriteLine($"PASS: {checks} live defence packet and settlement checks (storage, CSV and avatar fixtures mocked)");
Directory.SetCurrentDirectory(Path.GetTempPath());
Directory.Delete(testDirectory, recursive: true);
