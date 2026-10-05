using System;
using System.Text.RegularExpressions;
using UCS.Helpers.List;
using UCS.Logic;
using UCS.Logic.Enums;
using UCS.Logic.Manager;

namespace UCS.Packets.Messages.Server;

// 24107 EnemyHomeData that loads the LIVE Hammerman Strikes Back defence.
//
// The 30.125 client never starts the event defence by itself — Supercell's server
// simulated it (LogicGameMode::startHammermanAttack) and shipped a replay. With
// the client patch patchLibgHammermanLiveBattle the device runs it live instead:
// this message loads a plain direct-attack battle on the player's OWN base
// (MessageManager::receiveMessage, attackSource 1 -> ModeManager::setGameMode ->
// GameMode::setStateToLoad(state 2) -> LogicGameMode::loadDirectAttackState), and
// the patched epilogue of loadDirectAttackState sees the magic attacker id
// (ClientAvatar.HammermanAttackerIdFor, mode 3), applies setHammermanAttackDataToAvatar and
// calls startHammermanAttack. From there the native LogicNpcAttack lands the boats
// (605) and fires artillery (604) through the command manager, and the battle
// streams them in 14102 like any live attack.
//
// Wire (EnemyHomeDataMessage::decode @0x31ea38):
//   int secondsSinceLastSave
//   LogicClientHome            long id, string layout, compressed home JSON
//   LogicClientAvatar owner    the player — the defender, its base and its wave
//   LogicClientAvatar attacker Hammerman (ClientAvatar.EncodeHammermanAttacker)
//   int attackSource      +0x40  1 = direct attack (loadDirectAttackState)
//   int streamEntryId     +0x44  unused by attackSource 1
//   int tileIndex         +0x48  -> LogicLevel::setCurrentTileIndex (-1 = none)
//   int                   +0x4c
//   int                   +0x50  -> LogicLevel+0x110
//   int startTime         +0x54  -> LogicGameMode+0x28, the level's clock base
//   int                   +0x58  -> fastForwardTime's 2nd argument
//   int                   +0x5c  -> LogicGameMode+0x2c
// (the trailer is traced through ModeManager::setGameMode @0x28de62,
// ModeManager::setModeInternal @0x28dad8 and GameMode::updateLoading @0x288e14.)
internal class HammermanDefendHomeDataMessage : Message
{
	private const int AttackSourceDirect = 1;

	internal HammermanArmyPredictor.Fleet Fleet;

	// Client cave mode (ClientAvatar.HammermanAttackerIdFor): bit 0 = apply the
	// client's Hammerman fleet data, bit 1 = start the AI. 3 = the live defence.
	internal int Mode = 3;

	// -> LogicLevel::setCurrentTileIndex. -1 = no map tile, as for every direct
	// attack: ModeManager::setGameMode (@0x28defc) then leaves GameMain's
	// "attacked map tile" marker (+0x16c/+0x178) alone, and setBattleOver guards
	// every getNode with tile >= 0. (0 = the home node, region 0 node 0.)
	internal int TileIndex = -1;

	public HammermanDefendHomeDataMessage(Device client)
		: base(client)
	{
		Identifier = 24107;
	}

	internal override void Encode()
	{
		ClientAvatar avatar = Device.Player.Avatar;
		Device.PlayerState = State.IN_BATTLE;
		avatar.CalculateAvatarExp();
		avatar.homeBaseManager.ProcessHomeBase();

		Data.AddInt(0);
		string home = new Regex("\\s").Replace(avatar.homeBaseManager.jsonObject.ToString(), "");
		Data.AddLong(DateTime.UtcNow.Ticks);
		Data.AddString(avatar.Layout);
		Data.AddCompressed(home);
		Data.AddRange(avatar.Encode);
		Data.AddRange(avatar.EncodeHammermanAttacker(Fleet, Mode));

		Data.AddInt(AttackSourceDirect);
		Data.AddInt(0);
		Data.AddInt(TileIndex);
		Data.AddInt(0);
		Data.AddInt(0);
		Data.AddInt(OwnHomeDataMessage.ClientUnixTimeFor(avatar.UserID));
		Data.AddInt(0);
		Data.AddInt(0);
	}
}
