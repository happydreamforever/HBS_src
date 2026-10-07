using System;
using UCS.Core;
using UCS.Core.Network;
using UCS.Files.CSV_Logic;
using UCS.Helpers.Binary;
using UCS.Logic;
using UCS.Logic.Clan;
using UCS.Logic.Enums;
using UCS.Logic.Manager;
using UCS.Packets.Messages.Server;

namespace UCS.Packets.Messages.Client;

internal class GoHomeMessage : Message
{
	internal bool UnknownBool;

	public GoHomeMessage(Device device, Reader reader)
		: base(device, reader)
	{
	}

	internal override void Decode()
	{
		UnknownBool = Reader.ReadBoolean();
	}

	internal override void Process()
	{
		Logger.WriteDebug($"GoHomeMessage.UnknownBool -> {UnknownBool}");
		// Coming home is the live Hammerman defence's battle exit (30.125
		// reports no result message). Freeze the live recording first — it is
		// keyed to the stage still armed on the device — then settle, so the
		// advanced stage rides the same 24101 below.
		HammermanDefenceRecording.Finish(Device);
		HammermanDefence.SettleIfArmed(Device.Player.Avatar);
		// It is also the coop raid's battle exit (same missing 14116): apply the
		// raid to the base and push the fresh 24165 to the whole task force, so
		// every member's operation map shows the hp drop / destroyed tile.
		AllianceManager.SettlePendingCoopBattle(Device);
		// And the plain npc raid's exit: 30.125 has no result message at all
		// (AttackResultMessage 14116 doesn't exist in this client), so the
		// reward only exists if credited HERE, before the 24101 below re-sends
		// Avatar.Encode — anything not credited is taken back by that send.
		SettleNpcAttackBattle();
		new OwnHomeDataMessage(Device).Send();
	}

	// Settles the npc raid the client just fought. The message is constructed
	// in exactly five places in libg.so, and the battle-end one is
	// BattleEndScreen::buttonClicked (0x235bbe) — 30.125 reports no stars,
	// destruction or loot anywhere, so like the resource bundle the chance
	// drops are granted in full (win or lose, TH assumed fallen): the numbers
	// the map popup stated and the drops the client animated then match what
	// the bars and the stone storage show after coming home.
	//
	// Two grants, both mirroring what the client showed:
	//  1. the tile's loot bundle (NpcTileLoot) — the exact "Victory Reward:"
	//     numbers EncodeNode stated on the map wire and setLootForAttacker
	//     seeded the battle's loot pool from;
	//  2. the "chance to get" drops (NpcChanceLoot) — an exact replay of the
	//     client's seeded battle rolls (xorshift LogicRandom, seed = map-node
	//     seed + the 24133 npc gid % 1e6): the very drops the player watched
	//     fly in. The client grants them to itself; without this replay they
	//     vanish at the 24101 that follows.
	//
	// Boss islands, outposts and mercenary camps resolve no plain npc_base
	// bundle and settle through their own flows.
	private bool SettleNpcAttackBattle()
	{
		// A coop raid arms PendingBattleIsNpc too (it rides a 24133) — it was
		// settled above through the coop path.
		if (Device.PlayerState != State.IN_BATTLE || Device.PendingBattleIsCoop)
		{
			return false;
		}
		if (!Device.PendingBattleIsNpc || Device.PendingBattleTargetId == 0L)
		{
			return false;
		}
		long tile = Device.PendingBattleTargetId;
		int buildingCount = Device.PendingNpcBuildingCount;
		int npcGlobalId = Device.PendingBattleNpcGlobalId;
		// Consume the markers first: the settle is single-shot even when the
		// csv lookup below no-ops (the same fields AttackResultMessage clears
		// on the dead 14116 path).
		Device.PendingBattleTargetId = 0L;
		Device.PendingBattleIsNpc = false;
		Device.PendingNpcBuildingCount = 0;
		Device.PendingBattleNpcGlobalId = 0;
		Device.PlayerState = State.LOGGED;
		if (!NpcTileLoot.TryResolve(tile, out Regions region, out int nodeIndex, out Npcs npc)
			|| !string.Equals(region.Nodes[nodeIndex], "npc_base", StringComparison.Ordinal))
		{
			Logger.WriteDebug($"[GoHome] npc battle settle for tile {tile}: no plain npc_base bundle (boss/outpost/mercenary), nothing material to grant.");
			return true;
		}
		ClientAvatar attacker = Device.Player.Avatar;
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
		string chanceDrops = NpcChanceLoot.RollAndCredit(attacker, tile, buildingCount, npcGlobalId, npc, region, nodeIndex);
		Logger.Write($"[GoHome] chance drops for tile {tile}: {chanceDrops}");
		// The in-memory credit rides the 24101 above, but without a pp write
		// the next login (or a restart) takes it back.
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
