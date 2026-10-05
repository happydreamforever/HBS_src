using UCS.Core;
using UCS.Core.Network;
using UCS.Helpers.Binary;
using UCS.Logic.Combat;
using UCS.Logic;
using UCS.Logic.Enums;
using UCS.Logic.Manager;
using UCS.Logic.StreamEntry;
using UCS.Database;
using UCS.Packets.Messages.Server;

namespace UCS.Packets.Messages.Client
{
    internal class AttackResultMessage : Message
    {
        internal int Stars = 0;
        internal int DestructionPct = 0;
        internal int LootGold = 0;
        internal int LootWood = 0;
        internal int LootStone = 0;
        internal int LootIron = 0;

        public AttackResultMessage(Device device, Reader reader)
            : base(device, reader)
        {
        }

        internal override void Decode()
        {
            Stars = Reader.ReadInt32();
            DestructionPct = Reader.ReadInt32();
            LootGold = Reader.ReadInt32();
            LootWood = Reader.ReadInt32();
            LootStone = Reader.ReadInt32();
            LootIron = Reader.ReadInt32();
            Logger.Write($"[AttackResult] stars={Stars} destruction={DestructionPct}% loot={LootGold}/{LootWood}/{LootStone}/{LootIron}");
        }

        internal override void Process()
        {
            long attackerId = Device.Player.Avatar.UserID;
            long defenderId = Device.PendingBattleTargetId;
            bool isNpc = Device.PendingBattleIsNpc;

            if (defenderId == 0L)
            {
                Logger.Write("[AttackResult] No pending battle target");
                return;
            }

            int scoreChange = VictoryPointManager.CalculateScoreChange(Stars, DestructionPct, isNpc);
            VictoryPointManager.ApplyScoreChange(Device.Player.Avatar, scoreChange);

            // Achievement progress (try_17): the client never reports progress
            // (LogicAvatarChangeListener is stubbed in 30.125) and recomputes
            // only stat-based actions itself — the event-counted ones live
            // solely in the 24101 list we send. Mirror the battle outcome
            // BEFORE the OwnHomeDataMessage below so the fresh values ship in
            // the same 24101 the client re-decodes right after the battle.
            // Stars >= 1 == enemy HQ destroyed == win (a Boom battle cannot be
            // won without taking the HQ).
            //
            // destroy (Conqueror) is PLAYER-BASES-ONLY in the client:
            // buildingDestroyed's ActionData case (@0x2a3d6c) bumps only when
            // the DEFENDER avatar's +0xcc() == 1 — "Destroy <n> enemy player
            // bases". NPC/event/outpost wins must not count, so the bump moved
            // into the !isNpc branch below.
            if (!isNpc && Stars >= 1)
            {
                Achievements.Bump(Device.Player.Avatar, "destroy", null, 1, "battle won");
            }
            // Event-base wins, keyed on the kind NpcDataMessage recorded from
            // npcs.csv (the server's mirror of the client's LogicNpcData flags):
            //   win_boss (@0x2a3d88 case)   — Hammerman Lt. boss HQ taken,
            //   win_event (@0x2a3de8 case)  — Dr. T stage HQ taken,
            //   gearheart (@0x2a4020)       — War Factory points = damage done.
            // Both boss/event cases in the client also require the HQ itself
            // (isTownHallOrCommandCenter) == Stars >= 1 here.
            if (isNpc && Stars >= 1 && Device.PendingBattleNpcKind == 1)
            {
                Achievements.Bump(Device.Player.Avatar, "win_boss", null, 1, "boss base destroyed");
            }
            if (isNpc && Stars >= 1 && Device.PendingBattleNpcKind == 2)
            {
                Achievements.Bump(Device.Player.Avatar, "win_event", null, 1, "Dr. T stage destroyed");
            }
            if (isNpc && Device.PendingBattleNpcKind == 3 && DestructionPct > 0)
            {
                // The real client awards War Factory points for damage dealt,
                // win or lose — a lost raid still banked its percentage.
                Achievements.Bump(Device.Player.Avatar, "gearheart", null, DestructionPct, "war factory damage");
            }
            if (LootGold > 0)
            {
                Achievements.Bump(Device.Player.Avatar, "loot", "Resource1", LootGold, "battle loot");
            }
            if (LootWood > 0)
            {
                Achievements.Bump(Device.Player.Avatar, "loot", "Resource2", LootWood, "battle loot");
            }
            if (LootStone > 0)
            {
                Achievements.Bump(Device.Player.Avatar, "loot", "Resource3", LootStone, "battle loot");
            }
            if (LootIron > 0)
            {
                Achievements.Bump(Device.Player.Avatar, "loot", "Resource4", LootIron, "battle loot");
            }
            if (scoreChange > 0)
            {
                Achievements.Bump(Device.Player.Avatar, "victory_points", null, scoreChange, "VP gained");
            }

            VictoryPointManager.PersistAvatar(Device.Player.Avatar);

            if (!isNpc)
            {
                VictoryPointManager.ApplyDefenderScoreChange(defenderId, scoreChange);
                if (Stars == 0)
                {
                    // Attacker failed = the defender successfully defended.
                    Achievements.BumpOffline(defenderId, "win_pvp_defense", 1, "defense won");
                }
                CombatStateManager.OnBattleEnd(defenderId, DestructionPct, attackerId, Stars, scoreChange);
                AddAttackLogEntry(defenderId, scoreChange, Stars > 0);
            }
            else
            {
                NpcBaseGenerationManager.AdvanceGeneration(defenderId);
            }

            Device.PendingBattleTargetId = 0L;
            Device.PendingBattleIsNpc = false;
            Device.PendingBattleNpcKind = 0;
            Device.PendingBattleNpcName = null;
            Device.PlayerState = State.LOGGED;

            new OwnHomeDataMessage(Device).Send();
            new AvatarStreamMessage(Device).Send();
            new CanProceedMessage(Device).Send();

            Logger.Write($"[AttackResult] Attacker {attackerId} vs Defender {defenderId} npc={isNpc} stars={Stars} VP change={scoreChange} new VP={Device.Player.Avatar.m_vScore}");
        }

        private void AddAttackLogEntry(long defenderId, int scoreChange, bool isVictory)
        {
            ClientAvatar defenderAvatar = new ClientAvatar();
            defenderAvatar.LoadFromJSONHBSimple(defenderId, "testtesttoken");

            long entryId = System.DateTime.UtcNow.Ticks;
            bool townHallDestroyed = Stars >= 3;

            var entry = new AttackLogAvatarStreamEntry
            {
                EntryID = entryId,
                IsNew = true,
                BattleReport = BattleReportData.CreateForAttack(
                    DestructionPct,
                    isVictory,
                    townHallDestroyed,
                    entryId),
                OwnAttack = new OwnAttackData
                {
                    TargetId = defenderId,
                    EvilEventType = -1,
                    TargetLevel = defenderAvatar.AvatarLevel,
                    TargetMedals = defenderAvatar.m_vScore,
                    TargetName = defenderAvatar.AvatarName
                }
            };

            string entryData = entry.SaveToJObject.ToString(Newtonsoft.Json.Formatting.None);
            ActivityLogManager.StoreActivityForActivityLog(
                Device.Player.Avatar.UserID,
                1,
                entryData,
                entryId,
                true);
        }
    }
}