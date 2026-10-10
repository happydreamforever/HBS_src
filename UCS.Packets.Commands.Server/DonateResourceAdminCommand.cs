using System;
using System.IO;
using UCS.Core;
using UCS.Helpers.Binary;
using UCS.Helpers.List;
using UCS.Logic;

namespace UCS.Packets.Commands.Server;

// LogicDonateResourceAdminCommand, server command type 19 (getCommandType
// 0x2ffa8a in libg 30.125). The client decode (0x2ffab4) reads exactly two
// payload fields — a data reference resolved against the resources table
// (ByteStreamHelper::readDataReference with expected class 2, i.e. a global
// id whose class id is 3: 3000000 + the csv/resources.csv row) and an int
// count — followed by the LogicServerCommand tail (executeSubTick). Note the
// wire therefore carries NO ServerCommandId; writing one would shift the
// whole tail.
//
// Execution (0x2ffa0e) checks only that the level has a player avatar; the
// stock home-state gate was dropped by the client patch (resource_grant_refresh
// in the client repo) so a grant applies in every state, exactly like the
// server already does. donateResource (0x2ffa3e) routes into
// LogicAvatar::commodityCountChangeHelper (0x2a4d00) with a nonzero stack flag
// (0x2ffa54: `movs r0,#8; str r0,[sp]`), and in the resources branch that flag
// SKIPS the storage-cap clamp (0x2a4e74 `cbnz` jumps past the cap block). The
// helper is therefore add-only: it computes max(0, cur + count) and applies it
// only when the result is greater than the current count (0x2a4e8c guard), so
// negative or zero-delta commands are silently ignored client-side. After the
// set, the patched execute calls the BASE GameListener::refreshResources
// (0x225a08) directly with a correct BL-form encoding — the level's
// LogicGameListener override is a `bx lr` no-op, so the vtable route the
// stock debug tail takes repaints nothing. The base impl's block (a) walks
// HUD::sm_pInstance, loads the MoneyHUD* at [HUD+0x16c] and stores 1 to its
// +0x8a byte; MoneyHUD::update polls that flag every frame and repaints the
// bars (an increase alone sets no flag, which is why grants never repainted).
// (A previous revision had this exact design but BLX-mis-encoded the call —
// one bit — and crashed.) That flag store, not the change listener, is what
// repaints the resource bars with no OwnHomeData refresh. GrantAndSend
// mirrors all of it server-side.
internal class DonateResourceAdminCommand : Command
{
	public DonateResourceAdminCommand(Device Device)
		: base(Device)
	{
		Identifier = 19;
	}

	internal override void Encode()
	{
		Data.AddInt(ResourceGlobalId);
		Data.AddInt(ResourceCount);
		base.Encode();
	}

	internal int ResourceGlobalId;

	internal int ResourceCount;

	// The resource global ids the instant path supports: gold, wood, stone,
	// iron (csv/resources.csv rows 1..4). Diamonds have their own command
	// (type 5) and the piece/ability resources have no storage cap here.
	internal static bool IsSupportedGlobalId(int globalId)
	{
		return globalId >= 3000001 && globalId <= 3000004;
	}

	internal static int GlobalIdForName(string name)
	{
		switch (name)
		{
			case "Resource1":
			case "Gold":
				return 3000001;
			case "Resource2":
			case "Wood":
				return 3000002;
			case "Resource3":
			case "Stone":
				return 3000003;
			case "Resource4":
			case "Iron":
				return 3000004;
			default:
				return 0;
		}
	}

	private static int GetCount(ClientAvatar avatar, int globalId)
	{
		switch (globalId)
		{
			case 3000001: return avatar.Resource_Resource1;
			case 3000002: return avatar.Resource_Resource2;
			case 3000003: return avatar.Resource_Resource3;
			case 3000004: return avatar.Resource_Resource4;
			default: return 0;
		}
	}

	private static void SetCount(ClientAvatar avatar, int globalId, int value)
	{
		switch (globalId)
		{
			case 3000001: avatar.Resource_Resource1 = value; break;
			case 3000002: avatar.Resource_Resource2 = value; break;
			case 3000003: avatar.Resource_Resource3 = value; break;
			case 3000004: avatar.Resource_Resource4 = value; break;
		}
	}

