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

		bool settledAttack = SettleNpcAttackBattle();

		new OwnHomeDataMessage(Device).Send();
		if (settledAttack)
		{
			new AvatarStreamMessage(Device).Send();
			new CanProceedMessage(Device).Send();
		}
	}

	// An attack battle ends here too: BattleEndScreen::buttonClicked
	// (0x235bbe) is one of the five GoHomeMessage construction sites, and
	// 30.125 reports nothing else about the fight. AttackResultMessage (14116)
	// does not exist in this client — its getMessageType returns 14101, the
	// factory builds GoHomeMessage for type 14101, and its constructors have
	// no callers — so the star/destruction-driven settling in
	// AttackResultMessage.Process is dead code on 30.125 and the reward must
	// be granted here, before the OwnHomeData below re-sends the resource
	// list (24101 carries Avatar.Encode; anything credited after that send is
	// invisible, and anything never credited is taken back by it).
	//
	// The granted amount is the tile's loot bundle (NpcTileLoot) — the exact
	// numbers the map wire showed the attacker as "Chance to get" and the
	// battle drew its loot pool from (setLootForAttacker reads the node
	// bundle). The client sends no outcome, so the full bundle is granted
	// whether or not the base fell; the numbers on screen never contradict
	// the bars afterwards. Boss islands and outposts have no bundle and
	// settle through their own flows.
	private bool SettleNpcAttackBattle()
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
		if (total > 0)
		{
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
			Logger.WriteDebug($"[GoHome] battle settle for tile {tile}: tile carries no loot bundle (boss island or outpost), nothing material to grant.");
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
