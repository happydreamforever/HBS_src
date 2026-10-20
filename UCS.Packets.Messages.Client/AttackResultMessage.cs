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
    // COMPATIBILITY PATH ONLY: client 30.125 never sends this message. libg.so
    // has no message type 14116 (LogicMagicMessageFactory::createMessageByType
    // 0x2f3954 jumps 14101..14123 without it), AttackResultMessage's own
    // getMessageType returns 14101 there, and its constructors have zero
    // callers — the class is a vestige of an older protocol. The real
    // battle-end settle (loot credit, state reset) lives in GoHomeMessage
    // (14101), the one message the client's battle-end screen actually sends.
    // This handler retains NPC compatibility; PvP requires the 14101 result.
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
            if (Device.PendingBattleIsHammermanDefence)
            {
                ProcessHammermanDefence();
                return;
            }

            // 30.125 PvP settles through the validated 14101 result. Do not let
            // this obsolete client-supplied loot packet bypass the holder debit,
            // or claim a second reward after the pending battle was consumed.
            if (!Device.PendingBattleIsNpc || Device.PlayerState != State.IN_BATTLE || Device.PendingBattleTargetId <= 0)
            {
                Logger.WriteDebug("[AttackResult] ignored legacy resource report without an active NPC battle; PvP uses GoHome.");
                return;
            }

            // The client computes the looted amounts on the battle-end screen and
            // reports them here. Credit them to the attacker BEFORE the
            // OwnHomeDataMessage below re-sends the resource list — 24101 carries
            // Avatar.Encode, the server-side resource state, so anything not
            // credited here vanishes on the next refresh. Caps follow the storage
            // capacities the avatar already carries (same rule as
            // DeepseaMissionManager.AddResource); a cap of 0 means uncapped.
            ClientAvatar attacker = Device.Player.Avatar;
            int newGold = AddCapped(attacker.Resource_Resource1, LootGold, attacker.Cap_Resource1);
            int newWood = AddCapped(attacker.Resource_Resource2, LootWood, attacker.Cap_Resource2);
            int newStone = AddCapped(attacker.Resource_Resource3, LootStone, attacker.Cap_Resource3);
            int newIron = AddCapped(attacker.Resource_Resource4, LootIron, attacker.Cap_Resource4);
            attacker.Resource_Resource1 = newGold;
            attacker.Resource_Resource2 = newWood;
            attacker.Resource_Resource3 = newStone;
            attacker.Resource_Resource4 = newIron;
            Logger.Write($"[AttackResult] loot credited +{LootGold}/{LootWood}/{LootStone}/{LootIron} " +
                $"-> {newGold}/{newWood}/{newStone}/{newIron}");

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
            VictoryPointManager.PersistAvatar(Device.Player.Avatar);

            if (!isNpc)
            {
                VictoryPointManager.ApplyDefenderScoreChange(defenderId, scoreChange);
                CombatStateManager.OnBattleEnd(defenderId, DestructionPct, attackerId, Stars, scoreChange);
                AddAttackLogEntry(defenderId, scoreChange, Stars > 0);
            }
            else
            {
                NpcBaseGenerationManager.AdvanceGeneration(defenderId);
                // Dr. T stage battles: PendingBattleTargetId is the island tile
                // (5888 tropical / 8449 volcano). A win is the headquarters
                // falling — three stars, the same convention the Hammerman
                // defence settles on — and the next stage is what the
                // OwnHomeData below re-states as the stage node's -(stage+3)
                // subtype. A loss leaves the stage unchanged.
                if (defenderId == ClientAvatar.DrTTropicalTile || defenderId == ClientAvatar.DrTVolcanoTile)
                {
                    ClientAvatar avatar = Device.Player.Avatar;
                    int stage = avatar.DrTStage;
                    if (Stars >= 3)
                    {
                        avatar.AdvanceDrTStage();
                        VictoryPointManager.PersistAvatar(avatar);
                    }
                    Logger.Write($"[DrT] stage battle on tile {defenderId}: stars={Stars} destruction={DestructionPct}% " +
                        $"cleared={(Stars >= 3 ? "yes" : "no")}, stage {stage} -> {avatar.DrTStage}.");
                }
                // The gear base (War Factory, tile 28416) is the same stage
                // cycle with the same HQ-fallen convention. The next stage is
                // what the OwnHomeData below re-states in the node's 0x54
                // field (map badge + in-battle header).
                else if (defenderId == ClientAvatar.GearheartTile)
                {
                    ClientAvatar avatar = Device.Player.Avatar;
                    int stage = avatar.GearheartStage;
                    if (Stars >= 3)
                    {
                        avatar.AdvanceGearheartStage();
                        VictoryPointManager.PersistAvatar(avatar);
                    }
                    Logger.Write($"[Gearheart] stage battle on tile {defenderId}: stars={Stars} destruction={DestructionPct}% " +
                        $"cleared={(Stars >= 3 ? "yes" : "no")}, stage {stage} -> {avatar.GearheartStage}.");
                }
            }

            Device.ClearPendingBattle();
            Device.PlayerState = State.LOGGED;

            new OwnHomeDataMessage(Device).Send();
            new AvatarStreamMessage(Device).Send();
            new CanProceedMessage(Device).Send();

            Logger.Write($"[AttackResult] Attacker {attackerId} vs Defender {defenderId} npc={isNpc} stars={Stars} VP change={scoreChange} new VP={Device.Player.Avatar.m_vScore}");
        }

        // 30.125 uses the marked GoHome extension for defence results. An old
        // 14116 packet cannot settle this live session or enter self-attack loot.
        private void ProcessHammermanDefence()
        {
            HammermanLiveDefence.Finish(Device, 0, 2, 0);
            Device.PlayerState = State.LOGGED;
            new OwnHomeDataMessage(Device).Send();
            new CanProceedMessage(Device).Send();
        }

        private static int AddCapped(int current, int amount, int cap)
        {
            if (amount <= 0)
            {
                return current;
            }
            long total = (long)current + amount;
            if (cap > 0 && total > cap)
            {
                total = cap;
            }
            return total > int.MaxValue ? int.MaxValue : (int)total;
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
