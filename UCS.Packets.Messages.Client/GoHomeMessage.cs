using System;
using UCS.Core;
using UCS.Core.Network;
using UCS.Helpers.Binary;
using UCS.Logic;
using UCS.Logic.Enums;
using UCS.Logic.Manager;
using UCS.Packets.Messages.Server;

namespace UCS.Packets.Messages.Client;

internal class GoHomeMessage : Message
{
	internal bool UnknownBool;
	internal int HammermanResultMarker;
	internal int HammermanResult = 2;
	internal int HammermanEndTick;
	internal BattleBonusLoot BonusLoot;

	public GoHomeMessage(Device device, Reader reader)
		: base(device, reader)
	{
	}

	internal override void Decode()
	{
		UnknownBool = Reader.ReadBoolean();
		long remaining = Reader.BaseStream.Length - Reader.BaseStream.Position;
		if (remaining > 0)
		{
			// Megabase battle-end shapes are still being mapped: dump the raw
			// tail so a live win/loss tells us whether the client reports an
			// outcome there at all (it sends none of the 24-word CGT blocks).
			byte[] tail = Reader.ReadBytes((int)remaining);
			Logger.WriteDebug($"[GoHome] trailing payload: {tail.Length} bytes, hex={BitConverter.ToString(tail)}");
			Reader = new UCS.Helpers.Binary.Reader(tail);
		}
		if (Reader.BaseStream.Length - Reader.BaseStream.Position == 12)
		{
			HammermanResultMarker = Reader.ReadInt32();
			HammermanResult = Reader.ReadInt32();
			HammermanEndTick = Reader.ReadInt32();
		}
		else
		{
			BonusLoot = BattleBonusLoot.Read(Reader);
		}
	}

	// Settle the patched client's native defence outcome before sending fresh
	// home data, so its event stage and prototype inventory are authoritative.
	internal override void Process()
	{
		if (BonusLoot?.Matches(Device) == true && BonusLoot.Won == 1 &&
			!Device.PendingBattleIsNpc && !Device.PendingBattleIsCoop && !Device.PendingBattleIsHammermanDefence)
		{
			PvpTileLoot.WithDefenderLock(Device, ProcessReturn);
			return;
		}
		ProcessReturn();
	}

	private void ProcessReturn()
	{
		Logger.WriteDebug($"GoHomeMessage.UnknownBool -> {UnknownBool}");
		CoopSpectateManager.Leave(Device);

		if (Device.PendingBattleIsHammermanDefence)
		{
			HammermanLiveDefence.Finish(Device, HammermanResultMarker, HammermanResult, HammermanEndTick);
		}

		bool confirmed = BonusLoot?.Matches(Device) == true;
		if (confirmed) BonusLoot.Credit(Device);
		// Must run while the coop pending-battle flag is still set (the settle
		// below clears it). Records the fight and hands every alliance member
		// a watchable battle-log entry; a visit with no battle actions stores
		// nothing.
		if (Device.PendingBattleIsCoop)
		{
			CoopReplayManager.Finish(Device, confirmed && BonusLoot?.Won == 1);
			// Closes the spectate session and clears the under-attack marker
			// while the pending-battle state is still armed (same window the
			// replay Finish above relies on).
			CoopSpectateManager.Finish(Device);
		}
		bool settledAttack = SettleNpcAttackBattle(confirmed && BonusLoot.Won == 1);
		if (confirmed && BonusLoot.Won == 1 && !Device.PendingBattleIsNpc && !Device.PendingBattleIsCoop && !Device.PendingBattleIsHammermanDefence)
		{
			// A confirmed victory over the placed PvP target destroys the base:
			// the tile keeps its owner but the next login blob encodes node+0x44
			// as -2, which is what arms the client's "Find new opponent" button.
			// Runs before ClearPendingBattle below, while the target id is still
			// on the device. A scout or a loss sends a bool-only/losing 14101
			// and never confirms, so the base stays attackable.
			PvpTileLoot.Transfer(Device);
			MarkPvpTargetDestroyed();
		}
		if (confirmed && !settledAttack)
		{
			VictoryPointManager.PersistAvatar(Device.Player.Avatar);
			Device.ClearPendingBattle();
			Device.PlayerState = State.LOGGED;
		}

		new OwnHomeDataMessage(Device).Send();
		if (confirmed)
		{
			new IntelMessage(Device).Send();
			// Re-sync the escalating sabotage cost whenever intel is re-synced;
			// a stale cost re-jams the coop sabotage button's gate.
			SabotageCostMessage.SendCurrent(Device);
		}
		if (settledAttack)
		{
			new AvatarStreamMessage(Device).Send();
			new CanProceedMessage(Device).Send();
		}
	}

