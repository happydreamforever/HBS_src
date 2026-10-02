using System;
using System.IO;
using System.Linq;
using UCS.Core;
using UCS.Core.Crypto;
using UCS.Core.Network;
using UCS.Core.Settings;
using UCS.Helpers.Binary;
using UCS.Helpers.List;
using UCS.Logic;
using UCS.Logic.Clan;
using UCS.Logic.Enums;
using UCS.Logic.Manager;
using UCS.Packets.Messages.Server;
using UCS.Utilities.Blake2B;
using UCS.Utilities.Sodium;

namespace UCS.Packets.Messages.Client;

internal class Authentication : Message
{
	public string AdvertisingGUID;

	public bool Android;

	public string AndroidDeviceID;

	public int ContentVersion;

	public string DeviceModel;

	public string FacebookDistributionID;

	public bool IsAdvertisingTrackingEnabled;

	public Level player_level;

	public int LocaleKey;

	public string MacAddress;

	public int MajorVersion;

	public string MasterHash;

	public int MinorVersion;

	public string OpenUDID;

	public string OSVersion;

	public string Region;

	public uint Seed;

	public string UDID;

	public long UserID;

	public string UserToken;

	public string VendorGUID;

	public Authentication(Device device, Reader reader)
		: base(device, reader)
	{
		Device.PlayerState = State.LOGIN;
	}

	internal override void Decrypt()
	{
		byte[] source = Reader.ReadBytes(Length);
		Device.Keys.PublicKey = source.Take(32).ToArray();
		Logger.WriteDebug("Device.Keys.PublicKey: " + Device.Keys.PublicKey.ToList().BytesToHexa());
		Blake2BHasher blake2BHasher = new Blake2BHasher();
		blake2BHasher.Update(Device.Keys.PublicKey);
		blake2BHasher.Update(Key.PublicKey);
		Device.Keys.RNonce = blake2BHasher.Finish();
		source = Sodium.Decrypt(source.Skip(32).ToArray(), Device.Keys.RNonce, Key.PrivateKey, Device.Keys.PublicKey);
		Device.Keys.SNonce = source.Skip(24).Take(24).ToArray();
		Logger.WriteDebug("decrypted Buffer 前24字节: " + source.Take(24).ToList().BytesToHexa());
		Logger.WriteDebug("decrypted Buffer 全部内容: " + source.ToList().BytesToHexa());
		Logger.WriteDebug("Device.Keys.SNonce: " + Device.Keys.SNonce.ToList().BytesToHexa());
		Reader = new Reader(source.Skip(48).ToArray());
		Logger.Write("LoginMessage Data: " + source.Skip(48).ToList().BytesToHexa());
		Length = source.Length;
	}

	internal override void Decode()
	{
		UserID = Reader.ReadInt64();
		UserToken = Reader.ReadString();
		MajorVersion = Reader.ReadInt32();
		ContentVersion = Reader.ReadInt32();
		// Echoed back on 20104 and held client-side at GameMain+0xc8;
		// BattleLogPopover::isReplayEnabled compares type-30 entries against it.
		Device.LoginContentVersion = ContentVersion;
		MinorVersion = Reader.ReadInt32();
		MasterHash = Reader.ReadString();
		UDID = Reader.ReadString();
		OpenUDID = Reader.ReadString();
		DeviceModel = Reader.ReadString();
		Reader.ReadString();
		Region = Reader.ReadString();
		AdvertisingGUID = Reader.ReadString();
		OSVersion = Reader.ReadString();
		Reader.ReadString();
		Logger.WriteDebug("=== Authentication 10101 ===");
		Logger.WriteDebug($"UserID -> {UserID}");
		Logger.WriteDebug("UserToken -> " + UserToken);
		Logger.WriteDebug($"MajorVersion -> {MajorVersion}");
		Logger.WriteDebug($"ContentVersion -> {ContentVersion}");
		Logger.WriteDebug($"MinorVersion -> {MinorVersion}");
		Logger.WriteDebug("MasterHash -> " + MasterHash);
		Logger.WriteDebug("UDID -> " + MasterHash);
		Logger.WriteDebug("OpenUDID -> " + OpenUDID);
		Logger.WriteDebug("DeviceModel -> " + DeviceModel);
		Logger.WriteDebug("Region -> " + Region);
		Logger.WriteDebug("AdvertisingGUID -> " + AdvertisingGUID);
		Logger.WriteDebug("OSVersion -> " + OSVersion);
		Logger.WriteDebug("=== Authentication END ===");
	}

