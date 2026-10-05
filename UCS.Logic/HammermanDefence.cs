using System.IO;
using UCS.Core;
using UCS.Logic.Manager;

namespace UCS.Logic;

// Hammerman Strikes Back live defence. The 30.125 client's Defend button sends
// an EMPTY 14185 as a pure notification: by the time the message leaves, the
// client has already setTransition(5), remembered its home tile and reloaded
// home from its own cached level — the battle is started and fought entirely
// client-side (LogicGameMode::startHammermanAttack -> new LogicNpcAttack(level,
// isHammerman=true); waves from events.csv row 7 + commodity 17000005, the
// stage). The server must NOT answer with a NpcData — that installs an
// npc-ATTACK game mode and turns the defence into the player attacking an
// island. The client decides the outcome locally without reporting it (14116
// is dead in 30.125; the progress-bump increaseCurrentEventProgress is nopped
// by our client patch), so the server settles outcome-agnostically: arm on the
// Defend press, settle (stage+1, cap 7) when the armed player next comes home.
internal static class HammermanDefence
{
	internal const int MaxStage = 7;

	internal static void Arm(ClientAvatar avatar)
	{
		avatar.HammermanAttackArmed = true;
		Logger.Write($"[Hammerman] armed live defence for player {avatar.UserID}: stage {avatar.HammermanStage}");
		Save(avatar);
	}

	internal static void SettleIfArmed(ClientAvatar avatar)
	{
		if (avatar == null || !avatar.HammermanAttackArmed)
		{
			return;
		}
		avatar.HammermanAttackArmed = false;
		int previousStage = avatar.HammermanStage;
		if (previousStage < MaxStage)
		{
			avatar.HammermanStage = previousStage + 1;
		}
		// hammerman ("Victoriously defend against <n> Lt. Hammerman troops" =
		// Hammer Down): the client counts troops killed via
		// hammermanTroopsKilled (@0x2a4018) during the native defence — the
		// outcome-agnostic settle treats the defended wave as held, so credit
		// the wave's full fleet (the predictor = exactly what the Defend panel
		// and the wave deploy).
		HammermanArmyPredictor.Fleet fleet = HammermanArmyPredictor.ComputeFleet(previousStage);
		int troops = 0;
		if (fleet?.Boats != null)
		{
			for (int i = 0; i < fleet.Boats.Count; i++)
			{
				troops += fleet.Boats[i].Count;
			}
		}
		if (troops > 0)
		{
			Achievements.Bump(avatar, "hammerman", null, troops, "hammerman defence settled");
		}
		Logger.Write($"[Hammerman] settled defence for player {avatar.UserID}: stage {previousStage} -> {avatar.HammermanStage} (fleet {troops} troops)");
		Save(avatar);
	}

	private static void Save(ClientAvatar avatar)
	{
		File.WriteAllText(avatar.PPFilePath, avatar.SaveTOJSONHBVer);
	}
}
