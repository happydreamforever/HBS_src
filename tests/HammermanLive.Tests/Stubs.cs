using Newtonsoft.Json.Linq;
using UCS.Helpers.Binary;
using UCS.Packets;

namespace UCS.Core
{
    internal static class NpcBaseGenerationManager { internal static void AdvanceGeneration(long tile) { } }
    internal static class Logger
    {
        internal static void Write(string s) { }
        internal static void WriteWarning(string s) { }
        internal static void WriteDebug(string s) { }
        internal static void WriteError(string s) { }
    }
}
namespace UCS.Files.CSV_Logic { internal class ExperienceLevels { internal int AttackCost = 8800; } }
namespace UCS.Logic.Enums { internal enum State { DISCONNECTED, LOGGED, IN_BATTLE } }
namespace UCS.Logic
{
    internal class ClientAvatar
    {
        internal const int HammermanEventSeed = 522;
        internal const long HammermanTestPlayerId = 100026;
        internal const int HammermanEventIndex = 7;
        internal long UserID = 42;
        internal long AllianceId;
        internal string AvatarName = "kkk";
        internal int m_vScore = 4321, NumberOnePosCounter;
        internal int AvatarLevel = 37, HammermanStage = 1, HammermanPendingStage;
        internal bool HammermanPendingWins, HammermanEventCompleted;
        internal int Resource_Resource1 = 1000000, Resource_Resource2 = 600, Resource_Resource3 = 700, Resource_Resource4 = 800;
        internal int Resource_ProtoPart1, Resource_ProtoPart2, Resource_ProtoPart3, Resource_ProtoPart4;
        internal int Cap_Resource1, Cap_Resource2, Cap_Resource3, Cap_Resource4;
        internal string Layout = "layout/playerbase.level";
        internal Home homeBaseManager = new();
        internal void CalculateAvatarExp() { }
        internal void refreshTrapLevel() { }
        internal byte[] EncodeHammermanBattleAvatar(Manager.HammermanArmyPredictor.Fleet fleet = null) =>
            BitConverter.GetBytes(Resource_Resource1); // observes the snapshot's balance
        internal void AdvanceHammermanStage()
        {
            if (HammermanStage < 7) HammermanStage++;
            else HammermanEventCompleted = true;
        }
    }
    internal class Home
    {
        internal JObject jsonObject = new() { ["buildings"] = new JArray(), ["resource_ships"] = new JArray(), ["name"] = "Home with spaces" };
        internal void ProcessHomeBase() { }
    }
    internal class Player { internal ClientAvatar Avatar = new(); internal void Tick() { } }
    internal static class NpcTileLoot
    {
        internal static int[] ForTile(long tile) => new int[5];
        internal static string Describe(int[] loot) => "";
    }
}
namespace UCS.Logic.Clan
{
    internal class CoopBaseRealTime { }
    internal class CoopBase
    {
        internal int BaseId, TileIndex, NpcGlobalId, State, RemainingHpPercent, RemainingHp, RemainingDefenses, AttackCount, SabotageCount;
        internal string Name = "", Note = "", NoteEditorName = "", LevelFile = "", LevelJson = "";
        internal CoopBaseRealTime ToRealTime() => new();
    }
    internal class CoopMissionState
    {
        internal int MissionId = -1, AreaIndex;
        internal List<UCS.Logic.Clan.CoopBase> Bases = new();
        internal bool SummaryReported;
    }
    internal class Alliance
    {
        internal long AllianceId;
        internal int Score;
        internal CoopMissionState CoopMission = new();
    }
    // In-memory stand-in for the real alliance store: just enough roster for
    // the coop attack flow (base lookup and the once-only summary).
    internal static class AllianceManager
    {
        internal static readonly Dictionary<long, Alliance> Store = new();
        internal static bool TryGetCoopBase(long allianceId, int baseIndex, out Alliance alliance, out CoopBase coopBase)
        {
            Store.TryGetValue(allianceId, out alliance);
            coopBase = null;
            List<CoopBase> bases = alliance?.CoopMission?.Bases;
            if (bases == null || baseIndex < 0 || baseIndex >= bases.Count) return false;
            coopBase = bases[baseIndex];
            return coopBase != null;
        }
        internal static bool TryMarkCoopSummaryReported(long allianceId, out Alliance alliance)
        {
            Store.TryGetValue(allianceId, out alliance);
            if (alliance == null || alliance.CoopMission.SummaryReported) return false;
            alliance.CoopMission.SummaryReported = true;
            return true;
        }
    }
}
namespace UCS.Logic.Clan.StreamEntry.Entries
{
    // Field-for-field with the real entries, minus the wire encoders the
    // AttackCoopBase flow does not exercise in this suite.
    internal class CoopAttackStreamEntry
    {
        internal int BaseId, TileIndex, MissionId, AttackerLevel, AttackerScore, AttackerNumberOnePosCounter;
        internal long AttackerAvatarID;
        internal string AttackerName = "";
    }
    internal class CoopMissionSummaryStreamEntry
    {
        internal int MissionId, Difficulty, VpsGained, TotalVps, AttackCount, SabotageCount, ReportCount, NewItemsCount;
    }
}
namespace UCS.Logic.Manager
{
    internal class BattleBonusLoot
    {
        internal int Won;
        internal static BattleBonusLoot Read(Reader reader) => null;
        internal bool Matches(Device device) => false;
        internal void Credit(Device device) { }
    }
    // Inert stand-in for the placed-PvP store (Saves/pvp_targets.json): the
    // hammerman suite's GoHome paths are all hammerman-defence battles, which
    // never reach the destroyed-marking branch.
    internal static class MegabaseRewards { internal static void LogBattleEndReward(long id, string file) { } }
    internal static class PvpTargetStore
    {
        internal static void MarkDestroyedWhereOpponent(long playerId, long opponentId) { }
        internal static int TileFor(long playerId) => -1;
        internal static long OpponentFor(long playerId, int tile) => 0;
        internal static void MarkDestroyed(long playerId, int tile) { }
    }
    internal static class CSVManager
    {
        internal static Table Tables = new();
        internal class Table { internal object GetWithGlobalID(int id) => new UCS.Files.CSV_Logic.ExperienceLevels(); }
    }
    internal static class HammermanArmyPredictor
    {
        internal class Fleet { internal int BoatCount = 32; }
        internal static Fleet ComputeFleet(int stage) => new();
        internal static void LogFleet(int stage, long id) { }
    }
    internal static class ClientTimeManager { internal static int GetClientUnixTime(long id) => 1789387200; }
    internal static class ActivityReplayManager { internal static void SendTestEntriesAfterClientLoad(Device d) { } }
    // Stand-in for the coop replay recorder that records the message-order
    // chain it is called in (the hammerman battles never hit these paths).
    internal static class CoopSpectateManager
    {
        // Production admission/locking is exercised against HBS.exe in
        // CoopSpectate.Tests. Keep only the collaborator boundary here.
        internal static bool TryStartAttack(Device d, int index, out UCS.Logic.Clan.Alliance a, out UCS.Logic.Clan.CoopBase b)
        {
            if (!UCS.Logic.Clan.AllianceManager.TryGetCoopBase(d.Player.Avatar.AllianceId, index, out a, out b)) return false;
            UCS.Core.Network.Processor.Send(new UCS.Packets.Messages.Server.NpcDataMessage(d) { LevelID = b.TileIndex });
            d.PendingBattleIsCoop = true;
            CoopReplayManager.Begin(d, a, b);
            return true;
        }
        internal sealed class RawCommand { internal int SubTick, Type; internal byte[] Payload; }
        internal static void ForwardTurn(Device d, int tick, List<RawCommand> commands, bool battleEnded = false) { }
        internal static void Advance(Device d, int tick) { }
        internal static void Leave(Device d) { }
        internal static void Finish(Device d) { }
    }
    internal static class CoopSpectateMock { internal static void OnClientUp(Device d) { } }
    internal static class CoopReplayManager
    {
        internal static readonly List<string> Log = new();
        // When non-null, the watch lookup "has" this replay json.
        internal static string ReplayJsonOnHit;
        internal static void Begin(Device d, UCS.Logic.Clan.Alliance alliance, UCS.Logic.Clan.CoopBase coopBase) => Log.Add("begin");
        internal static void Capture(Device d, int subTick, int commandType, byte[] payload) => Log.Add($"capture:{commandType}");
        internal static void SendPendingEntries(Device d) { }
        internal static void Finish(Device d, bool won) => Log.Add($"finish:{won}");
        internal static bool TryLoadReplay(long replayId, out string replayJson)
        {
            replayJson = ReplayJsonOnHit;
            return ReplayJsonOnHit != null;
        }
    }
    internal static class ResourcesManager
    {
        internal static readonly List<(long AllianceId, object Entry)> Broadcasts = new();
        internal static void SendAvatarStreamEntryToAllianceMembers(long allianceId, object entry) => Broadcasts.Add((allianceId, entry));
    }
    internal static class VictoryPointManager { internal static void PersistAvatar(UCS.Logic.ClientAvatar avatar) { } }
    internal sealed class CoopClientLogicRandom
    {
        private int state;
        internal CoopClientLogicRandom(int seed) { state = seed; }
        internal int Rand(int max)
        {
            unchecked { if (state == 0) state = -1; state ^= state << 13; state ^= state >> 17; state ^= state << 5; }
            return (state >= 0 ? state : unchecked(-state)) % max;
        }
    }
}
namespace UCS.Helpers.List
{
    internal static class Binary
    {
        internal static void AddInt(this List<byte> b, int n) => b.AddRange(BitConverter.GetBytes(System.Net.IPAddress.HostToNetworkOrder(n)));
        internal static void AddLong(this List<byte> b, long n) => b.AddRange(BitConverter.GetBytes(System.Net.IPAddress.HostToNetworkOrder(n)));
        internal static void AddString(this List<byte> b, string s) { b.AddInt(s.Length); b.AddRange(System.Text.Encoding.UTF8.GetBytes(s)); }
        internal static void AddCompressed(this List<byte> b, string s) => b.AddString(s);
    }
}
namespace UCS.Packets
{
    internal class Device
    {
        internal UCS.Logic.Player Player = new();
        internal UCS.Logic.Enums.State PlayerState;
        internal int PendingOutpostLevelId, PendingOutpostRes, PendingOutpostProduction;
        internal string PendingOutpostNpcName, PendingOutpostLevelFile;
        internal string PendingMegabaseLevelFile;
        internal long PendingBattleTargetId;
        internal bool PendingBattleIsHammermanDefence, PendingBattleIsNpc, PendingBattleBonusEligible, PendingBattleIsCoop;
        internal bool FirstExecuteCommandsProcessed;
        internal int PendingHammermanActionCount, PendingHammermanLastTick;
        internal List<JObject> PendingHammermanActions;
        internal List<Message> Sent = new();
        internal void ClearPendingBattle()
        {
            PendingBattleTargetId = 0; PendingBattleIsNpc = PendingBattleIsHammermanDefence = PendingBattleIsCoop = false;
            PendingHammermanActionCount = PendingHammermanLastTick = 0; PendingHammermanActions = null;
        }
    }
    internal static class CommandFactory
    {
        internal static Dictionary<int, Type> Commands = new()
        {
            [604] = typeof(Commands.Client.Battle.CastSpellCommand),
            [605] = typeof(Commands.Client.Battle.DeployLandingShipCommand)
        };
    }
    internal class Message
    {
        internal Device Device;
        internal Reader Reader;
        internal int Identifier;
        internal List<byte> Data = new();
        internal Message(Device d) { Device = d; }
        internal Message(Device d, Reader r) { Device = d; Reader = r; }
        internal virtual void Encode() { }
        internal virtual void Decode() { }
        internal virtual void Process() { }
    }
}
namespace UCS.Core.Network
{
    internal static class ReadyNotifier { internal static void SignalReady() { } }
    internal static class Processor
    {
        internal static void Send(this Message m) { m.Encode(); m.Device.Sent.Add(m); }
    }
}
namespace UCS.Packets.Messages.Server
{
    internal class IntelMessage : Message { internal IntelMessage(Device d) : base(d) { Identifier = 24352; } }
    // Real 24377 pushes the escalating sabotage cost; the stub only satisfies
    // GoHomeMessage's proactive send.
    internal class SabotageCostMessage : Message
    {
        internal static void SendCurrent(Device d) { UCS.Core.Network.Processor.Send(new SabotageCostMessage(d)); }
        internal SabotageCostMessage(Device d) : base(d) { Identifier = 24377; }
    }
    internal class HomeBattleReplayFailedMessage : Message { internal int Reason; internal HomeBattleReplayFailedMessage(Device d) : base(d) { Identifier = 24116; } }
    internal class HomeBattleReplayDataMessage : Message
    {
        internal long ActivityReplayId;
        internal string ActivityReplayJson;
        internal HomeBattleReplayDataMessage(Device d) : base(d) { Identifier = 24114; }
    }
    internal class OwnHomeDataMessage : Message { internal OwnHomeDataMessage(Device d) : base(d) { Identifier = 24101; } }
    internal class AvatarStreamMessage : Message { internal AvatarStreamMessage(Device d) : base(d) { } }
    internal class CanProceedMessage : Message { internal CanProceedMessage(Device d) : base(d) { Identifier = 24117; } }
    internal class AttackCoopBaseFailedMessage : Message { internal int Reason; internal AttackCoopBaseFailedMessage(Device d) : base(d) { Identifier = 24330; } }
    internal class CoopBaseRealTimeStatusMessage : Message
    {
        internal UCS.Logic.Clan.CoopBaseRealTime CoopBase;
        internal CoopBaseRealTimeStatusMessage(Device d) : base(d) { Identifier = 24333; }
    }
    // Encodes with the REAL NpcDataMessage device-state law: Send runs Encode,
    // which re-arms the pending battle for the plain NPC flow
    // (ClearPendingBattle, then TargetId=LevelID + IsNpc, scout excepted).
    // The coop recorder must be armed around this send - exactly what the
    // coop attack test pins down.
    internal class NpcDataMessage : Message
    {
        internal int LevelID, CoopBaseTileIndex, NpcGlobalIdOverride;
        internal bool ScoutMode;
        internal string LevelFileOverride = "";
        internal NpcDataMessage(Device d) : base(d) { Identifier = 24133; }
        internal override void Encode()
        {
            if (!ScoutMode) Device.PlayerState = UCS.Logic.Enums.State.IN_BATTLE;
            Device.ClearPendingBattle();
            if (!ScoutMode)
            {
                Device.PendingBattleTargetId = LevelID;
                Device.PendingBattleIsNpc = true;
            }
            UCS.Logic.Manager.CoopReplayManager.Log.Add("npcdata-encode");
        }
    }
}
