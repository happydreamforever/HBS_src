using System.Buffers.Binary;
using System.IO.Compression;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Text;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using UCS.Core;
using UCS.Core.Network;
using UCS.Helpers;
using UCS.Helpers.Binary;
using UCS.Logic;
using UCS.Logic.Clan;
using UCS.Logic.Manager;
using UCS.Packets;
using UCS.Packets.Messages.Client;
using UCS.Packets.Messages.Server;
using static UCS.Logic.Manager.CoopSpectateManager;

// Run from HBS_src after building the production server. Only the transport
// drain is paused: Processor still encodes and enqueues real production packets.
string root = Directory.GetCurrentDirectory();
string export = args.Length == 2 && args[0] == "--export" ? Path.GetFullPath(args[1]) : null;
string temp = Path.Combine(Path.GetTempPath(), "coop-spectate-" + Guid.NewGuid());
Directory.CreateDirectory(Path.Combine(temp, "Config"));
Directory.CreateDirectory(Path.Combine(temp, "Logs"));
Directory.CreateDirectory(Path.Combine(temp, "Saves"));
File.Copy(Path.Combine(root, "Config/test_values.json"), Path.Combine(temp, "Config/test_values.json"));
Directory.SetCurrentDirectory(temp);
ConfigurationManager.AppSettings = new Dictionary<string, string>
{
    ["LogLevel"] = "0", ["MaxOnlinePlayers"] = "200", ["spectateMock"] = "false", ["startDebugCommand"] = "false", ["enableBaseCommand"] = "true"
};

Directory.CreateDirectory("Gamefiles/csv");
foreach (string file in Directory.GetFiles(Path.Combine(root, "Gamefiles/csv")))
    File.Copy(file, Path.Combine("Gamefiles/csv", Path.GetFileName(file)));
Directory.CreateDirectory("Gamefiles/level/generate");
foreach (string file in Directory.GetFiles(Path.Combine(root, "Gamefiles/level/generate"), "*.json"))
    File.Copy(file, Path.Combine("Gamefiles/level/generate", Path.GetFileName(file)));