	internal override void Process()
	{
		if (Settings.MaintenanceTimeLeft != 0)
		{
			new Authentication_Failed(Device)
			{
				ErrorCode = 10,
				RemainingTime = Settings.MaintenanceTimeLeft
			}.Send();
		}
		else if (Settings.ClientVersion != $"{MajorVersion}.{MinorVersion}")
		{
			new Authentication_Failed(Device)
			{
				ErrorCode = 8,
				UpdateURL = Settings.UpdateURL
			}.Send();
		}
		else if (Settings.UsePatch && MasterHash != ObjectManager.FingerPrint.sha)
		{
			new Authentication_Failed(Device)
			{
				ErrorCode = 7,
				ContentUrl = Settings.PatchURL,
				ResourceFingerprintData = ObjectManager.FingerPrint.SaveToJson()
			}.Send();
		}
		else
		{
			Logger.WriteDebug("checking client...");
			CheckClient();
		}
	}

	private void LogUser()
	{
		if (player_level != null)
		{
			if (UserID > 0)
			{
				player_level.Avatar.UserID = UserID;
				Logger.WriteDebug("玩家的UserID设为Authentication的UserID");
			}
			ResourcesManager.LogPlayerIn(player_level, Device);
			Logger.WriteDebug("Successfully log in!");
			player_level.Tick();
			player_level.Avatar.IPAddress = Device.IPAddress;
			Logger.WriteDebug("Player IPAddress: " + player_level.Avatar.IPAddress);
			if (player_level.Avatar.AccountBanned)
			{
				if (player_level.Avatar.AccountBanTime == 0)
				{
					new Authentication_Failed(Device)
					{
						ErrorCode = 11,
						Reason = "因为不合适的玩家行为，您的账号现已被永久封禁！" + ((player_level.Avatar.AccountBanReason.Length > 0) ? ("\n理由：" + player_level.Avatar.AccountBanReason) : "")
					}.Send();
					return;
				}
				long localTimeStamp = TimeManager.getLocalTimeStamp();
				long accountBanTime = Device.Player.Avatar.AccountBanTime;
				long num = accountBanTime - localTimeStamp;
				int[] timeInterval = TimeManager.getTimeInterval(num);
				if (num >= 0)
				{
					Authentication_Failed authentication_Failed = new Authentication_Failed(Device);
					authentication_Failed.ErrorCode = 11;
					authentication_Failed.Reason = string.Format("因为不合适的玩家行为，您的账号现已被封禁！\n当前时间：{0}\n解封时间：{1}\n距离解封还有 {2} 天 {3} 小时 {4} 分钟 {5} 秒{6}", TimeManager.getDateTimeByTimeStamp(localTimeStamp), TimeManager.getDateTimeByTimeStamp(accountBanTime), timeInterval[0], timeInterval[1], timeInterval[2], timeInterval[3], (player_level.Avatar.AccountBanReason.Length > 0) ? ("\n理由：" + player_level.Avatar.AccountBanReason) : "");
					authentication_Failed.Send();
					return;
				}
				player_level.Avatar.UnbanPlayer();
			}
			new Authentication_OK(Device)
			{
				ServerMajorVersion = MajorVersion,
				ServerBuild = MinorVersion,
				ContentVersion = ContentVersion
			}.Send();
			new AvatarStreamMessage(Device).Send();
			// A Hammerman defence left armed by a mid-battle disconnect settles
			// here so the 24101 below already carries the advanced stage.
			HammermanDefence.SettleIfArmed(player_level.Avatar);
			new OwnHomeDataMessage(Device).Send();
			new AllianceStreamMessage(Device).Send();
			new MegabaseEventInfoMessage(Device).Send();
			new IntelMessage(Device)
			{
				// The task force's real pool (sabotage spends from it) instead of a
				// hardcoded 250 — the client gates the sabotage button on this value.
				IntelCount = AllianceManager.Get(player_level.Avatar.AllianceId)?.Intel ?? 250,
				IntelCapacity = 1000
			}.Send();
			new MaintenanceInboundMessage(Device)
			{
				SecondsUntilMaintenance = 259200
			}.Send();
			new OnlineProtectionTimeRunningOutMessage(Device).Send();
			ClientAvatar avatar = player_level.Avatar;
			if (avatar.EnableAlliance && avatar.AllianceId > 0L)
			{
				// Clear a completed/no-progress operation shell before the wire goes
				// out: a State-2 shell or an untouched-but-live window blocks the
				// START flow for the whole 24 h otherwise.
				AllianceManager.ResetStuckCoopMissionOnLogin(avatar.AllianceId);
				Alliance alliance = AllianceManager.Get(avatar.AllianceId);
				if (alliance != null)
				{
					AllianceManager.PrepareCoopMissionForWire(avatar.AllianceId);
					alliance.RefreshCoopAttackStatus();
					new AllianceDataMessage(Device)
					{
						Alliance = alliance
					}.Send();
					Logger.Write($"[Alliance] login coop gate player={avatar.UserID} role={avatar.AllianceRole} totalOps={Math.Max(1, alliance.CoopMission?.TotalAmountOfStartedMissions ?? 0)} remainingAttacks={AllianceManager.GetRemainingCoopAttacks(avatar.AllianceId, avatar.UserID)} mission={alliance.CoopMission?.MissionId ?? -1}");
				}
			}
			// Client loads the operation catalog (MM+0x98) from 24353 before 24166 is applied.
			new CoopMissionConfigurationMessage(Device).Send();
			new CoopMissionDataMessage(Device).Send();
			AllianceManager.SendCoopOwnAttacks(Device);
		}
		else
		{
			new Authentication_Failed(Device)
			{
				ErrorCode = 114514,
				Reason = "请删除应用数据后重试。"
			}.Send();
		}
	}

