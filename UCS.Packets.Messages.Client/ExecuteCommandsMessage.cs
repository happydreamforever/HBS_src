using System;
using System.Collections.Generic;
using System.Linq;
using UCS.Core;
using UCS.Core.Network;
using UCS.Helpers.Binary;
using UCS.Logic;
using UCS.Logic.Enums;
using UCS.Logic.Manager;
using UCS.Packets.Messages.Server;

namespace UCS.Packets.Messages.Client;

internal class ExecuteCommandsMessage : Message
{
	internal int SubTick;

	internal int Checksum;

	internal int Seed;
	internal bool BattleEnded;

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
		BattleEnded = Reader.ReadBoolean();
		Count = Reader.ReadInt32();
		LCommands = new List<Command>(Count >= 0 && Count <= 400 ? Count : 0);
		Logger.WriteDebug($"Command Count: {Count}");
		Commands = Reader.ReadBytes((int)(Reader.BaseStream.Length - Reader.BaseStream.Position));
	}

	internal override void Process()
	{
		if (!Device.FirstExecuteCommandsProcessed)
		{
			Device.FirstExecuteCommandsProcessed = true;
			NotifyClientLoadingComplete();
			ActivityReplayManager.SendTestEntriesAfterClientLoad(Device);
			CoopReplayManager.SendPendingEntries(Device);
			RestateHammermanEvent();
			// Solo-test hook: with spectateMock on, the server plays a fake
			// attacker on the alliance's coop bases so a single
			// client can exercise the Spectate flow end to end.
			CoopSpectateMock.OnClientUp(Device);
		}
		Device.Player.Tick();
		List<CoopSpectateManager.RawCommand> spectateCommands = new List<CoopSpectateManager.RawCommand>();
		bool completeTurn = false;
		if (Count > -1 && Count <= 400)
		{
			using Reader reader = new Reader(Commands);
			for (int i = 0; i < Count; i++)
			{
				int num = reader.ReadInt32();
				if (CommandFactory.Commands.ContainsKey(num))
				{
					Logger.Write($"{CommandFactory.Commands[num].Name.Split('.').Last()} '{num}' is handled");
					if (Activator.CreateInstance(CommandFactory.Commands[num], reader, Device, num) is Command command)
					{
						long payloadStart = reader.BaseStream.Position;
						command.Decode();
						long payloadEnd = reader.BaseStream.Position;
						if (Device.PendingBattleIsHammermanDefence)
						{
							reader.BaseStream.Position = payloadStart;
							HammermanLiveDefence.Capture(Device, num, reader.ReadBytes((int)(payloadEnd - payloadStart)));
						}
						else if (Device.PendingBattleIsCoop && num >= 603 && num <= 606)
						{
							reader.BaseStream.Position = payloadStart;
							// One read serves both consumers: the JSON replay
							// recorder and the live-spectate forwarder, which
							// re-emits these exact bytes to spectators (the
							// client decodes spectate commands with the same
							// LogicCommand decoder as live battle commands).
							byte[] rawPayload = reader.ReadBytes((int)(payloadEnd - payloadStart));
							spectateCommands.Add(new CoopSpectateManager.RawCommand { SubTick = SubTick, Type = num, Payload = rawPayload });
						}
						command.Process();
						LCommands.Add(command);
					}
				}
				else
				{
					Logger.Write($"Command {num} has not been handled.");
					// Commands have no length prefix. Continuing would interpret an
					// unknown payload as the next command id and corrupt the turn.
					break;
				}
			}
			completeTurn = LCommands.Count == Count && reader.EndOfStream;
		}
		if (Device.PendingBattleIsCoop && completeTurn && SubTick >= 0)
		{
			// Unknown/truncated turns must not contaminate either consumer with
			// a partially decoded backlog. Home/mission commands stay server-side.
			foreach (CoopSpectateManager.RawCommand command in spectateCommands)
				CoopReplayManager.Capture(Device, SubTick, command.Type, command.Payload);
			CoopSpectateManager.ForwardTurn(Device, SubTick, spectateCommands, BattleEnded);
		}
		if (Device.PlayerState == State.IN_BATTLE &&
			(Device.PendingBattleIsHammermanDefence || Device.PendingBattleIsCoop ? completeTurn && BattleEnded : Count == 0 && SubTick % 60 != 0))
		{
			// EndClientTurnMessage::encode writes sendEndTurn's boolean after
			// the three header ints. Empty turns also occur during live combat;
			// acknowledge the actual defence/coop end flush, including actions.
			if (Device.PendingBattleIsHammermanDefence)
				Logger.Write($"[Hammerman] LIVE end flush: tick {SubTick}, commands {Count}, actions {Device.PendingHammermanActionCount}");
			if (Device.PendingBattleIsCoop)
				Logger.Write($"[CoopSpectate] end flush acknowledged: player={Device.Player.Avatar.UserID} tick={SubTick} commands={Count}");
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

	// The wave the Defend panel draws is commodity 17000005 of the home data blob,
	// and the client reads it back as the event's progress. That blob goes out
	// while the client is still loading, so a value the client discarded or applied
	// late leaves the panel on the wave it had. The first ExecuteCommands is the
	// client saying it is up: state the wave again here and the panel is built from
	// the server's value either way. This is the same mid-session home data resend
	// GoHome and the cheat cases already use.
	private void RestateHammermanEvent()
	{
		ClientAvatar avatar = Device.Player?.Avatar;
		if (avatar == null || avatar.UserID != ClientAvatar.HammermanTestPlayerId || Device.PlayerState == State.IN_BATTLE)
		{
			return;
		}

		Logger.Write($"[Hammerman] client {avatar.UserID} is up; re-stating event {ClientAvatar.HammermanEventIndex}, " +
			$"wave {avatar.HammermanStage}, seed {ClientAvatar.HammermanEventSeed}.");
		new OwnHomeDataMessage(Device).Send();
	}
}