	// 14101 now carries the native result and bonus inventory. Award the
	// ordinary NPC map bundle only for a confirmed victory. Scouting, aborts,
	// losses and unpatched clients must not mint a full victory reward.
	private bool SettleNpcAttackBattle(bool won)
	{
		if (Device.PlayerState != State.IN_BATTLE)
		{
			return false;
		}

		if (!Device.PendingBattleIsNpc || Device.PendingBattleTargetId == 0L)
		{
			return false;
		}
		ClientAvatar attacker = Device.Player.Avatar;
		long tile = Device.PendingBattleTargetId;
		int[] loot = NpcTileLoot.ForTile(tile);
		int total = loot[1] + loot[2] + loot[3] + loot[4];
		if (won && total > 0)
		{
			NpcBaseGenerationManager.AdvanceGeneration(tile);
			attacker.Resource_Resource1 = AddCapped(attacker.Resource_Resource1, loot[1], attacker.Cap_Resource1);
			attacker.Resource_Resource2 = AddCapped(attacker.Resource_Resource2, loot[2], attacker.Cap_Resource2);
			attacker.Resource_Resource3 = AddCapped(attacker.Resource_Resource3, loot[3], attacker.Cap_Resource3);
			attacker.Resource_Resource4 = AddCapped(attacker.Resource_Resource4, loot[4], attacker.Cap_Resource4);
			Logger.Write($"[GoHome] battle loot credited for tile {tile}: +{NpcTileLoot.Describe(loot)} -> " +
				$"{attacker.Resource_Resource1}/{attacker.Resource_Resource2}/{attacker.Resource_Resource3}/{attacker.Resource_Resource4} " +
				"(caps applied; a full bar means the overflow was dropped)");
		}
		else
		{
			Logger.WriteDebug($"[GoHome] battle settle for tile {tile}: won={won}, no victory material reward.");
		}
		// Megabase battles end with a bare GoHome — no CGT bonus block, so
		// `won` stays False even for a victory: the client computes, displays
		// and grants the stage reward itself (LogicLevel::lootMegabase at the
		// moment the megabase falls). The stage reward is deterministic from
		// the level json, so print the mirrored list at battle end.
		if (!string.IsNullOrEmpty(Device.PendingMegabaseLevelFile))
		{
			MegabaseRewards.LogBattleEndReward(attacker.UserID, Device.PendingMegabaseLevelFile);
		}
		Device.ClearPendingBattle();
		Device.PlayerState = State.LOGGED;
		VictoryPointManager.PersistAvatar(attacker);
		return true;
	}

	// Destroys the placed player base only when the confirmed battle was
	// actually fought against an opponent THIS player has stored on a tile —
	// any other PvP opponent (leaderboard visit, rematch replacement not yet
	// re-seeded, …) is untouched. By opponent, not by tile: the beaten rival
	// may sit on the designated PvP target OR on any of the explored regions'
	// player_base/player_outpost nodes, all of which are PvpTargetStore
	// placements now.
	private void MarkPvpTargetDestroyed()
	{
		long targetId = Device.PendingBattleTargetId;
		if (targetId > 0)
		{
			PvpTargetStore.MarkDestroyedWhereOpponent(Device.Player.Avatar.UserID, targetId);
		}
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
}
