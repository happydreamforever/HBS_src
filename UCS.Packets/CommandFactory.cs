using System;
using System.Collections.Generic;
using UCS.Helpers;
using UCS.Packets.Commands.Client;
using UCS.Packets.Commands.Client.Battle;
using UCS.Packets.Commands.Server;

namespace UCS.Packets;

internal class CommandFactory
{
	public static Dictionary<int, Type> Commands;

	public CommandFactory()
	{
		bool flag = Convert.ToBoolean(ConfigurationManager.AppSettings["enableBaseCommand"]);
		Dictionary<int, Type> dictionary = new Dictionary<int, Type>
		{
			{
				603,
				typeof(EndCombatCommand)
			},
			{
				508,
				typeof(TrainUnitCommand)
			},
			{
				509,
				typeof(DebugCommand)
			},
			{
				513,
				typeof(DebugCommand)
			},
			{
				539,
				typeof(DebugCommand)
			}
		};
		Dictionary<int, Type> dictionary2 = new Dictionary<int, Type>
		{
			{
				1,
				typeof(AttackPlayerCommand)
			},
			{
				// LogicSabotageCommand. The client echoes force-executed server
				// commands back in 14102; without a decoder for id 9 the reader
				// was left mid-command and the echo's tail ([123][subtick]) got
				// reparsed as an AttackPlayerCommand on a garbage target.
				9,
				typeof(SabotageCommand)
			},
			{
				3,
				typeof(ChangeAvatarNameCommand)
			},
			{
				5,
				typeof(DiamondsAddedCommand)
			},
			{
				7,
				typeof(AddMapTileCommand)
			},
			{
				500,
				typeof(BuyBuildingCommand)
			},
			{
				501,
				typeof(MoveBuildingCommand)
			},
			{
				544,
				typeof(SwapLandingBoatsCommand)
			},
			{
				502,
				typeof(UpgradeBuildingCommand)
			},
			{
				583,
				typeof(Command583)
			},
			{
				590,
				typeof(Command590)
			},
			{
				504,
				typeof(SpeedUpConstructionCommand)
			},
			{
				505,
				typeof(CancelConstructionCommand)
			},
			{
				506,
				typeof(CollectResourcesCommand)
			},
			{
				534,
				typeof(CollectResourceShipCommand)
			},
			{
				603,
				typeof(EndCombatCommand)
			},
			{
				604,
				typeof(CastSpellCommand)
			},
			{
				605,
				typeof(DeployLandingShipCommand)
			},
			{
				606,
				typeof(UseHeroAbilityCommand)
			},
			{
				510,
				typeof(BuyTrapCommand)
			},
			{
				503,
				typeof(SellBuildingCommand)
			},
			{
				507,
				typeof(ClearObstacleCommand)
			},
			{
				508,
				typeof(TrainUnitCommand)
			},
			{
				509,
				typeof(CancelUnitProductionCommand)
			},
			{
				513,
				typeof(SpeedUpTrainingCommand)
			},
			{
				539,
				typeof(TrainAllCommand)
			},
			{
				542,
				typeof(DebugCommand)
			},
			{
				// LogicCreatePrototypeCommand (weapon lab). Was DebugCommand, which
				// decodes nothing — the reader stayed mid-command and every later
				// command in the batch was parsed from garbage.
				543,
				typeof(CreatePrototypeCommand)
			},
			{
				545,
				typeof(DebugCommand)
			},
			{
				546,
				typeof(DebugCommand)
			},
			{
				521,
				typeof(ClaimAchievementRewardCommand)
			},
			{
				522,
				typeof(CreateArtifactCommand)
			},
			{
				523,
				typeof(SpeedUpCreateArtifactCommand)
			},
			{
				524,
				typeof(ScrapArtifactCommand)
			},
			{
				525,
				typeof(StoreArtifactCommand)
			},
			{
				537,
				typeof(CancelArtifactProductionCommand)
			},
			{
				528,
				typeof(UpgradeHeroAbilityCommand)
			},
			{
				515,
				typeof(CancelUpgradeUnitCommand)
			},
			{
				516,
				typeof(UpgradeUnitCommand)
			},
			{
				517,
				typeof(SpeedUpUpgradeUnitCommand)
			},
			{
				551,
				typeof(SelectHeroCommand)
			},
			{
				552,
				typeof(SelectHeroAbilityCommand)
			},
			{
				553,
				typeof(MarkHeroSeenCommand)
			},
			{
				585,
				typeof(ClearMegabaseBattleResultCommand)
			},
			{
				586,
				typeof(SetMegabaseIntroPhaseCommand)
			},
			{
				588,
				typeof(SetPlayerBaseNote)
			},
			{
				589,
				typeof(SpawnBottleCommand)
			},
			{
				592,
				typeof(ClaimTreasureCommand)
			},
			{
				593,
				typeof(ExploreTileCommand)
			},
			{
				594,
				typeof(BuyResourceBundleCommand)
			},
			{
				595,
				typeof(MissionProgressCommand)
			},
			{
				596,
				typeof(StartMissionCommand)
			},
			{
				598,
				typeof(RematchMakePlayerCommand)
			},
			{
				700,
				typeof(HackBitsCommand)
			},
			{
				// LogicStartDeepseaCommand — start a submarine dive. Payload int,int
				// + subtick (see the class). Unknown before: its 14102 batch was
				// dropped from this command on.
				581,
				typeof(StartDeepseaCommand)
			},
			{
				// LogicClaimDeepseaCommand — collect a finished dive (the
				// Submariner achievement trigger). Payload: subtick only.
				582,
				typeof(ClaimDeepseaCommand)
			},
			{
				// LogicCoopMissionCompletedCommand — the client's mission-complete
				// echo; carries the mission vps (Co-operator). Server summary stays
				// authoritative for the bump.
				12,
				typeof(CoopMissionCompletedCommand)
			}
		};
		Commands = (flag ? dictionary2 : dictionary);
	}
}
