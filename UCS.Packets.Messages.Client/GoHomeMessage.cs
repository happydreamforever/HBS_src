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
		Logger.WriteDebug($"GoHomeMessage.UnknownBool -> {UnknownBool}");

		if (Device.PendingBattleIsHammermanDefence)
		{
			HammermanLiveDefence.Finish(Device, HammermanResultMarker, HammermanResult, HammermanEndTick);
		}

		bool confirmed = BonusLoot?.Matches(Device) == true;
		if (confirmed) BonusLoot.Credit(Device);
		bool settledAttack = SettleNpcAttackBattle(confirmed && BonusLoot.Won == 1);
		if (confirmed && !settledAttack)
		{
			VictoryPointManager.PersistAvatar(Device.Player.Avatar);
			Device.ClearPendingBattle();
			Device.PlayerState = State.LOGGED;
		}

		new OwnHomeDataMessage(Device).Send();
		if (confirmed) new IntelMessage(Device).Send();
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
		if (won)
		{
			// The won tile becomes a liberated island for the respawn window:
			// the fresh OwnHomeData below must encode client node type 7 there,
			// NOT a brand-new npc_base. The client re-invades the island on its
			// own later (LogicLevel::updateMapSpawns), and once the window
			// elapses the login blob serves the next generation base instead.
			LiberatedTiles.MarkLiberated(attacker.UserID, (int)tile);
			Logger.Write($"[Liberation] player {attacker.UserID} liberated npc tile {tile} " +
				$"(window {LiberatedTiles.RespawnWindowSeconds}s); the fresh home blob encodes it liberated.");
		}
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
		Device.ClearPendingBattle();
		Device.PlayerState = State.LOGGED;
		VictoryPointManager.PersistAvatar(attacker);
		return true;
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