	private void CheckClient()
	{
		// Always check the IP-pairing cache first.  If the launcher just did
		// /api/login from this IP, that pairing wins regardless of what the
		// game has cached locally — otherwise the game would keep sending the
		// previously-bound account forever (it caches credentials in encrypted
		// SharedPreferences and never re-sends UserID=0 after the first login).
		string ip = Device.IPAddress ?? "";
		if (UCS.Helpers.PendingLoginCache.TryConsume(ip, out long pairedId, out string pairedToken))
		{
			Logger.Write($"Authentication: claimed pending HTTP login for IP {ip} -> PlayerID {pairedId} (overriding client UserID={UserID})");
			UserID = pairedId;
			UserToken = pairedToken;
			player_level = ResourcesManager.GetPlayer(UserID, UserToken);
			LogUser();
			return;
		}

		if (UserID <= 0 || UserToken == string.Empty)
		{
			NewUser();
			return;
		}
		player_level = ResourcesManager.GetPlayer(UserID, UserToken);
		Logger.WriteDebug("Log in,not register!");
		LogUser();
	}

	private void NewUser()
	{
			Logger.WriteDebug("Authentication.NewUser");
			Logger.WriteDebug($"{ObjectManager.m_vAvatarSeed}");
			string newPlayerSavePath = $"Saves/pp/{ObjectManager.m_vAvatarSeed + 1}.json";
			File.Copy("Gamefiles/starting_pp.json", newPlayerSavePath);
			PlayerSaveMysqlMirror.SaveJsonFile(newPlayerSavePath, File.ReadAllText(newPlayerSavePath));
			player_level = ObjectManager.CreateAvatar;
		player_level.Avatar.UserID = ObjectManager.m_vAvatarSeed;
		if (string.IsNullOrEmpty(UserToken))
		{
			for (int i = 0; i < 20; i++)
			{
				char c = (char)Resources.Random.Next(65, 90);
				player_level.Avatar.UserToken += c;
			}
		}
		Logger.WriteDebug($"New Player Created! PlayerID: {player_level.Avatar.UserID}   UserToken: {player_level.Avatar.UserToken}");
		player_level.Avatar.InitializeAccountCreationDate();
		LogUser();
	}
}
