using System.IO;
using System.Linq;
using UCS.Core;
using UCS.Core.Crypto;
using UCS.Core.Network;
using UCS.Core.Settings;
using UCS.Helpers.Binary;
using UCS.Helpers.List;
using UCS.Logic;
using UCS.Logic.Enums;
using UCS.Logic.Manager;
using UCS.Packets.Commands.Server;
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
		MinorVersion = Reader.ReadInt32();
		Device.ClientMajorVersion = MajorVersion;
		Device.ClientBuild = MinorVersion;
		Device.ClientContentVersion = ContentVersion;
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
			// kkk only: print every statue's effect the way the client displays it
			// ("Resource Production +4%"), plus the totals the client applies
			// (libg.so law — see ArtifactEffectLog).
			ArtifactEffectLog.Log(player_level.homeBaseManager, player_level.Avatar, "login");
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
			// Discard an interrupted defence; only a received live result advances it.
			if (player_level.Avatar.HammermanPendingStage > 0)
			{
				// A disconnected battle has no confirmed live result. Retrying must
				// never convert a crash or an old replay declaration into a win.
				player_level.Avatar.HammermanPendingStage = 0;
				player_level.Avatar.HammermanPendingWins = false;
				VictoryPointManager.PersistAvatar(player_level.Avatar);
			}
			new OwnHomeDataMessage(Device).Send();
			// kkk only: print what the client's loadout popover would charge for each saved
			// troop loadout, with the arithmetic (libg.so replica — see LoadoutCost).
			LoadoutCost.LogLoginPresetCosts(Device.Player.homeBaseManager, Device.Player.Avatar);
			// kkk only: print every statue's effect the way the client displays it
			// ("Resource Production +4%"), plus the totals the client applies
			// (libg.so law — see ArtifactEffectLog).
			ArtifactEffectLog.Log(Device.Player.homeBaseManager, Device.Player.Avatar, "login");
			new AllianceStreamMessage(Device).Send();
			new MegabaseEventInfoMessage(Device).Send();
			new IntelMessage(Device).Send();
			// Without 24377 the client's sabotage-cost slot holds ctor garbage
			// and the coop sabotage button never opens the confirm popup.
			SabotageCostMessage.SendCurrent(Device);
			new MaintenanceInboundMessage(Device)
			{
				SecondsUntilMaintenance = 259200
			}.Send();
			new OnlineProtectionTimeRunningOutMessage(Device).Send();
			new CoopMissionDataMessage(Device).Send();
			new CoopMissionConfigurationMessage(Device).Send();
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
			LoadAndLogUser();
			return;
		}

		if (UserID <= 0 || UserToken == string.Empty)
		{
			NewUser();
			return;
		}
		Logger.WriteDebug("Log in,not register!");
		LoadAndLogUser();
	}

	// Keep reading disk and registering the live level in the same owner
	// lock as raid settlement. Otherwise a login can load pre-raid timers,
	// wait for settlement, then install that stale level and restore the stock.
	private void LoadAndLogUser()
	{
		lock (ResourcesManager.GetPlayerLock(UserID))
		{
			player_level = ResourcesManager.GetPlayer(UserID, UserToken);
			LogUser();
		}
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