new CSVManager();
Resources.Gateway = (Gateway)RuntimeHelpers.GetUninitializedObject(typeof(Gateway));
var sockets = new List<Socket>();
var opened = new List<LiveSession>();
int checks = 0;
void Check(bool ok, string why) { if (!ok) throw new Exception(why); checks++; }
byte[] Words(params int[] values)
{
    byte[] result = new byte[values.Length * 4];
    for (int i = 0; i < values.Length; i++) BinaryPrimitives.WriteInt32BigEndian(result.AsSpan(i * 4), values[i]);
    return result;
}
Device Client(long allianceId)
{
    var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
    sockets.Add(socket);
    var device = new Device(socket) { Player = new Level(), SendChainActive = true, FirstExecuteCommandsProcessed = true };
    device.Player.Avatar.AllianceId = allianceId;
    device.Player.Avatar.UserID = sockets.Count;
    device.Player.Avatar.AvatarName = "Spectator 雪";
    device.Player.Client = device;
    AllianceManager.Get(allianceId)?.Members.Add(new AllianceMember { AvatarId = device.Player.Avatar.UserID, Name = device.Player.Avatar.AvatarName });
    return device;
}
Device Combatant(Alliance alliance, string name)
{
    Device d = Client(alliance.AllianceId);
    long id = d.Player.Avatar.UserID;
    Directory.CreateDirectory("Saves/pp"); Directory.CreateDirectory("Saves/level");
    var pp = JObject.Parse(File.ReadAllText(Path.Combine(root, "Gamefiles/starting_pp.json")));
    pp["PlayerID"] = id; pp["PlayerName"] = name;
    File.WriteAllText($"Saves/pp/{id}.json", pp.ToString());
    var home = (HomeBaseManager)RuntimeHelpers.GetUninitializedObject(typeof(HomeBaseManager));
    home.jsonObject = JObject.Parse(File.ReadAllText(Path.Combine(root, "Gamefiles/level/starting_home.json")));
    home.UserID = id; home.HomeBaseFilePath = $"Saves/level/{id}.json";
    File.WriteAllText(home.HomeBaseFilePath, home.jsonObject.ToString());
    home.Avatar = d.Player.Avatar; d.Player.homeBaseManager = home;
    d.Player.Avatar.homeBaseManager = home;
    d.Player.Avatar.LoadFromJSONHBSimple(id, "test");
    d.Player.Avatar.AvatarName = name; d.Player.Avatar.AllianceId = alliance.AllianceId;
    d.Player.Avatar.BoatsInfo[0].Data = 4000000; d.Player.Avatar.BoatsInfo[0].Value = 2;
    d.PlayerState = UCS.Logic.Enums.State.LOGGED;
    return d;
}
void Attack(Device d, int index)
{
    var message = new AttackCoopBaseMessage(d, new Reader(Words(index))); message.Decode(); message.Process();
}
void Turn(Device d, int tick, bool end, int count, byte[] commands)
{
    var message = new ExecuteCommandsMessage(d, new Reader(Words(tick, 0, 0).Concat(new[] { (byte)(end ? 1 : 0) }).Concat(Words(count)).Concat(commands).ToArray()));
    message.Decode(); message.Process();
}
Message[] Drain(Device d)
{
    var result = new List<Message>();
    while (d.PendingSends.TryDequeue(out Message msg)) result.Add(msg);
    return result.ToArray();
}
Alliance Team(string name)
{
    var alliance = AllianceManager.Create(name, "", 0, 0, 0, false, new AllianceMember { AvatarId = 100, Name = name, Role = 2 });
    alliance.CoopMission = new CoopMissionState
    {
        MissionId = 2,
        Bases = new List<CoopBase>
        {
            new CoopBase { BaseId = 101, TileIndex = 11, Name = "Harbor", LevelJson = "{\"buildings\":[],\"seed\":17}" },
            new CoopBase { BaseId = 202, TileIndex = 22, Name = "Factory", LevelJson = "{\"buildings\":[],\"seed\":23}" }
        }
    };
    return alliance;
}
LiveSession Open(Alliance team, int index, Device attacker = null, bool replace = true)
{
    var b = team.CoopMission.Bases[index];
    var recording = new CoopReplayManager.Recording
    {
        AllianceId = team.AllianceId, BaseId = b.BaseId, BaseName = b.Name,
        LevelJson = b.LevelJson, BaseLevelFile = "layout/harbor.level",
        AttackerJson = new JObject { ["name"] = "Attacker 雪" }
    };
    var session = CreateSession(team.AllianceId, b.BaseId, b, recording, attacker, "Attacker 雪", replace);
    if (attacker != null && session != null) { attacker.PendingBattleIsCoop = true; attacker.PendingCoopRecording = recording; }
    if (session != null) opened.Add(session);
    return session;
}
JObject DecodeHeader(LiveReplayHeaderMessage message, int count, int end)
{
    byte[] bytes = message.Data.ToArray();
    Check(bytes[0] == 3, "24118 optional/compressed flags must share one byte (native readBoolean)");
    int compressedLength = BinaryPrimitives.ReadInt32BigEndian(bytes.AsSpan(1)) - 4;
    int rawLength = BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(5));
    using var compressed = new MemoryStream(bytes, 9, compressedLength);
    using var zlib = new ZLibStream(compressed, CompressionMode.Decompress);
    using var raw = new MemoryStream(); zlib.CopyTo(raw);
    Check(raw.Length == rawLength, "24118 UTF-8 length and zlib payload disagree");
    var json = JObject.Parse(Encoding.UTF8.GetString(raw.ToArray()));
    int p = 9 + compressedLength;
    Check(BinaryPrimitives.ReadInt32BigEndian(bytes.AsSpan(p)) == end &&
          BinaryPrimitives.ReadInt32BigEndian(bytes.AsSpan(p + 4)) == end, "24118 initial stream/mode ticks");
    Check(BinaryPrimitives.ReadInt32BigEndian(bytes.AsSpan(p + 8)) == count, "24118 raw command count");
    Check(((JArray)json["cmd"]).Count == 0, "header JSON would execute backlog twice");
    return json;
}
try
{
    var team = Team("First"); var other = Team("Second");
    var viewer = Client(team.AllianceId); var owner = Client(team.AllianceId);
    var first = Open(team, 0, owner);
    Check(first.CoopBase.AttackerName == "Attacker 雪", "attack marker missing");
    Check(first.CoopBase.Clone().AttackerName == "Attacker 雪", "base snapshots lost attack marker");
    Check(!JsonConvert.SerializeObject(first.CoopBase).Contains("AttackerName"), "runtime marker persisted");
    Check(BinaryPrimitives.ReadInt32BigEndian(first.CoopBase.Encode.AsSpan(24)) == Encoding.UTF8.GetByteCount("Attacker 雪"), "base marker wire string");
    new MessageFactory();
    Check(MessageFactory.Messages[15004] == typeof(CoopRequestLiveReplayMessage) &&
          MessageFactory.Messages[15005] == typeof(CoopStopLiveReplayMessage), "15004/15005 registrations");
    var join = new CoopRequestLiveReplayMessage(viewer, new Reader(Words(11))); join.Decode(); join.Process();
    var initial = (LiveReplayHeaderMessage)Drain(viewer).Single();
    var header = DecodeHeader(initial, 0, 0);
    Check(header.Value<string>("base_level") == "layout/harbor.level" && header.Value<int>("end_tick") == LiveEndTickSlack, "native terrain/live duration");
    for (int i = 0; i < 15; i++) { Join(viewer, 101); Drain(viewer); }
    Check(first.Spectators.Count == 1, "repeated joins consumed slots");
    Join(Client(other.AllianceId), 101);
    var foreign = Client(other.AllianceId); Join(foreign, 101);
    Check(((LiveReplayFailedMessage)Drain(foreign).Single()).Reason == 1, "cross-alliance subscription accepted");
    Join(owner, 101);
    Check(((LiveReplayFailedMessage)Drain(owner).Single()).Reason == 0, "attacker spectated own battle");
    var fighting = Client(team.AllianceId); fighting.PlayerState = UCS.Logic.Enums.State.IN_BATTLE;
    // Encode the refusal directly afterwards; the battle-state client has no
    // negotiated sodium keys, so test its membership rather than encryption.
    Join(fighting, 101); Check(!first.Spectators.Contains(fighting), "fighting player admitted");
    var missing = new CoopRequestLiveReplayMessage(viewer, new Reader(Array.Empty<byte>())); missing.Decode(); missing.Process();
    Check(((LiveReplayFailedMessage)Drain(viewer).Single()).Reason == 1, "truncated join silently selected base zero");
    var invalid = Client(team.AllianceId); Join(invalid, -500);
    Check(((LiveReplayFailedMessage)Drain(invalid).Single()).Reason == 1, "unknown base accepted");

    byte[] deploy = Words(12739, 30061, 28000000, 0, 120);
    byte[] spell = Words(12739, 30061, 26000003, 180);
    var actions = new List<RawCommand>
    {
        new() { Type = 605, Payload = deploy, SubTick = 120 },
        new() { Type = 604, Payload = spell, SubTick = 180 }
    };
    ForwardTurn(owner, 240, actions);
    var batch = (LiveReplayDataMessage)Drain(viewer).Single();
    Check(batch.Commands.Count == 2 && batch.StreamEndSubtick == 240, "turn streamed before all actions were available");
    Check(batch.Data.SequenceEqual(Words(240, 2, 605).Concat(deploy).Concat(Words(604)).Concat(spell)), "24119 raw bytes gained length prefixes or changed order");
    Advance(owner, 360);
    var idle = (LiveReplayDataMessage)Drain(viewer).Single();
    Check(idle.Data.SequenceEqual(Words(360, 0)), "idle turns did not advance live replay");
    Advance(owner, 120); Check(Drain(viewer).Length == 0, "stream clock regressed");
    var second = Open(team, 1);
    Join(viewer, 202); Drain(viewer);
    Check(first.Spectators.Count == 0 && second.Spectators.Count == 1, "device subscribed to two battles");
    StreamCommand(first, 420, 606, Words(420)); Check(Drain(viewer).Length == 0, "old battle pushed after switch");
    new CoopStopLiveReplayMessage(viewer, new Reader(Array.Empty<byte>())).Process();
    StreamCommand(second, 120, 606, Words(120));
    Check(second.Spectators.Count == 0 && Drain(viewer).Length == 0, "15005 did not unsubscribe");

    var watchers = new List<Device>();
    for (int i = 0; i < MaxSpectators; i++) { var d = Client(team.AllianceId); watchers.Add(d); Join(d, 202); Drain(d); }
    Join(watchers[0], 202); Check(Drain(watchers[0]).Single() is LiveReplayHeaderMessage, "full session rejected its current spectator");
    Join(viewer, 202); Check(((LiveReplayFailedMessage)Drain(viewer).Single()).Reason == 2, "slot cap/failure reason");
    OnDeviceGone(watchers[0]); Join(viewer, 202); Drain(viewer);
    Check(second.Spectators.Count == MaxSpectators, "disconnect failed to release a slot");
    viewer.Player.Avatar.AllianceId = other.AllianceId;
    StreamCommand(second, 240, 606, Words(240));
    Check(Drain(viewer).Single() is LiveReplayFailedMessage && !second.Spectators.Contains(viewer), "alliance change kept a live subscription");
    viewer.Player.Avatar.AllianceId = team.AllianceId;

    var replacement = Open(team, 1, owner);
    Check(!IsActive(first) && !IsActive(second) && first.CoopBase.AttackerName == null, "replacement left prior base marked or active");
    Check(first.Spectators.Count == 0 && second.Spectators.Count == 0, "replacement retained stale recipients");
    CloseSession(second, "late mock stop");
    Check(replacement.CoopBase.AttackerName != null, "old session shutdown cleared replacement marker");
    StreamCommand(second, 999, 606, Words(999)); Check(second.Commands.Count == 0, "closed session still accepted commands");
    Check(Open(team, 1, replace: false) == null && IsActive(replacement), "mock superseded a real attacker");
    Finish(null); Forward(null, 999, 606, Words(999));
    Check(IsActive(replacement), "null device accidentally owned a mock");
    OnDeviceGone(owner);
    Check(!IsActive(replacement) && replacement.CoopBase.AttackerName == null, "attacker disconnect left a zombie marker");

    var longBattle = Open(team, 0);
    for (int i = 1; i <= 1025; i++) StreamCommand(longBattle, i * 60, 606, Words(i * 60));
    Join(viewer, 101);
    Message[] backlog = Drain(viewer);
    Check(backlog.Length == 3 && backlog[0] is LiveReplayHeaderMessage, "late backlog header/order");
    DecodeHeader((LiveReplayHeaderMessage)backlog[0], 512, 61500);
    Check(((LiveReplayDataMessage)backlog[1]).Commands.Count == 512 && ((LiveReplayDataMessage)backlog[2]).Commands.Count == 1, "backlog exceeded 512-command client cap");
    int commandNumber = 0;
    foreach (Message message in backlog)
    {
        var commands = message is LiveReplayHeaderMessage h ? h.Commands : ((LiveReplayDataMessage)message).Commands;
        foreach (var command in commands)
        {
            commandNumber++;
            if (BinaryPrimitives.ReadInt32BigEndian(command.Payload) != commandNumber * 60) throw new Exception("backlog lost, duplicated or reordered commands");
        }
    }
    Check(commandNumber == 1025, "incomplete backlog");
    Leave(viewer);
    for (int round = 0; round < 20; round++)
    {
        using var ready = new Barrier(2);
        Task joinTask = Task.Run(() => { ready.SignalAndWait(); Join(viewer, 101); });
        Task pushTask = Task.Run(() => { ready.SignalAndWait(); StreamCommand(longBattle, 62000 + round, 606, Words(62000 + round)); });
        Task.WaitAll(joinTask, pushTask);
        Message[] ordered = Drain(viewer);
        Check(ordered[0] is LiveReplayHeaderMessage, "concurrent stream arrived before 24118");
        Leave(viewer);
    }
    CloseSession(longBattle, "test complete");
    Check(BinaryPrimitives.ReadInt32BigEndian(longBattle.CoopBase.Encode.AsSpan(24)) == -1, "closed marker must encode null, not empty string");

    ConfigurationManager.AppSettings["coopReplayBaseLevel"] = "layout/playerbase.level";
    var terrainRecording = new CoopReplayManager.Recording { BaseLevelFile = "layout/factory.level" };
    Check(CoopReplayManager.BuildReplayJson(terrainRecording).Value<string>("base_level") == "layout/playerbase.level", "real replay ignored terrain policy");
    File.WriteAllText("Saves/coop_replays.json", "{\"replays\":{\"7\":{\"json\":{\"base_level\":\"layout/harbor.level\",\"cmd\":[]}}}}");
    Check(CoopReplayManager.TryLoadReplay(7, out string stored) && JObject.Parse(stored).Value<string>("base_level") == "layout/playerbase.level", "stored replay ignored current terrain policy");
    ConfigurationManager.AppSettings["coopReplayBaseLevel"] = "";
    Check(CoopReplayManager.BuildReplayJson(terrainRecording).Value<string>("base_level") == "layout/factory.level", "empty terrain override lost native terrain");

    // Real ExecuteCommands decode/capture/stream, including an idle turn.
    var live = Open(team, 0, owner); owner.PendingBattleIsCoop = true; owner.PendingCoopRecording = live.Recording;
    new CommandFactory(); Join(viewer, 101); Drain(viewer);
    byte[] turn = Words(600, 0, 0).Concat(new byte[] { 0 }).Concat(Words(2, 605)).Concat(deploy).Concat(Words(604)).Concat(spell).ToArray();
    var execute = new ExecuteCommandsMessage(owner, new Reader(turn)); execute.Decode(); execute.Process();
    var forwarded = (LiveReplayDataMessage)Drain(viewer).Single();
    Check(forwarded.Commands.Count == 2 && live.Recording.Commands.Count == 2, "production turn did not record and forward both actions");
    var emptyTurn = new ExecuteCommandsMessage(owner, new Reader(Words(720, 0, 0).Concat(new byte[] { 0 }).Concat(Words(0)).ToArray()));
    emptyTurn.Decode(); emptyTurn.Process();
    Check(((LiveReplayDataMessage)Drain(viewer).Single()).Data.SequenceEqual(Words(720, 0)), "production idle turn not forwarded");
    Finish(owner);
    Check(((LiveReplayDataMessage)Drain(viewer).Single()).Data.SequenceEqual(Words(1320, 1, 603, 720)),
          "finishing a real battle omitted the terminal command");
    Check(!IsActive(live) && live.Spectators.Count == 0, "real finish kept spectators attached");
    var endFromClient = Open(team, 0, owner); owner.PendingCoopRecording = endFromClient.Recording;
    Join(viewer, 101); Drain(viewer);
    byte[] endTurn = Words(780, 0, 0).Concat(new byte[] { 1 }).Concat(Words(1, 603, 780)).ToArray();
    var endExecute = new ExecuteCommandsMessage(owner, new Reader(endTurn)); endExecute.Decode(); endExecute.Process();
    Check(((LiveReplayDataMessage)Drain(viewer).Single()).Data.SequenceEqual(Words(1380, 1, 603, 780)),
          "terminal command and playable retreat tail were not sent together");
    Finish(owner); Finish(owner);
    Check(Drain(viewer).Length == 0 && !IsActive(endFromClient), "GoHome duplicated an already streamed ending");
    owner.PendingBattleIsCoop = false;
    ResourcesManager.m_vInMemoryLevels[viewer.Player.Avatar.UserID] = viewer.Player;
    var broadcast = Open(team, 0);
    Message[] status = Drain(viewer);
    Check(status.Select(m => (int)m.Identifier).SequenceEqual(new[] { 24165, 24166 }), "session open did not push base and mission status");
    Check(BinaryPrimitives.ReadInt32BigEndian(status[0].Data.ToArray().AsSpan(24)) > 0, "open broadcast lost attacker marker");
    CloseSession(broadcast, "broadcast test"); status = Drain(viewer);
    Check(status.Select(m => (int)m.Identifier).SequenceEqual(new[] { 24165, 24166 }) &&
          BinaryPrimitives.ReadInt32BigEndian(status[0].Data.ToArray().AsSpan(24)) == -1, "close broadcast failed to clear marker");
    ResourcesManager.m_vInMemoryLevels.Clear();

    CoopSpectateMock.OnClientUp(viewer);
    Check(team.CoopMission.Bases.All(b => b.AttackerName == null), "mock started while disabled");
    var savedCargo = new List<UCS.Logic.DataSlot> { new(4000008, 20) };
    viewer.Player.Avatar.BoatsInfo = savedCargo;
    ConfigurationManager.AppSettings["spectateMock"] = "true";
    Task.WaitAll(Enumerable.Range(0, 8).Select(_ => Task.Run(() => CoopSpectateMock.OnClientUp(viewer))).ToArray());
    Check(team.CoopMission.Bases.All(b => b.AttackerName == "MockAttacker"), "mock did not cover every base");
    var otherViewer = Client(other.AllianceId); CoopSpectateMock.OnClientUp(otherViewer);
    Check(other.CoopMission.Bases.All(b => b.AttackerName == "MockAttacker"), "one alliance blocked another alliance's mock");
    Thread.Sleep(2100);
    var waitingMock = typeof(CoopSpectateMock).GetField("Sessions", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!
        .GetValue(null) as List<LiveSession>;
    Check(waitingMock.All(session => session.Commands.Count == 0 && session.StreamEndSubtick == 0), "unwatched mock consumed its test duration");
    Join(viewer, 101); var mockHeader = DecodeHeader((LiveReplayHeaderMessage)Drain(viewer).Single(), 0, 0);
    Check(mockHeader.Value<string>("base_level") == "layout/harbor.level", "mock terrain does not match coop layout");
    Check(((JArray)mockHeader["attacker"]["units"]).Count == 8 &&
          mockHeader["attacker"]["units"].Take(4).All(unit => unit.Value<int>("id") == 4000000 && unit.Value<int>("cnt") == 2),
          "mock inherited unaffordable saved cargo");
    Check(ReferenceEquals(viewer.Player.Avatar.BoatsInfo, savedCargo) && savedCargo[0].Data == 4000008 && savedCargo[0].Value == 20,
          "mock changed the tester's live army");
    Check(SpinWait.SpinUntil(() => !viewer.PendingSends.IsEmpty, 5000), "mock worker did not stream a command");
    var mockDeploy = ((LiveReplayDataMessage)Drain(viewer).First()).Commands.Single();
    Check(mockDeploy.Type == 605 && mockDeploy.Payload.SequenceEqual(Words(28928, 45824, 28000000, 0, 120)), "mock deploy ship id/terrain coordinates/subtick regressed");
    var oldBases = other.CoopMission.Bases.ToList();
    other.CoopMission.Bases.Clear();
    CoopSpectateMock.OnClientUp(otherViewer);
    Check(oldBases.All(b => b.AttackerName == null), "operation removal left old mock markers");
    var real = Open(team, 0, owner);
    CoopSpectateMock.Stop("regression test");
    Check(IsActive(real) && real.CoopBase.AttackerName == "Attacker 雪" && other.CoopMission.Bases.All(b => b.AttackerName == null), "stopping mocks cleared real attacker or left markers");
    Finish(owner);
    var manualRecording = CoopSpectateMock.CreateRecording(team, team.CoopMission.Bases[0], viewer.Player.Avatar, null);
    var manual = CreateSession(team.AllianceId, 101, team.CoopMission.Bases[0], manualRecording, null, "Manual mock");
    opened.Add(manual);
    Join(viewer, 101); Drain(viewer);
    for (int step = 0; step < 14; step++) CoopSpectateMock.StreamScriptStep(manual, step);
    Message[] script = Drain(viewer);
    Check(script.Length == 14 && manual.Commands.Count == 4 && manual.StreamEndSubtick == 1680,
          "mock repeated actions or stopped advancing after its initial deploys");
    var mockBoats = manual.Commands.Select(c => BinaryPrimitives.ReadInt32BigEndian(c.Payload.AsSpan(12))).ToArray();
    Check(manual.Commands.All(c => c.Type == 605) && mockBoats.SequenceEqual(new[] { 0, 1, 2, 3 }),
          "mock replay would execute duplicate boats or unavailable abilities");
    Check(script.Cast<LiveReplayDataMessage>().Skip(4).All(message => message.Commands.Count == 0), "idle mock updates contain actions");
    Check(manualRecording.AttackerJson.Value<int>("hero") == 0 && ((JArray)manualRecording.AttackerJson["hero_ability_upgrades"]).Count == 0,
          "mock script/hero snapshot mismatch");
    var factoryBase = team.CoopMission.Bases[1]; factoryBase.LevelFile = "level/generate/factory_1.json";
    var factoryRecording = CoopSpectateMock.CreateRecording(team, factoryBase, viewer.Player.Avatar, null);
    Check(factoryRecording.BaseLevelFile == "layout/factory.level" && factoryRecording.LevelJson == factoryBase.LevelJson,
          "factory terrain/layout pairing lost");
    Check(CoopSpectateMock.TryGetDeployPoint(factoryRecording.BaseLevelFile, out int factoryX, out int factoryY) && factoryX == 42752 && factoryY == 28928,
          "factory landing point does not match native terrain");
    Check(!CoopSpectateMock.TryGetDeployPoint("layout/unknown.level", out _, out _), "unknown terrain silently received an invalid landing");
    ResourcesManager.m_vInMemoryLevels[viewer.Player.Avatar.UserID] = viewer.Player;
    CoopSpectateMock.StreamScriptStep(manual, 14);
    Message[] ending = Drain(viewer);
    Check(ending.Select(m => (int)m.Identifier).SequenceEqual(new[] { 24119, 24165, 24166 }),
          "battle end was missing or sent after marker cleanup");
    Check(ending[0].Data.SequenceEqual(Words(2400, 1, 603, 1800)), "mock did not retreat at 30 seconds with 10 seconds of playable retreat time");
    Check(!IsActive(manual) && manual.CoopBase.AttackerName == null && manual.Spectators.Count == 0,
          "completed mock kept its marker, session or recipients");
    CoopSpectateMock.StreamScriptStep(manual, 15); FinishSession(manual, 9999, "repeated end");
    Check(Drain(viewer).Length == 0 && manual.StreamEndSubtick == 2400, "completed mock kept streaming or ended twice");
    Join(viewer, 101);
    Check(((LiveReplayFailedMessage)Drain(viewer).Single()).Reason == 1, "completed mock remained joinable");
    ResourcesManager.m_vInMemoryLevels.Clear();
    var cancelledScout = Open(team, 0, owner);
    Join(viewer, 101); Drain(viewer); Finish(owner);
    Check(Drain(viewer).Single() is LiveReplayFailedMessage && cancelledScout.StreamEndSubtick == 0 && !IsActive(cancelledScout),
          "cancelled preparation did not release the waiting viewer");

    // Actual attack admission and 24133 encoding, with the real production
    // avatar, roster, command handler, recorder and transport queue. No mock.
    ConfigurationManager.AppSettings["spectateMock"] = "false";
    var realTeam = Team("Real operation");
    realTeam.CoopMission.Bases = CoopMissionCatalog.CreateBases(2);
    var realTarget = realTeam.CoopMission.Bases.First(b => b.State != 2);
    var attackerA = Combatant(realTeam, "Real attacker A");
    var attackerB = Combatant(realTeam, "Real attacker B");
    var memberA = Client(realTeam.AllianceId); var memberB = Client(realTeam.AllianceId);
    ResourcesManager.m_vInMemoryLevels[memberA.Player.Avatar.UserID] = memberA.Player;
    ResourcesManager.m_vInMemoryLevels[memberB.Player.Avatar.UserID] = memberB.Player;
    using (var start = new Barrier(2))
        Task.WaitAll(Task.Run(() => { start.SignalAndWait(); Attack(attackerA, realTarget.BaseId); }),
                     Task.Run(() => { start.SignalAndWait(); Attack(attackerB, realTarget.TileIndex); }));
    var actualOwner = attackerA.PendingBattleIsCoop ? attackerA : attackerB;
    var refused = actualOwner == attackerA ? attackerB : attackerA;
    Check(actualOwner.PendingBattleIsCoop && !refused.PendingBattleIsCoop, "simultaneous real attackers both acquired the base (or neither started)");
    var load = Drain(actualOwner).OfType<NpcDataMessage>().Single();
    Check(Drain(refused).Single() is AttackCoopBaseFailedMessage && refused.PlayerState == UCS.Logic.Enums.State.LOGGED,
          "busy-base rejection changed the second attacker's state");
    var rec = actualOwner.PendingCoopRecording;
    Check(rec != null && rec.LevelJson == load.EncodedLevelJson && realTarget.AttackerName == actualOwner.Player.Avatar.AvatarName,
          "real attack lost its recording, exact layout or actual attacker marker");
    Check(Drain(memberA).Select(m => (int)m.Identifier).SequenceEqual(new[] { 24165, 24166 }) &&
          Drain(memberB).Select(m => (int)m.Identifier).SequenceEqual(new[] { 24165, 24166 }), "all members were not notified of the real attack");
    Join(memberA, realTarget.BaseId); var attackHeader = (LiveReplayHeaderMessage)Drain(memberA).Single();
    JObject realJson = DecodeHeader(attackHeader, 0, 0);
    if (export != null)
    {
        Directory.CreateDirectory(export);
        File.WriteAllBytes(Path.Combine(export, "real-team-24118.bin"), attackHeader.Data.ToArray());
    }
    Check(realJson["attacker"].Value<string>("name") == actualOwner.Player.Avatar.AvatarName &&
          realJson["attacker"].Value<long>("hid") == actualOwner.Player.Avatar.UserID &&
          JToken.DeepEquals(realJson["level"]["buildings"], JObject.Parse(load.EncodedLevelJson)["buildings"]), "header did not snapshot the real army/base");
    var forgedMember = Client(realTeam.AllianceId);
    realTeam.Members.RemoveAll(m => m.AvatarId == forgedMember.Player.Avatar.UserID);
    Join(forgedMember, realTarget.BaseId);
    Check(Drain(forgedMember).Single() is LiveReplayFailedMessage, "stale avatar alliance id bypassed roster authorization");
    Attack(forgedMember, realTarget.BaseId);
    Check(Drain(forgedMember).Single() is AttackCoopBaseFailedMessage, "non-member could attack the team's base");
    Turn(actualOwner, 120, false, 1, Words(605).Concat(Words(28928, 45824, 28000000, 0, 120)).ToArray());
    Check(Drain(memberA).OfType<LiveReplayDataMessage>().Single().Commands.Single().Type == 605 && rec.Commands.Count == 1,
          "real attacker action did not feed the existing member");
    Join(memberB, realTarget.TileIndex); var late = (LiveReplayHeaderMessage)Drain(memberB).Single();
    DecodeHeader(late, 1, 120);
    Check(late.Commands.Single().Type == 605, "late member did not receive the real backlog");
    Turn(actualOwner, 240, false, 0, Array.Empty<byte>());
    Check(Drain(memberA).OfType<LiveReplayDataMessage>().Single().Data.SequenceEqual(Words(240, 0)) &&
          Drain(memberB).OfType<LiveReplayDataMessage>().Single().Data.SequenceEqual(Words(240, 0)), "real idle time did not reach both viewers");
    Turn(actualOwner, 270, false, 1, Words(585, 2563, 270));
    Check(Drain(memberA).Single().Data.SequenceEqual(Words(270, 0)) && Drain(memberB).Single().Data.SequenceEqual(Words(270, 0)) &&
          rec.Commands.Count == 1, "home/mission command was included in the battle replay");
    int recordedBefore = rec.Commands.Count;
    Turn(actualOwner, 300, false, 2, Words(604).Concat(spell).Concat(Words(999999)).ToArray());
    Check(rec.Commands.Count == recordedBefore && Drain(memberA).Length == 0 && Drain(memberB).Length == 0,
          "partially decoded turn contaminated live or stored replay");
    Turn(actualOwner, 360, false, 1, Words(604).Concat(spell).Concat(Words(99)).ToArray());
    Check(rec.Commands.Count == recordedBefore && Drain(memberA).Length == 0, "trailing turn bytes were accepted");
    Turn(actualOwner, 360, false, -1, Array.Empty<byte>());
    Turn(actualOwner, 360, false, 401, Array.Empty<byte>());
    Check(rec.Commands.Count == recordedBefore && Drain(memberA).Length == 0, "invalid command counts changed the replay");
    Turn(actualOwner, 420, true, 1, Words(603, 420));
    foreach (Device member in new[] { memberA, memberB })
    {
        Message[] endPackets = Drain(member);
        Check(endPackets.Select(m => (int)m.Identifier).SequenceEqual(new[] { 24119, 24165, 24166 }) &&
              endPackets[0].Data.SequenceEqual(Words(1020, 1, 603, 420)), "real terminal action/retreat/marker ordering failed");
        if (export != null) File.WriteAllBytes(Path.Combine(export, "real-team-end-24119.bin"), endPackets[0].Data.ToArray());
    }
    Check(Drain(actualOwner).OfType<CanProceedMessage>().Count() == 1 && realTarget.AttackerName == null,
          "real end flush was not acknowledged or base stayed busy");
    Turn(actualOwner, 480, false, 1, Words(604).Concat(spell).ToArray());
    Check(rec.Commands.Count == 1 && rec.LastSubTick == 420 && Drain(memberA).Length == 0,
          "post-combat commands changed a finished live/stored replay");
    // GoHome finalizes the recorded battle once, without replaying its ending.
    var homeMessage = new GoHomeMessage(actualOwner, new Reader(new byte[] { 0 })); homeMessage.Decode(); homeMessage.Process();
    Check(!actualOwner.PendingBattleIsCoop && actualOwner.PendingCoopRecording == null &&
          actualOwner.PlayerState == UCS.Logic.Enums.State.LOGGED && File.Exists("Saves/coop_replays.json"), "real GoHome did not finalize the recording and pending state");
    Check(Drain(memberA).OfType<LiveReplayDataMessage>().Count() == 0 && Drain(memberB).OfType<LiveReplayDataMessage>().Count() == 0,
          "GoHome sent another ending to the spectators");
    Attack(refused, realTarget.BaseId); Drain(refused); Drain(memberA); Drain(memberB);
    Check(refused.PendingBattleIsCoop, "finished base did not become available for another member");
    Join(memberA, realTarget.BaseId); Drain(memberA);
    Turn(refused, 120, false, 1, Words(605).Concat(deploy).ToArray()); Drain(memberA);
    OnDeviceGone(refused);
    Message[] disconnected = Drain(memberA);
    Check(disconnected[0].Data.SequenceEqual(Words(720, 1, 603, 120)) && realTarget.AttackerName == null,
          "disconnected real attacker left the spectator frozen or the base busy");
    Join(memberB, realTarget.BaseId);
    Check(Drain(memberB).OfType<LiveReplayFailedMessage>().Count() == 1, "disconnected battle stayed joinable");
    ResourcesManager.m_vInMemoryLevels.Clear();

    var independent = Team("Parallel real battles");
    independent.CoopMission.Bases = CoopMissionCatalog.CreateBases(2);
    var targetA = independent.CoopMission.Bases[0]; var targetB = independent.CoopMission.Bases[1];
    var fighterA = Combatant(independent, "Parallel A"); var fighterB = Combatant(independent, "Parallel B");
    var watchA = Client(independent.AllianceId); var watchB = Client(independent.AllianceId);
    Attack(fighterA, targetA.BaseId); Attack(fighterB, targetB.BaseId);
    Check(fighterA.PendingBattleIsCoop && fighterB.PendingBattleIsCoop && targetA.AttackerName != null && targetB.AttackerName != null,
          "independent real bases blocked each other");
    Drain(fighterA); Drain(fighterB);
    Join(watchA, targetA.BaseId); Join(watchB, targetB.BaseId); Drain(watchA); Drain(watchB);
    Turn(fighterA, 120, false, 1, Words(605).Concat(deploy).ToArray());
    Check(Drain(watchA).Single() is LiveReplayDataMessage && Drain(watchB).Length == 0, "real battle A leaked into battle B");
    Turn(fighterB, 120, false, 1, Words(605).Concat(deploy).ToArray());
    Check(Drain(watchB).Single() is LiveReplayDataMessage && Drain(watchA).Length == 0, "real battle B leaked into battle A");
    Turn(fighterA, 240, true, 0, Array.Empty<byte>());
    Check(Drain(watchA).Single().Data.SequenceEqual(Words(840, 1, 603, 240)) &&
          Drain(fighterA).OfType<CanProceedMessage>().Count() == 1 && targetA.AttackerName == null && targetB.AttackerName != null,
          "end flush without 603 failed to end only its own real battle");
    fighterB.ClearPendingBattle(); // e.g. attacker scouts another island
    Join(watchB, targetB.BaseId);
    Message[] abandoned = Drain(watchB);
    Check(abandoned.OfType<LiveReplayDataMessage>().Count() == 1 && abandoned.OfType<LiveReplayFailedMessage>().Count() == 1 &&
          targetB.AttackerName == null, "cleared attacker battle state left a stale session or joinable base");

    var retry = Combatant(independent, "Retry after encoding failure");
    File.Move("Config/test_values.json", "Config/test_values.backup");
    try { Attack(retry, targetA.BaseId); }
    finally { File.Move("Config/test_values.backup", "Config/test_values.json"); }
    Check(Drain(retry).Single() is AttackCoopBaseFailedMessage && !retry.PendingBattleIsCoop &&
          retry.PendingCoopRecording == null && retry.PlayerState == UCS.Logic.Enums.State.LOGGED && targetA.AttackerName == null,
          "failed battlefield send left an armed attack or busy marker");
    Attack(retry, targetA.BaseId); Drain(retry);
    Check(retry.PendingBattleIsCoop && targetA.AttackerName != null, "failed admission prevented retry");
    Join(watchA, targetA.BaseId); Drain(watchA); OnDeviceGone(retry);
    Check(Drain(watchA).Single() is LiveReplayFailedMessage && targetA.AttackerName == null,
          "preparation disconnect injected an unplayable retreat instead of releasing the viewer");

    var removedOwner = Combatant(independent, "Removed during battle");
    Attack(removedOwner, targetA.BaseId); Drain(removedOwner); Join(watchA, targetA.BaseId); Drain(watchA);
    Turn(removedOwner, 120, false, 1, Words(605).Concat(deploy).ToArray()); Drain(watchA);
    independent.Members.RemoveAll(m => m.AvatarId == removedOwner.Player.Avatar.UserID);
    Turn(removedOwner, 240, false, 0, Array.Empty<byte>());
    Check(Drain(watchA).Single().Data.SequenceEqual(Words(720, 1, 603, 120)) && targetA.AttackerName == null,
          "removed attacker's battle kept streaming to the old team");
    if (export != null)
    {
        Directory.CreateDirectory(export);
        Directory.CreateDirectory("Saves/pp");
        File.Copy(Path.Combine(root, "bin/Release/net48/Saves/pp/100026.json"), "Saves/pp/100026.json");
        File.Copy(Path.Combine(root, "bin/Release/net48/Config/alliances.json"), "Config/alliances.json", true);
        typeof(AllianceManager).GetField("_alliances", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!.SetValue(null, null);
        var realHome = (HomeBaseManager)RuntimeHelpers.GetUninitializedObject(typeof(HomeBaseManager));
        realHome.jsonObject = JObject.Parse(File.ReadAllText(Path.Combine(root, "bin/Release/net48/Saves/level/100026.json")));
        var realAvatar = new ClientAvatar { homeBaseManager = realHome };
        realAvatar.LoadFromJSONHBSimple(100026L, "fixture");
        realHome.Avatar = realAvatar;
        SaveSanitizer.SanitizeHomeBase(realHome.jsonObject, 100026L);
        Check(realAvatar.AvatarName == "kkk" && realAvatar.AllianceId == 1, "kkk fixture did not load its real identity/membership");
        Check(AllianceManager.TryGetCoopBase(realAvatar.AllianceId, 1, out Alliance realAlliance, out CoopBase realBase), "kkk fixture has no coop base");
        Check(!string.IsNullOrEmpty(realBase.LevelJson), "production coop layout fallback returned an empty level");
        var realDevice = Client(realAvatar.AllianceId);
        realDevice.Player.Avatar = realAvatar;
        realDevice.Player.homeBaseManager = realHome;
        CoopReplayManager.Begin(realDevice, realAlliance, realBase);
        ConfigurationManager.AppSettings["coopReplayBaseLevel"] = "";
        JObject realHeader = CoopReplayManager.BuildLiveReplayJson(realDevice.PendingCoopRecording);
        realHeader["end_tick"] = 36240;
        var realPacket = new LiveReplayHeaderMessage(realDevice)
        {
            HeaderJson = realHeader.ToString(Formatting.None),
            InitialStreamEndSubtick = 240, ModeStartSubtick = 240,
            Commands = actions.Concat(new[] { new RawCommand { Type = 606, SubTick = 240, Payload = Words(240) } }).ToList()
        };
        realPacket.Encode();
        File.WriteAllBytes(Path.Combine(export, "kkk-24118.bin"), realPacket.Data.ToArray());
        File.WriteAllText(Path.Combine(export, "kkk-header.json"), realHeader.ToString(Formatting.Indented));
        var realData = new LiveReplayDataMessage(realDevice) { StreamEndSubtick = 240, Commands = realPacket.Commands };
        realData.Encode(); File.WriteAllBytes(Path.Combine(export, "kkk-24119.bin"), realData.Data.ToArray());
        // Keep the former bad prefix as a regression fixture for native probes.
        File.WriteAllBytes(Path.Combine(export, "kkk-24118-old-framing.bin"), new byte[] { 1, 0, 1 }.Concat(realPacket.Data.Skip(1)).ToArray());

        // Export the actual mock backlog for native execution checks, not just
        // its packet decoder. The copied kkk save remains unchanged.
        foreach (string terrain in new[] { "harbor", "factory" })
        {
            var mockBase = terrain == "harbor" ? realBase : new CoopBase
            {
                BaseId = -1, Name = "Factory fixture", LevelFile = "level/generate/factory_1.json",
                LevelJson = File.ReadAllText(Path.Combine(root, "Gamefiles/level/generate/factory_1.json"))
            };
            var mockRecording = CoopSpectateMock.CreateRecording(realAlliance, mockBase, realAvatar, realHome.jsonObject["buildings"] as JArray);
            var mockSession = CreateSession(realAlliance.AllianceId, mockBase.BaseId, mockBase, mockRecording, null, "Mock fixture");
            opened.Add(mockSession);
            for (int step = 0; step < 14; step++) CoopSpectateMock.StreamScriptStep(mockSession, step);
            JObject mockJson = CoopReplayManager.BuildLiveReplayJson(mockRecording);
            mockJson["end_tick"] = mockSession.StreamEndSubtick + LiveEndTickSlack;
            var mockPacket = new LiveReplayHeaderMessage(realDevice)
            {
                HeaderJson = mockJson.ToString(Formatting.None), InitialStreamEndSubtick = mockSession.StreamEndSubtick,
                ModeStartSubtick = mockSession.StreamEndSubtick, Commands = mockSession.Commands.ToList()
            };
            mockPacket.Encode(); File.WriteAllBytes(Path.Combine(export, "kkk-mock-" + terrain + "-24118.bin"), mockPacket.Data.ToArray());
            File.WriteAllText(Path.Combine(export, "kkk-mock-" + terrain + "-header.json"), mockJson.ToString(Formatting.Indented));
            mockSession.Spectators.Add(realDevice);
            CoopSpectateMock.StreamScriptStep(mockSession, 14);
            var mockEnd = Drain(realDevice).OfType<LiveReplayDataMessage>().Single();
            File.WriteAllBytes(Path.Combine(export, "kkk-mock-" + terrain + "-end-24119.bin"), mockEnd.Data.ToArray());
        }
        Console.WriteLine($"Exported production kkk packets (no authentication data) to {export}");
    }
    Console.WriteLine($"PASS: {checks} production coop-spectate checks (protocol, ordering, lifecycle, turn capture, terrain and mock)");
}
finally
{
    CoopSpectateMock.Stop("test cleanup");
    foreach (LiveSession session in opened) CloseSession(session, "test cleanup");
    foreach (var socket in sockets) socket.Dispose();
    Directory.SetCurrentDirectory(root);
    Directory.Delete(temp, true);
}
