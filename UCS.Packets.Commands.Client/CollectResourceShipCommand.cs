using UCS.Core;
using UCS.Helpers.Binary;
using UCS.Logic.Manager;

namespace UCS.Packets.Commands.Client;

// Command 534. The client encodes the resource-ship object id and the picked
// card first, then the base command's execute sub tick (encode 0x2af702).
// rewardtype=2 ships are claimed by CoopRewardShipService, which regenerates
// the same three cards the client built from the ship JSON, grants the picked
// one, removes the ship token, and persists.
internal class CollectResourceShipCommand : Command
{
	internal int ResourceShipObjectId;
	internal int ChoiceIndex;

	public CollectResourceShipCommand(Reader reader, Device device, int id)
		: base(reader, device, id)
	{
	}

	internal override void Decode()
	{
		ResourceShipObjectId = Reader.ReadInt32();
		ChoiceIndex = Reader.ReadInt32();
		base.Decode(); // executeSubTick
	}

	internal override void Process()
	{
		CoopRewardCollectionStatus status = CoopRewardShipService.TryCollect(
			Device,
			ResourceShipObjectId,
			ChoiceIndex,
			out string failureReason);

		switch (status)
		{
			case CoopRewardCollectionStatus.Collected:
				return;
			case CoopRewardCollectionStatus.NotCoopShip:
				// Rewardtype 1 = the daily reward ship: regenerate the same hand
				// the client's VpRewardScreen dealt and credit ONLY the picked
				// card (DailyRewardShipService).
				if (DailyRewardShipService.TryCollect(
						Device,
						ResourceShipObjectId,
						ChoiceIndex,
						out string dailyFailure))
				{
					return;
				}
				Logger.WriteDebug(
					$"CollectResourceShipCommand: daily ship {ResourceShipObjectId} not collected ({dailyFailure}).");
				return;
			default:
				Logger.WriteDebug(
					$"CollectResourceShipCommand rejected: ship={ResourceShipObjectId} " +
					$"choice={ChoiceIndex} reason={failureReason}");
				return;
		}
	}
}