	private static int GetCap(ClientAvatar avatar, int globalId)
	{
		switch (globalId)
		{
			case 3000001: return avatar.Cap_Resource1;
			case 3000002: return avatar.Cap_Resource2;
			case 3000003: return avatar.Cap_Resource3;
			case 3000004: return avatar.Cap_Resource4;
			default: return 0;
		}
	}

	// Mirrors the client's commodityCountChangeHelper math for the donate path
	// (add-only, no cap clamp): new = cur + amount, applied only when it
	// increases the balance. Negative amounts are refused outright — the
	// client would ignore them and the two balances would diverge until the
	// next full reload. Amounts that would overflow int.MaxValue are capped
	// there (the 32-bit client would wrap them). Persists the avatar, then
	// pushes the command as a force-executed 24111. Returns false with a
	// reason when nothing would change or the state could not be persisted.
	internal static bool GrantAndSend(Device device, int resourceGlobalId, int amount, out int balance, out int applied, out string error)
	{
		balance = 0;
		applied = 0;
		error = null;
		if (device?.Player?.Avatar == null)
		{
			error = "No logged-in player is available.";
			return false;
		}
		if (!IsSupportedGlobalId(resourceGlobalId))
		{
			error = "Resource global id must be 3000001 (gold), 3000002 (wood), 3000003 (stone) or 3000004 (iron).";
			return false;
		}
		if (amount < 1)
		{
			error = "Resource amount must be positive — the client's donate command only adds.";
			return false;
		}
		if (device.PlayerState == UCS.Logic.Enums.State.IN_BATTLE)
		{
			// A 24111 arriving while the client is swapping into/out of a
			// battle level executes against the level mid-load. Hold grants
			// back until the player is home — the bars they repaint belong
			// to the home screen anyway.
			error = "Player is in a battle; the grant is held back until it ends.";
			Logger.Write($"[Resources] grant for player {device.Player?.Avatar?.UserID} skipped (IN_BATTLE).");
			return false;
		}

		ClientAvatar avatar = device.Player.Avatar;
		int previousBalance = GetCount(avatar, resourceGlobalId);
		int cap = GetCap(avatar, resourceGlobalId);
		long target = Math.Min((long)previousBalance + amount, int.MaxValue);
		int newBalance = (int)target;
		applied = newBalance - previousBalance;
		if (applied == 0)
		{
			balance = previousBalance;
			error = "The balance is already at int.MaxValue.";
			return false;
		}

		try
		{
			lock (ResourcesManager.GetPlayerLock(avatar.UserID))
			{
				SetCount(avatar, resourceGlobalId, newBalance);

				string avatarPath = string.IsNullOrEmpty(avatar.PPFilePath)
					? $"Saves/pp/{avatar.UserID}.json"
					: avatar.PPFilePath;
				string directory = Path.GetDirectoryName(avatarPath);
				if (!string.IsNullOrEmpty(directory))
				{
					Directory.CreateDirectory(directory);
				}
				File.WriteAllText(avatarPath, avatar.SaveTOJSONHBVer);
				PlayerSaveMysqlMirror.Save(device.Player);
			}
		}
		catch (Exception ex)
		{
			SetCount(avatar, resourceGlobalId, previousBalance);
			balance = previousBalance;
			applied = 0;
			error = "The server could not persist the resource grant: " + ex.Message;
			Logger.WriteError($"[Resources] grant failed for player {avatar.UserID}: {ex}");
			return false;
		}

		balance = newBalance;
		device.SendServerCommand(new DonateResourceAdminCommand(device)
		{
			ResourceGlobalId = resourceGlobalId,
			// The raw delta is safe to send: the client's helper runs with the
			// cap clamp skipped and applies exactly cur + amount, landing on
			// the balance the server just stored.
			ResourceCount = amount,
			ExecuteSubTick = 0
		}, forceExecute: true);
		Logger.Write($"[Resources] sent 24111/type 19 grant: player={avatar.UserID}, gid={resourceGlobalId}, amount={amount}, balance={balance} (cap={cap}, storage cap not clamped)");
		return true;
	}
}
