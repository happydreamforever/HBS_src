using System;
using System.Collections.Generic;
using System.Linq;
using UCS.Core;
using UCS.Core.Network;
using UCS.Helpers.Binary;
using UCS.Logic.Clan;
using UCS.Logic.Enums;
using UCS.Logic.Manager;
using UCS.Packets.Messages.Server;

namespace UCS.Packets.Messages.Client;

internal class ExecuteCommandsMessage : Message
{
	internal int SubTick;

	internal int Checksum;

	internal int Seed;

	internal byte[] Commands;

	internal int Count;

	internal List<Command> LCommands;

	public ExecuteCommandsMessage(Device device, Reader reader)
		: base(device, reader)
	{
	}

	internal override void Decode()
	{
		SubTick = Reader.ReadInt32();
		Checksum = Reader.ReadInt32();
		Seed = Reader.ReadInt32();
		Reader.ReadByte();
		Count = Reader.ReadInt32();
		LCommands = new List<Command>(Count);
		Logger.WriteDebug($"Command Count: {Count}");
		Commands = Reader.ReadBytes((int)(Reader.BaseStream.Length - Reader.BaseStream.Position));
	}

	internal override void Process()
	{
		if (!Device.FirstExecuteCommandsProcessed)
		{
			Device.FirstExecuteCommandsProcessed = true;
			NotifyClientLoadingComplete();
			Device.StartDiamondAddTestLoop();
		}
		Device.Player.Tick();
		if (Count > -1 && Count <= 400)
		{
			using Reader reader = new Reader(Commands);
			for (int i = 0; i < Count; i++)
			{
				// Battle recording (PendingReplayCommands armed by AttackCoopBaseMessage,
				// PendingHammermanCmds by StartHammerManAttackMessage live mode): slice
				// out each command's raw wire bytes — the id int plus its payload,
				// exactly as the client wrote them. LogicCommandManager::decodeCommand
				// reads the same format back during replay, so the slices replay
				// byte-for-byte.
				long commandStart = Device.PendingReplayCommands != null || Device.PendingHammermanCmds != null
					? reader.BaseStream.Position
					: 0;
				int num = reader.ReadInt32();
				if (CommandFactory.Commands.ContainsKey(num))
				{
					Logger.Write($"{CommandFactory.Commands[num].Name.Split('.').Last()} '{num}' is handled");
					if (Activator.CreateInstance(CommandFactory.Commands[num], reader, Device, num) is Command command)
					{
						command.Decode();
						command.Process();
						LCommands.Add(command);
						// The native Hammerman defence (game-mode state 2) streams the
						// AI's deploy/cast commands through the same turn batches —
						// record them in replay-JSON form so the fight can be replayed.
						if (Device.PendingHammermanCmds != null)
						{
							HammermanDefenceRecording.Capture(Device, command);
						}
					}
					if (Device.PendingReplayCommands != null)
					{
						int length = (int)(reader.BaseStream.Position - commandStart);
						byte[] slice = new byte[length];
						Array.Copy(Commands, commandStart, slice, 0, length);
						CoopRaidReplayStore.Capture(Device, SubTick, slice);
					}
				}
				else
				{
					// Unknown ids leave the reader mid-command: their field layout
					// is unknowable, so every later "command" in this batch would be
					// parsed from garbage (a sabotage echo once re-decoded as an
					// AttackPlayerCommand on target {serverCmdId=123, subtick}).
					// Dropping the rest of the batch beats acting on phantoms.
					Logger.Write($"Command {num} has not been handled; dropping the remaining {Count - i - 1} command(s) in this batch.");
					break;
				}
			}
		}
		if (Count == 0 && Device.PlayerState == State.IN_BATTLE && SubTick % 60 != 0)
		{
			// Client signals battle end here; VP/shields/NPC regen are applied in
			// AttackResultMessage (14116) which still needs PendingBattleTargetId.
			new CanProceedMessage(Device).Send();
		}
	}

	private void NotifyClientLoadingComplete()
	{
		try
		{
			Logger.Write("NotifyClientLoadingComplete: signaling READY via TCP notifier");
			ReadyNotifier.SignalReady();
		}
		catch (Exception ex)
		{
			Logger.Write("NotifyClientLoadingComplete failed: " + ex.Message);
		}
	}
}
