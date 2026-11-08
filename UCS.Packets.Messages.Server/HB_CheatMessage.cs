using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Newtonsoft.Json.Linq;
using UCS.Core;
using UCS.Database;
using UCS.Core.Network;
using UCS.Files.CSV_Logic;
using UCS.Helpers;
using UCS.Helpers.List;
using UCS.Logic;
using UCS.Logic.Clan.StreamEntry.Entries;
using UCS.Logic.DataSlots;
using UCS.Logic.Manager;
using UCS.Logic.Util;
using UCS.Packets.Commands.Server;

namespace UCS.Packets.Messages.Server;

internal class HB_CheatMessage : Message
{
	public string ChatMessage;

	public HB_CheatMessage(Device client)
		: base(client)
	{
		Identifier = 24315;
	}

	internal override void Encode()
	{
		string text = ChatMessage.Remove(0, 1);
		string[] array = Device.Player.CheatWithString(text);
		bool flag = true;
		switch (array[0])
		{
		case "":
			new HB_CheatMessage(Device)
			{
				ChatMessage = Device.Player.Avatar.LastHBCheatCommand
			}.Send();
			flag = false;
			break;
		case "help":
			Device.SendCommandFeedback("请在信箱查看命令帮助。");
			break;
		case "me":
		case "whoami":
			Device.SendCommandFeedback($"你的玩家ID：{Device.Player.Avatar.UserID}\n你的Token：{Device.Player.Avatar.UserToken}\n你的名字：{Device.Player.Avatar.AvatarName}\n注册时间(UTC)：{TimeManager.getDateTimeByTimeStamp(Device.Player.Avatar.RegistrationTime)}");
			break;
		case "playerinfo":
			if (!Device.Player.Avatar.IsAdmin)
			{
				Device.CommandFailedNoPermission(180);
			}
			else if (array.Length == 1 || array.Length == 2)
			{
				long num6 = ((array.Length != 1) ? Convert.ToInt64(array[1]) : Device.Player.Avatar.UserID);
				if (num6 <= 0 || !GameStateStore.Exists($"Saves/pp/{num6}.json"))
				{
					Device.SendCommandFeedback($"Player {num6} does not exist in MongoDB.");
					break;
				}
				ClientAvatar clientAvatar = new ClientAvatar();
				clientAvatar.homeBaseManager = new HomeBaseManager(num6, "testtesttoken");
				clientAvatar.LoadFromJSONHBSimple(num6, "testtesttoken");
				StringBuilder stringBuilder = new StringBuilder();
				stringBuilder.Append("名称: " + clientAvatar.AvatarName + "\n");
				stringBuilder.Append($"玩家ID: {clientAvatar.UserID}\n");
				stringBuilder.Append("玩家标签: " + HashTagCodeGenerator.m_instance.ToCode(clientAvatar.UserID) + "\n");
				stringBuilder.Append($"经验等级: {clientAvatar.AvatarLevel}\n");
				stringBuilder.Append($"经验值: {clientAvatar.AvatarExp} / {((ExperienceLevels)CSVManager.Tables.GetWithGlobalID(11000000 + clientAvatar.AvatarLevel - 1)).ExpPoints}\n");
				stringBuilder.Append($"钻石数: {clientAvatar.Resource_Diamonds}\n");
				stringBuilder.Append($"黄金: {clientAvatar.Resource_Resource1} / {clientAvatar.Cap_Resource1}\n");
				stringBuilder.Append($"木材: {clientAvatar.Resource_Resource2} / {clientAvatar.Cap_Resource2}\n");
				stringBuilder.Append($"石材: {clientAvatar.Resource_Resource3} / {clientAvatar.Cap_Resource3}\n");
				stringBuilder.Append($"钢材: {clientAvatar.Resource_Resource4} / {clientAvatar.Cap_Resource4}\n");
				stringBuilder.Append($"司令部等级: {clientAvatar.HQLevel + 1}\n");
				stringBuilder.Append($"奖牌数: {clientAvatar.m_vScore}\n");
				stringBuilder.Append($"冠军计数器: {clientAvatar.NumberOnePosCounter}\n");
				stringBuilder.Append($"注册时间(UTC): {TimeManager.getDateTimeByTimeStamp(clientAvatar.RegistrationTime)}\n");
				stringBuilder.Append("基地岛屿类型: " + clientAvatar.Layout + "\n");
				stringBuilder.Append("上个命令: " + clientAvatar.LastHBCheatCommand + "\n");
				stringBuilder.Append($"英雄: {clientAvatar.Commodity_SelectedHero}\n");
				stringBuilder.Append($"管理员: {clientAvatar.IsAdmin}\n");
				stringBuilder.Append($"被封禁: {clientAvatar.AccountBanned}\n");
				stringBuilder.Append($"解封时间(UTC): {TimeManager.getDateTimeByTimeStamp(clientAvatar.AccountBanTime)}\n");
				stringBuilder.Append("封禁理由: " + clientAvatar.AccountBanReason + "\n");
				Device.SendCommandFeedback(stringBuilder.ToString());
			}
			break;
		case "attack":
		case "atk":
			if (array.Length == 1)
			{
				new CommandFeedback(Device)
				{
					FeedbackMessage = "已对自己发起攻击。"
				}.Send();
				new NpcDataMessage(Device)
				{
					LevelID = 0
				}.Send();
			}
			else if (array.Length == 2)
			{
				new CommandFeedback(Device)
				{
					FeedbackMessage = "已发起攻击。"
				}.Send();
				new NpcDataMessage(Device)
				{
					LevelID = Convert.ToInt32(array[1])
				}.Send();
			}
			break;
		case "atkp":
		case "attackplayer":
			if (array.Length == 1)
			{
				new CommandFeedback(Device)
				{
					FeedbackMessage = "已发起对自己的攻击。"
				}.Send();
				new EnemyHomeDataMessage(Device)
				{
					EnemyPlayerID = Device.Player.Avatar.UserID
				}.Send();
			}
			else if (array.Length == 2)
			{
				new CommandFeedback(Device)
				{
					FeedbackMessage = $"已发起对 玩家 {Convert.ToInt32(array[1])} 的攻击。"
				}.Send();
				new EnemyHomeDataMessage(Device)
				{
					EnemyPlayerID = Convert.ToInt64(array[1])
				}.Send();
			}
			break;
		case "atkran":
		case "attackrandom":
			if (array.Length >= 3 && HBCheatManager.LAYOUT_NAMES.Contains(array[1]))
			{
				int baseGeneratorSeed2 = -1;
				if (array.Length >= 4)
				{
					baseGeneratorSeed2 = Convert.ToInt32(array[3]);
				}
				new CommandFeedback(Device)
				{
					FeedbackMessage = "已发起随机攻击。"
				}.Send();
				new NpcDataMessage(Device)
				{
					LevelID = 1,
					doGenerateBase = true,
					LayoutOverride = array[1],
					RandomBaseDefenseValue = Convert.ToInt32(array[2]),
					BaseGeneratorSeed = baseGeneratorSeed2
				}.Send();
			}
			break;
		case "scoutrandom":
		case "scoutran":
			if (array.Length >= 3 && HBCheatManager.LAYOUT_NAMES.Contains(array[1]))
			{
				int baseGeneratorSeed = -1;
				if (array.Length >= 4)
				{
					baseGeneratorSeed = Convert.ToInt32(array[3]);
				}
				new CommandFeedback(Device)
				{
					FeedbackMessage = "已发起随机攻击。"
				}.Send();
				new NpcDataMessage(Device)
				{
					LevelID = 1,
					doGenerateBase = true,
					ScoutMode = true,
					LayoutOverride = array[1],
					RandomBaseDefenseValue = Convert.ToInt32(array[2]),
					BaseGeneratorSeed = baseGeneratorSeed
				}.Send();
			}
			break;
		case "attackbuilding":
		case "atkbd":
			if (array.Length == 2)
			{
				new CommandFeedback(Device)
				{
					FeedbackMessage = $"已发起对建筑 {Convert.ToInt32(array[1])} 的攻击。"
				}.Send();
				new NpcDataMessage(Device)
				{
					LevelID = 2,
					SingleTypeBuildingGlobalID = Convert.ToInt32(array[1]),
					LayoutOverride = "harbor"
				}.Send();
			}
			break;
		case "visitp":
		case "scoutp":
		case "visitplayer":
		case "scoutplayer":
			if (array.Length == 1)
			{
				new VisitedHomeDataMessage(Device)
				{
					PlayerID = Device.Player.Avatar.UserID
				}.Send();
			}
			else if (array.Length == 2)
			{
				new VisitedHomeDataMessage(Device)
				{
					PlayerID = Convert.ToInt32(array[1])
				}.Send();
			}
			break;
		case "atklvl":
		case "attacklevel":
		{
			string layoutOverride = text.Split(new char[1] { ' ' }, 3)[1];
			string text5 = text.Split(new char[1] { ' ' }, 3)[2];
			if (text5.Length > 0)
			{
				new NpcDataMessage(Device)
				{
					LayoutOverride = layoutOverride,
					LevelOverride = text5,
					WarFactoryArtifactType = 0,
					ScoutMode = false
				}.Send();
			}
			else
			{
				Device.SendCommandFeedback("/atklvl <layout> <文件路径>\n示例: /atklvl playerbase Gamefiles/playerbase.json");
			}
			break;
		}
		case "sctlvl":
		case "scoutlevel":
		{
			string layoutOverride = text.Split(new char[1] { ' ' }, 3)[1];
			string text5 = text.Split(new char[1] { ' ' }, 3)[2];
			if (text5.Length > 0)
			{
				new NpcDataMessage(Device)
				{
					LayoutOverride = layoutOverride,
					LevelOverride = text5,
					WarFactoryArtifactType = 0,
					ScoutMode = true
				}.Send();
			}
			else
			{
				Device.SendCommandFeedback("/sctlvl <layout> <文件路径>\n示例: /sctlvl playerbase Gamefiles/playerbase.json");
			}
			break;
		}
		case "newge":
		{
			double newGenerator_Difficulty = double.NaN;
			if (array.Length == 2)
			{
				try
				{
					newGenerator_Difficulty = Convert.ToDouble(array[1]);
				}
				catch (FormatException)
				{
					Device.SendCommandFeedback("数字格式有误: " + array[1] + "，所以使用默认值。");
				}
			}
			new NpcDataMessage(Device)
			{
				LevelID = 1,
				doNewGenerateBase = true,
				NewGenerator_Difficulty = newGenerator_Difficulty,
				ScoutMode = false,
				LayoutOverride = "playerbase"
			}.Send();
			break;
		}
		case "newge2":
		{
			double newGenerator_Difficulty = double.NaN;
			if (array.Length == 2)
			{
				try
				{
					newGenerator_Difficulty = Convert.ToDouble(array[1]);
				}
				catch (FormatException)
				{
					Device.SendCommandFeedback("数字格式有误: " + array[1] + "，所以使用默认值。");
				}
			}
			new NpcDataMessage(Device)
			{
				LevelID = 1,
				doNewGenerateBase = true,
				NewGenerator_Difficulty = newGenerator_Difficulty,
				ScoutMode = true,
				LayoutOverride = "playerbase"
			}.Send();
			break;
		}
		case "editor":
			if (array.Length == 2)
			{
				new NpcDataMessage(Device)
				{
					LevelID = 1,
					doLoadEditorBase = true,
					EditorXlsxName = array[1],
					ScoutMode = false
				}.Send();
			}
			break;
		case "editor2":
			if (array.Length == 2)
			{
				new NpcDataMessage(Device)
				{
					LevelID = 1,
					doLoadEditorBase = true,
					EditorXlsxName = array[1],
					ScoutMode = true
				}.Send();
			}
			break;
		case "place":
			if (array.Length == 4 || array.Length == 5)
			{
				JObject jsonObject3 = Device.Player.homeBaseManager.jsonObject;
				JArray jArray6 = (JArray)jsonObject3["buildings"];
				JArray jArray7 = (JArray)jsonObject3["obstacles"];
				JArray jArray8 = (JArray)jsonObject3["decos"];
				JArray jArray9 = (JArray)jsonObject3["traps"];
				int num5 = Convert.ToInt32(array[3]);
				JObject jObject2 = new JObject
				{
					{
						"x",
						Convert.ToInt32(array[1])
					},
					{
						"y",
						Convert.ToInt32(array[2])
					},
					{ "data", num5 }
				};
				jObject2["lvl"] = ((array.Length == 5) ? (Convert.ToInt32(array[4]) - 1) : 0);
				switch (num5 / 1000000)
				{
				case 1:
					if (num5 <= 1000200)
					{
						jArray6.Add(jObject2);
					}
					break;
				case 8:
					if (num5 <= 8000008)
					{
						jArray7.Add(jObject2);
					}
					break;
				case 12:
					if (num5 <= 12000002)
					{
						jArray9.Add(jObject2);
					}
					break;
				case 18:
					if (num5 <= 18000244)
					{
						jArray8.Add(jObject2);
					}
					break;
				}
				Device.SendCommandFeedback($"已在 ({array[1]},{array[1]}) 放置 {num5}。");
				new OwnHomeDataMessage(Device).Send();
			}
			else
			{
				Device.SendCommandFeedback("/place <X坐标> <Y坐标> <全局ID> [<等级>]\n放置建筑(1000000)/陷阱(12000000)/障碍物(8000000)/装饰(18000000)\n【注意：可能会引起闪退并污染存档！！！！】");
			}
			break;
		case "wall":
		{
			if (array.Length == 5 && int.TryParse(array[1], out int wallX1) && int.TryParse(array[2], out int wallY1) && int.TryParse(array[3], out int wallX2) && int.TryParse(array[4], out int wallY2))
			{
				// Wall = buildings.csv named row 19 -> gid 1000019, no level
				// rows, so entries use lvl 0 (the statue convention; see
				// WallPlacer). The client renders it as barbed wire from the
				// csv ExportName; the shop never offers it because the Wall
				// class row has CanBuy=false.
				JObject wallHome = Device.Player.homeBaseManager.jsonObject;
				HashSet<string> occupiedTiles = WallPlacer.CollectOccupiedTiles(wallHome, BuildingFootprint);
				int wallsPlaced = WallPlacer.PlaceWalls(wallHome, wallX1, wallY1, wallX2, wallY2, occupiedTiles);
				Device.Player.homeBaseManager.ProcessAndSave();
				new OwnHomeDataMessage(Device).Send();
				Device.SendCommandFeedback($"Placed {wallsPlaced} wall(s) on the perimeter ({wallX1},{wallY1})-({wallX2},{wallY2}).");
				Logger.Write($"[Wall] placed {wallsPlaced} walls for player {Device.Player.Avatar.UserID}.");
			}
			else
			{
				Device.SendCommandFeedback("/wall <x1> <y1> <x2> <y2>\nPlace barbed-wire walls along the rectangle perimeter (inclusive corners; a flat rectangle draws a line). Tiles already occupied are skipped.\n/wallclear removes all walls.");
			}
			break;
		}
		case "wallclear":
		{
			int wallsRemoved = WallPlacer.ClearWalls(Device.Player.homeBaseManager.jsonObject);
			Device.Player.homeBaseManager.ProcessAndSave();
			new OwnHomeDataMessage(Device).Send();
			Device.SendCommandFeedback($"Removed {wallsRemoved} wall(s).");
			break;
		}
		case "getstatue":
			if (array.Length >= 4)
			{
				int[] source = new int[12]
				{
					1000012, 1000013, 1000014, 1000039, 1000040, 1000041, 1000042, 1000043, 1000044, 1000045,
					1000046, 1000047
				};
				JObject jsonObject2 = Device.Player.homeBaseManager.jsonObject;
				JArray jArray5 = (JArray)jsonObject2["buildings"];
				for (int i = 0; i < jArray5.Count; i++)
				{
					if (jArray5[i].Value<int>("data") == 1000011)
					{
						int num3 = Convert.ToInt32(array[1]) + 1000000;
						jArray5[i]["artifact_prod"]["id"] = (source.Contains(num3) ? num3 : 1000013);
						jArray5[i]["artifact_prod"]["a"] = Convert.ToInt32(array[2]);
						jArray5[i]["artifact_prod"]["b"] = Convert.ToInt32(array[3]);
						jArray5[i]["artifact_prod"]["t"] = ((array.Length == 5) ? Convert.ToInt32(array[4]) : 0);
					}
				}
				new OwnHomeDataMessage(Device).Send();
				Device.SendCommandFeedback("已更改神庙内的神像。");
			}
			else
			{
				Device.SendCommandFeedback("/getstatue <简化的神像建筑ID> <加成类型> <加成百分比> [<剩余时间>]\n在神庙里获得一个雕像。简化的建筑ID要减去1000000。\n简化的神像建筑ID：绿12,13,14; 蓝30,40,41; 红42,43,44; 紫45,46,47\n简化的加成ID：金产0,木产1,石产2,铁产3,红血4,蓝血5,红攻6,蓝攻7,能8,资源9,水晶10,全产11\n如果有<剩余时间>，则雕像还要过一段时间才能建造完成。");
			}
			break;
		case "removestatue":
		{
			if (array.Length != 1)
			{
				break;
			}
			JObject jsonObject4 = Device.Player.homeBaseManager.jsonObject;
			JArray jArray10 = (JArray)jsonObject4["buildings"];
			for (int m = 0; m < jArray10.Count; m++)
			{
				if (jArray10[m].Value<int>("data") == 1000011)
				{
					jArray10[m]["artifact_prod"] = new JObject();
				}
			}
			new OwnHomeDataMessage(Device).Send();
			Device.SendCommandFeedback("已移除神庙里的神像。");
			break;
		}
		case "setboat":
			if (array.Length == 4)
			{
				if (Convert.ToInt32(array[3]) < 0)
				{
					Logger.WriteDebug("登陆艇搭载部队数小于0时会闪退。");
					break;
				}
				int num7 = Convert.ToInt32(array[1]);
				Device.Player.Avatar.BoatsInfo[num7].Data = Convert.ToInt32(array[2]);
				Device.Player.Avatar.BoatsInfo[num7].Value = Convert.ToInt32(array[3]);
				new OwnHomeDataMessage(Device).Send();
				Device.SendCommandFeedback($"已更改登陆艇 {num7} 的搭载部队。");
			}
			else
			{
				Device.SendCommandFeedback("/setboat <boat_index> <character_global_id> <count>");
			}
			break;
		case "sabotage":
		{
			// Test hook: push a full sabotage to this client without
			// pressing the button - the same sequence the real 14311 flow
			// sends. /sabotage [<base>] [heal]: no base picks the alliance's
			// first alive base; "heal" re-arms a drained base first (State 2
			// bases answer NothingLeft - the "No more defensive buildings
			// left to sabotage" toast). The defense only blows up while the
			// client is VIEWING that base; fired from the home map the
			// effect command drops client-side (tile mismatch) and only the
			// server-side counters move.
			int cheatBase = (array.Length >= 2 && int.TryParse(array[1], out int cheatBaseValue)) ? cheatBaseValue : 0;
			bool cheatHeal = array.Length >= 3 && array[2].Equals("heal", StringComparison.OrdinalIgnoreCase);
			string cheatOutcome = CoopSabotagePush.CheatSabotage(Device, cheatBase, cheatHeal);
			Device.SendCommandFeedback("/sabotage -> " + cheatOutcome);
			break;
		}
		case "hmstage":
		case "hmwave":
		case "hammerman":
			// The wave the Defend panel and the map badge draw is commodity 17000005
			// of the home data blob, and the server is the only thing that can write
			// it (the client's own writers are gated off), so this sets the number the
			// client will show and what the next defence plays at once.
			if (array.Length == 2 && int.TryParse(array[1], out int hmStage))
			{
				if (hmStage < ClientAvatar.HammermanEventProgress || hmStage > ClientAvatar.HammermanMaxStage)
				{
					Device.SendCommandFeedback($"波次必须在 {ClientAvatar.HammermanEventProgress} 到 {ClientAvatar.HammermanMaxStage} 之间。");
					break;
				}

				ClientAvatar hmAvatar = Device.Player.Avatar;
				hmAvatar.HammermanStage = hmStage;
				hmAvatar.HammermanEventCompleted = false;
				hmAvatar.HammermanPendingStage = 0;
				hmAvatar.HammermanPendingWins = false;
				VictoryPointManager.PersistAvatar(hmAvatar);
				Logger.Write($"[Hammerman] cheat set wave {hmStage} for player {hmAvatar.UserID}.");
				new OwnHomeDataMessage(Device).Send();
				Device.SendCommandFeedback($"已将哈莫曼反击的波次设为 {hmStage}（共 {ClientAvatar.HammermanMaxStage} 波）。");
			}
			else
			{
				Device.SendCommandFeedback("/hmstage <1-7>\n设置哈莫曼反击的波次，立即改变防御面板显示的舰队。");
			}
			break;
		case "drtstage":
		case "drt":
			// The stage the client shows and scales the island to is the map
			// node subtype -(stage+3) built from this value (plus every number
			// the client derives from it), re-stated by the OwnHomeData below.
			if (array.Length == 2 && int.TryParse(array[1], out int drtStage))
			{
				if (drtStage < ClientAvatar.DrTFirstStage || drtStage > ClientAvatar.DrTMaxStage)
				{
					Device.SendCommandFeedback($"阶段必须在 {ClientAvatar.DrTFirstStage} 到 {ClientAvatar.DrTMaxStage} 之间。");
					break;
				}

				ClientAvatar drtAvatar = Device.Player.Avatar;
				drtAvatar.DrTStage = drtStage;
				VictoryPointManager.PersistAvatar(drtAvatar);
				Logger.Write($"[DrT] cheat set stage {drtStage} for player {drtAvatar.UserID}.");
				new OwnHomeDataMessage(Device).Send();
				Device.SendCommandFeedback($"已将恐怖博士的阶段设为 {drtStage}（共 {ClientAvatar.DrTMaxStage} 阶）。");
			}
			else
			{
				Device.SendCommandFeedback("/drtstage <1-7>\n设置恐怖博士热带岛的阶段，立即改变地图节点的名称、等级徽章与进攻基地。");
			}
			break;
		case "ghstage":
		case "gh":
		case "gearheart":
			// Same as /drtstage for the War Factory: the stage the client
			// shows is the node's 0x54 field, re-stated by the OwnHomeData
			// below.
			if (array.Length == 2 && int.TryParse(array[1], out int ghStage))
			{
				if (ghStage < ClientAvatar.GearheartFirstStage || ghStage > ClientAvatar.GearheartMaxStage)
				{
					Device.SendCommandFeedback($"阶段必须在 {ClientAvatar.GearheartFirstStage} 到 {ClientAvatar.GearheartMaxStage} 之间。");
					break;
				}

				ClientAvatar ghAvatar = Device.Player.Avatar;
				ghAvatar.GearheartStage = ghStage;
				VictoryPointManager.PersistAvatar(ghAvatar);
				Logger.Write($"[Gearheart] cheat set stage {ghStage} for player {ghAvatar.UserID}.");
				new OwnHomeDataMessage(Device).Send();
				Device.SendCommandFeedback($"已将战争工厂（吉尔哈特）的阶段设为 {ghStage}（共 {ClientAvatar.GearheartMaxStage} 阶）。");
			}
			else
			{
				Device.SendCommandFeedback("/ghstage <1-7>\n设置战争工厂（吉尔哈特）的阶段，立即改变地图节点的等级徽章与战斗标题。");
			}
			break;
		case "cleartroops":
		{
			for (int k = 0; k < 8; k++)
			{
				Device.Player.Avatar.BoatsInfo[k].Value = 0;
			}
			new OwnHomeDataMessage(Device).Send();
			Device.SendCommandFeedback("已清空登陆艇的所有搭载部队。");
			break;
		}
		case "troopcount":
			if (array.Length == 2)
			{
				int num4 = Convert.ToInt32(array[1]);
				if (num4 > 10000)
				{
					Logger.WriteDebug("为了您的手机的健康，登陆艇每艘搭载部队数不能超过10000。");
					break;
				}
				if (num4 < 0)
				{
					Logger.WriteDebug("登陆艇搭载部队数小于0时会闪退。");
					break;
				}
				for (int j = 0; j < 8; j++)
				{
					Device.Player.Avatar.BoatsInfo[j].Value = num4;
				}
				new OwnHomeDataMessage(Device).Send();
				Device.SendCommandFeedback("已移除神庙里的神像。");
			}
			else
			{
				Device.SendCommandFeedback("/troopcount <count>\n更改每艘登陆艇的部队数量。");
			}
			break;
		case "removeobstacles":
		{
			JObject jsonObject = Device.Player.homeBaseManager.jsonObject;
			jsonObject["obstacles"] = new JArray();
			new CommandFeedback(Device)
			{
				FeedbackMessage = "已清除所有障碍物。"
			}.Send();
			new OwnHomeDataMessage(Device).Send();
			break;
		}
		case "th":
		case "hq":
			if (array.Length == 2)
			{
				int num2 = Convert.ToInt32(array[1]);
				if (num2 <= 21 && num2 >= 1)
				{
					string json = File.ReadAllText($"Gamefiles/level/reference/hq{num2}.json");
					JObject jsonObject = JObject.Parse(json);
					Device.Player.homeBaseManager.jsonObject = jsonObject;
					new OwnHomeDataMessage(Device).Send();
				}
			}
			else
			{
				new OutOfSyncMessage(Device).Send();
			}
			break;
		case "ting":
		case "Ting":
		{
			string json = File.ReadAllText("Gamefiles/level/reference/hq20_ting.json");
			JObject jsonObject = JObject.Parse(json);
			Device.Player.homeBaseManager.jsonObject = jsonObject;
			new CommandFeedback(Device)
			{
				FeedbackMessage = "已将基地设为Ting的基地。"
			}.Send();
			new OwnHomeDataMessage(Device).Send();
			break;
		}
		case "easy":
		{
			string json = File.ReadAllText("Gamefiles/level/easy.json");
			JObject jsonObject = JObject.Parse(json);
			Device.Player.homeBaseManager.jsonObject = jsonObject;
			new CommandFeedback(Device)
			{
				FeedbackMessage = "已将基地全满。"
			}.Send();
			new OwnHomeDataMessage(Device).Send();
			break;
		}
		case "upgrade":
			Device.Player.homeBaseManager.UpgradeToMax();
			new CommandFeedback(Device)
			{
				FeedbackMessage = "已将所有建筑升至满级。"
			}.Send();
			new OwnHomeDataMessage(Device).Send();
			break;
		case "tsarbomba":
		{
			string json = File.ReadAllText("Gamefiles/level/empty.json");
			JObject jsonObject = JObject.Parse(json);
			Device.Player.homeBaseManager.jsonObject = jsonObject;
			new CommandFeedback(Device)
			{
				FeedbackMessage = "已清空自己的基地。"
			}.Send();
			new OwnHomeDataMessage(Device).Send();
			break;
		}
		case "vp":
		case "trophy":
			if (array.Length > 1)
			{
				Device.Player.Avatar.m_vScore = Convert.ToInt32(array[1]);
			}
			new OwnHomeDataMessage(Device).Send();
			break;
		case "mb":
		case "megabase":
			if (array.Length > 1)
			{
				Device.Player.Avatar.MegabaseCompletedStageCount = Convert.ToInt32(array[1]);
				// Keep the ranking score consistent with the new stage count
				// (no destroyed/total buildings tracked per stage yet).
				Device.Player.Avatar.MegabaseScore = Level.calculateMegabaseScore(
					Device.Player.Avatar.MegabaseCompletedStageCount, 0, 0);
			}
			new OwnHomeDataMessage(Device).Send();
			break;
		case "rename":
			if (array.Length == 2)
			{
				string avatarName = text.Split(new char[1] { ' ' }, 2)[1];
				new AvailableServerCommandMessage(Device)
				{
					server_command = new ChangeAvatarNameByAdminCommand(Device)
					{
						AvatarName = avatarName
					}
				}.Send();
				Device.Player.Avatar.AvatarName = avatarName;
			}
			break;
		case "diamondadd":
		case "diamonds":
		{
			if (Device.Player.Avatar.UserID != 100026L && !Device.Player.Avatar.IsAdmin)
			{
				Device.SendCommandFeedback("Only test player kkk or an administrator can use this command.");
			}
			else if (array.Length != 2 || !int.TryParse(array[1], out int diamondAmount) || diamondAmount <= 0)
			{
				Device.SendCommandFeedback("Usage: /diamondadd <positive amount>\nExample: /diamondadd 500");
			}
			else if (DiamondsAddedCommand.GrantFreeAndSend(Device, diamondAmount, out int diamondBalance, out string diamondError))
			{
				Device.SendCommandFeedback($"Added {diamondAmount} free diamonds. Server balance: {diamondBalance}.");
			}
			else
			{
				Device.SendCommandFeedback(diamondError);
			}
			break;
		}
		case "test":
			new AvailableServerCommandMessage(Device)
			{
				server_command = new ChangeAllianceRoleCommand(Device)
				{
					AllianceId = 0L,
					AllianceRole = 3
				}
			}.Send();
			break;
		case "msg":
			new DebugServerMessage(Device).Send();
			break;
		case "res":
		case "resource":
			if (array.Length > 2)
			{
				switch (array[1])
				{
				case "Diamonds":
					Device.Player.Avatar.Resource_Diamonds = Convert.ToInt32(array[2]);
					break;
				case "Resource1":
				case "Gold":
					Device.Player.Avatar.Resource_Resource1 = Convert.ToInt32(array[2]);
					break;
				case "Resource2":
				case "Wood":
					Device.Player.Avatar.Resource_Resource2 = Convert.ToInt32(array[2]);
					break;
				case "Resource3":
				case "Stone":
					Device.Player.Avatar.Resource_Resource3 = Convert.ToInt32(array[2]);
					break;
				case "Resource4":
				case "Iron":
					Device.Player.Avatar.Resource_Resource4 = Convert.ToInt32(array[2]);
					break;
				default:
					Device.SendCommandFeedback("暂不支持除了钻石和金木石铁的其他资源。");
					break;
				}
				new OwnHomeDataMessage(Device).Send();
			}
			else
			{
				Device.SendCommandFeedback("/resource <资源类型> <数量>\n/res -> /resource\n示例：/res Diamonds 14000 \n效果：钻石数量设为14000个。");
			}
			break;
		case "resadd":
		{
			if (Device.Player.Avatar.UserID != 100026L && !Device.Player.Avatar.IsAdmin)
			{
				Device.SendCommandFeedback("Only test player kkk or an administrator can use this command.");
			}
			else if (array.Length != 3 || !int.TryParse(array[2], out int resAmount))
			{
				Device.SendCommandFeedback("Usage: /resadd <Gold|Wood|Stone|Iron> <amount>\nExample: /resadd Wood 500");
			}
			else
			{
				int resGlobalId = DonateResourceAdminCommand.GlobalIdForName(array[1]);
				if (resGlobalId == 0)
				{
					Device.SendCommandFeedback("Unknown resource \"" + array[1] + "\". Use Gold, Wood, Stone or Iron.");
				}
				else if (DonateResourceAdminCommand.GrantAndSend(Device, resGlobalId, resAmount, out int resBalance, out int resApplied, out string resError))
				{
					Device.SendCommandFeedback($"Added {resApplied} (asked {resAmount}). Server balance: {resBalance}.");
				}
				else
				{
					Device.SendCommandFeedback(resError);
				}
			}
			break;
		}
		case "xp":
		case "experience":
			if (array.Length == 2 && Convert.ToInt32(array[1]) <= 80 && Convert.ToInt32(array[1]) >= 1)
			{
				Device.Player.Avatar.AvatarLevel = Convert.ToInt32(array[1]);
				new CommandFeedback(Device)
				{
					FeedbackMessage = "经验等级已设为 " + array[1] + " 级。"
				}.Send();
				new OwnHomeDataMessage(Device).Send();
			}
			if (array.Length > 2)
			{
				if (Convert.ToInt32(array[1]) <= 80 && Convert.ToInt32(array[1]) >= 1)
				{
					Device.Player.Avatar.AvatarLevel = Convert.ToInt32(array[1]);
				}
				Device.Player.Avatar.AvatarExp = Convert.ToInt32(array[2]);
				CommandFeedback commandFeedback = new CommandFeedback(Device);
				commandFeedback.FeedbackMessage = "经验已设为 " + array[1] + " 级 " + array[2] + " 经验。";
				commandFeedback.Send();
				new OwnHomeDataMessage(Device).Send();
			}
			break;
		case "layout":
		{
			string text4 = text.Split(new char[1] { ' ' }, 2)[1];
			if (array.Length > 1 && HBCheatManager.LAYOUT_NAMES.Contains(text4))
			{
				Device.Player.Avatar.Layout = "layout/" + text4 + ".level";
				Device.SendCommandFeedback("已将Layout改为 " + text4);
				new OwnHomeDataMessage(Device).Send();
			}
			else if (array.Length == 1)
			{
				Device.SendCommandFeedback("/layout <Layout>");
			}
			else
			{
				Device.SendCommandFeedback("未知的Layout名称： " + text4);
			}
			break;
		}
		case "maxlevel":
		{
			JObject jObject = JObject.Parse(File.ReadAllText("Config/maxlevel.json"));
			JArray jArray = jObject.Value<JArray>("CharacterLevel");
			JArray jArray2 = jObject.Value<JArray>("SpellLevel");
			JArray jArray3 = jObject.Value<JArray>("TrapLevel");
			JArray jArray4 = jObject.Value<JArray>("HeroAbilityLevel");
			Device.Player.Avatar.CharacterLevel = DataSlotList.CreateDataSlotListByJArray(jArray);
			Device.Player.Avatar.SpellLevel = DataSlotList.CreateDataSlotListByJArray(jArray2);
			Device.Player.Avatar.TrapLevel = DataSlotList.CreateDataSlotListByJArray(jArray3);
			Device.Player.Avatar.HeroAbilityLevel = DataSlotList.CreateDataSlotListByJArray(jArray4);
			new CommandFeedback(Device)
			{
				FeedbackMessage = "已将所有兵种、战舰能力、陷阱升至满级。"
			}.Send();
			new OwnHomeDataMessage(Device).Send();
			break;
		}
		case "clearlevel":
			Device.Player.Avatar.CharacterLevel = new List<DataSlot>();
			Device.Player.Avatar.SpellLevel = new List<DataSlot>();
			Device.Player.Avatar.TrapLevel = new List<DataSlot>();
			Device.Player.Avatar.HeroAbilityLevel = new List<DataSlot>();
			new CommandFeedback(Device)
			{
				FeedbackMessage = "已将所有兵种、战舰能力、陷阱降至1级。"
			}.Send();
			new OwnHomeDataMessage(Device).Send();
			break;
		case "say":
		case "broadcast":
			if (array.Length > 1)
			{
				ChatStreamEntry chatStreamEntry = new ChatStreamEntry();
				chatStreamEntry.SenderID = Device.Player.Avatar.UserID;
				chatStreamEntry.SenderName = Device.Player.Avatar.AvatarName;
				chatStreamEntry.SenderLevel = Device.Player.Avatar.AvatarLevel;
				chatStreamEntry.SenderRole = Device.Player.Avatar.AllianceRole;
					chatStreamEntry.ChatMessage = text.Split(new char[1] { ' ' }, 2)[1];
					ResourcesManager.SendAllianceStreamEntryToAllOnlinePlayers(chatStreamEntry);
					AllianceStreamMessage.AppendStoredEntry(chatStreamEntry.SaveToJObject);
				}
				break;
		case "setrole":
			if (array.Length == 2 && Device.Player.Avatar.IsAdmin)
			{
				Device.Player.Avatar.AllianceRole = Convert.ToInt32(array[1]);
				new OwnHomeDataMessage(Device).Send();
			}
			break;
			case "clearstream":
				if (Device.Player.Avatar.IsAdmin)
				{
					AllianceStreamMessage.ClearStoredStream();
					Device.SendCommandFeedback("已清空数据库内的stream，你可以输入/allplayersrefresh让所有在线玩家重新登录。");
				}
			else
			{
				Device.CommandFailedNoPermission(180);
			}
			break;
		case "allplayersrefresh":
			if (Device.Player.Avatar.IsAdmin)
			{
#if HBS_NATIVE
                if (UCS.Core.Distribution.Native.NativeFrameContext.Current != null)
                {
                    foreach (long playerId in UCS.Database.GameStateStore.GetPlayerIds())
                        UCS.Core.Distribution.Native.NativeFrameContext.EnqueuePlayerEffect(playerId, "session.error", new JObject { ["reason"] = 2333 });
                    break;
                }
#endif
				List<Device> list = ResourcesManager.m_vClients.Values.ToList();
				for (int l = 0; l < list.Count; l++)
				{
					list[l].SendServerErrorMessage(2333);
				}
			}
			else
			{
				Device.CommandFailedNoPermission(180);
			}
			break;
		case "ban":
			if (Device.Player.Avatar.IsAdmin)
			{
				if (array.Length == 2)
				{
					long id = Convert.ToInt64(array[1]);
#if HBS_NATIVE
                    if (UCS.Core.Distribution.Native.NativeFrameContext.Current != null)
                    {
                        UCS.Core.Distribution.Native.NativeFrameContext.EnqueuePlayerEffect(id, "admin.ban", new JObject());
                        break;
                    }
#endif
					ClientAvatar clientAvatar2 = new ClientAvatar();
					clientAvatar2.homeBaseManager = new HomeBaseManager(id, "testtesttoken");
					clientAvatar2.LoadFromJSONHBSimple(id, "testtesttoken");
					clientAvatar2.BanPlayer();
				}
			}
			else
			{
				Device.CommandFailedNoPermission(180);
			}
			break;
		case "disconnect":
			new ForceDisconnectMessage(Device).Send();
			break;
		case "key":
			Device.SendCommandFeedback("==KEY==\nPublicKey: " + Device.Keys.PublicKey.ToList().BytesToHexa() + "\nRNonce: " + Device.Keys.RNonce.ToList().BytesToHexa() + "\nSNonce: " + Device.Keys.SNonce.ToList().BytesToHexa());
			break;
		case "tag2id":
			if (array.Length == 2)
			{
				if (array[1][0].Equals('#'))
				{
					Device.SendCommandFeedback($"玩家ID: {HashTagCodeGenerator.m_instance.ToId(array[1])}");
				}
				else
				{
					Device.SendCommandFeedback("玩家标签要以 # 开头。");
				}
			}
			break;
		case "id2tag":
			if (array.Length == 2)
			{
				Device.SendCommandFeedback("玩家标签: " + HashTagCodeGenerator.m_instance.ToCode(Convert.ToInt64(array[1])));
			}
			break;
		case "buytime":
			if (array.Length == 3)
			{
				int max_time = Convert.ToInt32(array[1]);
				int rest_time = Convert.ToInt32(array[2]);
				int speedUpCostWithMultiplierOptimized = GamePlayUtil.getSpeedUpCostWithMultiplierOptimized(max_time, rest_time);
				Device.SendCommandFeedback($"需要 {speedUpCostWithMultiplierOptimized} 钻石。");
			}
			else
			{
				Device.SendCommandFeedback("/buytime <总时间:秒> <剩余时间:秒>\n计算加速时间需要的钻石数量。");
			}
			break;
		case "buyres":
			if (array.Length != 0)
			{
				int gold = ((array.Length > 1) ? Convert.ToInt32(array[1]) : 0);
				int wood = ((array.Length > 2) ? Convert.ToInt32(array[2]) : 0);
				int stone = ((array.Length > 3) ? Convert.ToInt32(array[3]) : 0);
				int iron = ((array.Length > 4) ? Convert.ToInt32(array[4]) : 0);
				int resourceBundlePrice = GamePlayUtil.getResourceBundlePrice(gold, wood, stone, iron);
				Device.SendCommandFeedback($"需要 {resourceBundlePrice} 钻石。");
			}
			else
			{
				Device.SendCommandFeedback("/buyres <金> <木> <石> <铁>\n计算购买资源需要的钻石数量。");
			}
			break;
		case "replay":
			Device.SendCommandFeedback("HomeBattleReplayDataMessage 已发送。");
			new HomeBattleReplayDataMessage(Device).Send();
			break;
		case "time":
			Device.SendCommandFeedback($"System.DateTime.UtcNow: {DateTime.UtcNow}\nSystem.DateTime.UtcNow.Ticks: {DateTime.UtcNow.Ticks}\nSystem.DateTime.Now: {DateTime.Now}\nSystem.DateTime.Now.Ticks: {DateTime.Now.Ticks}\nUCS.Logic.Manager.TimeManager.getLocalTimeStamp: {TimeManager.getLocalTimeStamp()}\nUCS.Logic.Manager.TimeManager.getDateTimeByTimeStamp(UCS.Logic.Manager.TimeManager.getLocalTimeStamp()): {TimeManager.getDateTimeByTimeStamp(TimeManager.getLocalTimeStamp())}\nDayOfWeek: {DateTime.UtcNow.DayOfWeek.GetHashCode()}");
			break;
		case "provider":
		case "value":
		{
			string json2 = text.Split(new char[1] { ' ' }, 2)[1];
			JToken token = JToken.Parse(json2);
			ValueProvider valueProvider = new ValueProvider(new Random());
			double value = valueProvider.GetValue(token);
			Device.SendCommandFeedback($"Value: {value}");
			break;
		}
		case "calculatetime":
			if (array.Length == 2)
			{
				int globalID = Convert.ToInt32(array[1]);
				Buildings buildings = (Buildings)CSVManager.Tables.GetWithGlobalID(globalID);
				int[] timeInterval = TimeManager.getTimeInterval(buildings.GetBuildTimeInSeconds().Sum());
				Device.SendCommandFeedback($"建筑从建造到满级所需总时间：{timeInterval[0]}天{timeInterval[1]}小时{timeInterval[2]}分钟{timeInterval[3]}秒。");
			}
			break;
		case "weather":
			Device.SendCommandFeedback("你无法掌控海岛世界的天气。");
			break;
		case "toggledownfall":
			Device.SendCommandFeedback("你无法掌控海岛世界的天气。");
			break;
		case "easteregg":
		{
			DateTime now = DateTime.Now;
			int num = now.Month * 100 + now.Day;
			if (1 == 0)
			{
			}
			string text2 = num switch
			{
				101 => $"{now.Year}新年快乐！", 
				401 => "愚人节快乐！", 
				501 => "劳动节快乐！", 
				601 => "儿童节快乐！", 
				607 => "高考快乐！考个好成绩哦！", 
				1001 => $"国庆节快乐。庆祝中华人民共和国成立{now.Year - 1949}周年！", 
				1031 => "OOoooOOOoooo! Spooky!", 
				1225 => "圣诞节快乐！", 
				302 => $"《皇室战争》{now.Year - 2016}周年快乐！", 
				326 => $"《海岛奇兵》{now.Year - 2014}周年快乐！", 
				614 => $"《荒野乱斗》{now.Year - 2017}周年快乐！", 
				621 => $"《卡通农场》{now.Year - 2012}周年快乐！", 
				802 => $"《部落冲突》{now.Year - 2012}周年快乐！", 
				510 => $"《Minecraft》{now.Year - 2009}周年快乐！", 
				505 => $"《植物大战僵尸》{now.Year - 2009}周年快乐！", 
				803 => $"《喜羊羊与灰太狼》{now.Year - 2005}周年快乐！", 
				122 => $"《熊出没》{now.Year - 2012}周年快乐！", 
				627 => "今天是6月27日！", 
				_ => "今天没有彩蛋哦。", 
			};
			if (1 == 0)
			{
			}
			string text3 = text2;
			if (now.DayOfYear >= 21 && now.DayOfYear <= 51)
			{
				text3 = $"{now.Year}新春快乐！";
			}
			Device.SendCommandFeedback(text3 ?? "");
			break;
		}
		default:
			flag = false;
			new CommandFeedback(Device)
			{
				FeedbackMessage = "未知的命令，请去邮箱获取可用的命令列表。"
			}.Send();
			break;
		}
		if (flag)
		{
			Device.Player.Avatar.LastHBCheatCommand = ChatMessage;
		}
	}

	// Footprint {width, height} of a home building entry from buildings.csv.
	// Anything the table does not describe — or a lvl past the arrays, which
	// stock saves do carry (kkk's HQ is lvl 25 over 24 level rows) — falls
	// back to 1x1 so wall placement never throws on odd entries.
	internal static int[] BuildingFootprint(JObject entry)
	{
		try
		{
			int globalID = entry.Value<int>("data");
			if (globalID >= 1000000 && globalID < 2000000 && CSVManager.Tables?.GetWithGlobalID(globalID) is Buildings building && building.Width != null && building.Width.Length != 0 && building.Height != null && building.Height.Length != 0)
			{
				int num = entry.Value<int?>("lvl") ?? 0;
				return new int[2]
				{
					building.Width[Math.Min(num, building.Width.Length - 1)],
					building.Height[Math.Min(num, building.Height.Length - 1)]
				};
			}
		}
		catch (Exception)
		{
		}
		return new int[2] { 1, 1 };
	}
}
