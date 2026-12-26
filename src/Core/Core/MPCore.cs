global using IDType = ulong;
using Newtonsoft.Json;
using Steamworks;
using Steamworks.Data;
using System;
using System.Collections;
using System.Collections.Generic;
using System.Data;
using System.Linq;
using System.Threading.Tasks;
using UnityEngine;
using UnityEngine.InputSystem;
using UnityEngine.SceneManagement;
using WKMPMod.Asset;
using WKMPMod.Components;
using WKMPMod.Data;
using WKMPMod.NetWork;
using WKMPMod.Patch;
using WKMPMod.RemotePlayers;
using WKMPMod.Team;
using WKMPMod.UI;
using WKMPMod.Util;
using WKMPMod.World;
using static CL_GameTracker.Session;
using static WKMPMod.Core.MPGameModeManager;
using static WKMPMod.Data.MPWriterPool;
using static WKMPMod.UI.UI_Manager;
using static WKMPMod.Util.Localization;
using GameModeData = WKMPMod.Core.MPGameModeManager.GameModeData;


namespace WKMPMod.Core;

#region[多人模式状态枚举]

[Flags]
public enum MPStatus {
	NotInitialized = 0b0,    // 未初始化
	Initialized = 0b1,       // 已初始化

	NotInLobby = 0b00_0,     // 未加入大厅
	JoiningLobby = 0b01_0,   // 正在加入大厅
	InLobby = 0b10_0,        // 已加入大厅
	LobbyConnectionError = 0b11_0,// 大厅连接错误

	INIT_MASK = 0b1,    // 初始化掩码
	LOBBY_MASK = 0b11_0,// 大厅状态掩码
}

public static class MPStatusExtension {
	// 设置特定字段
	public static MPStatus SetField(this ref MPStatus status, MPStatus mask, MPStatus value) {
		// 清除原有值,设置新值
		return status = (status & ~mask) | (value & mask);
	}

	// 获取特定字段
	public static MPStatus GetField(this MPStatus status, MPStatus mask) {
		return status & mask;
	}

	public static bool IsInLobby(this MPStatus status) {
		return GetField(status, MPStatus.LOBBY_MASK) == MPStatus.InLobby
			|| GetField(status, MPStatus.LOBBY_MASK) == MPStatus.JoiningLobby;
	}

	public static bool IsInitialized(this MPStatus status) {
		return GetField(status, MPStatus.INIT_MASK) == MPStatus.Initialized;
	}

	public static bool IsReady(this MPStatus status) {
		return GetField(status, MPStatus.INIT_MASK) == MPStatus.Initialized
			&& GetField(status, MPStatus.LOBBY_MASK) == MPStatus.InLobby;
	}
}
#endregion

public class MPCore : MonoSingleton<MPCore> {

	#region[字段和属性]

	// 玩家数量同步间隔
	private TickTimer _syncTick = new TickTimer(3f, true);

	#region[	管理器实例]

	// Steam网络管理器 本地数据获取类
	private MPSteamworks _MPSteamworks;
	private RPManager _RPManager;
	private LocalPlayer _LocalPlayer;
	private MPAssetManager _MPAssetManager;
	private UI_Manager _UIManager;
	private WorldSyncManager _WorldSyncManager;

	#endregion

	#region[	多人模式状态]

	// 多人模式状态
	public static MPStatus MultiPlayerStatus = MPStatus.NotInitialized;

	// 是否处于大厅中
	public static bool IsInLobby => MultiPlayerStatus.IsInLobby();
	public static bool IsInitialized => MultiPlayerStatus.IsInitialized();
	public static bool IsReady => MultiPlayerStatus.IsReady();

	// 是否满足同步条件(处于大厅中且已初始化且有连接)
	public static bool CanSync => IsInLobby && IsInitialized && MPSteamworks.Instance.HasConnections;

	#endregion

	#region[	多语言常用字符串]

	public static string YOU_ARE_NOT_HOST;

	public static string NOT_IN_LOBBY;

	#endregion

	// 多人模式大厅规则
	public static bool IsAllowCheats { get; private set; }

	// 所在队伍
	public static string CurrentTeam { get; private set; } = MPKeys.DEFAULT_TEAM;

	// PVP伤害倍率
	public static DamageRules damageRules { get; private set; }

	// 防止没有解锁选项时被设定了饰品/绑定 在这里重置
	public static bool NeedResetTrinkets = false;
	public static string NeedResetGamemodeName = null;

	// 手部皮肤 -> 玩家模型ID 映射字典
	public static readonly Dictionary<string, string> HandSkinToModelId = new() {
		{ "default","default"},
		{ MPMain.SLUGCAT_HAND_ID, MPMain.SLUGCAT_BODY_FACTORY_ID },
		// 可在此添加更多映射
	};

	private InputAction _toggleAction;
	public static ENT_Player.InteractType IsGrabOrHangState = ENT_Player.InteractType.hanging;
	// 检测指令可检查项目
	public static readonly List<string> checkOptions = new List<string> { "inventory", "perk", "stamina", "health", "cheats" };

	#endregion

	#region[Unity生命周期函数]
	protected override void Awake() {
		base.Awake();

		MPMain.LogInfo(GetLog("MPCore.Awake"));
	}

	void Start() {
		// 订阅场景切换
		SceneManager.sceneLoaded += OnSceneLoaded;

		// 初始化网络监听器和远程玩家管理器
		InitializeAllManagers();

		// 初始化切换按键
		_toggleAction = new InputAction(name: "ToggleAction", binding: $"<Keyboard>/{MPConfig.ToggleKey}");
		_toggleAction.Enable();

		YOU_ARE_NOT_HOST = Get("CommandConsole.YouAreNotHost");
		NOT_IN_LOBBY = Get("CommandConsole.NotInLobby");
	}

	void Update() {
		if (!IsInitialized || !IsInLobby) return;

		// 定期检查玩家数量和连接状态,修复异常状态
		CheckAndRepairPlayers();

		if (_toggleAction.triggered) {
			MPMain.LogInfo(GetLog(
				"MPCore.UpdateDragHangToggle",
				IsGrabOrHangState == ENT_Player.InteractType.grab ? "hang" : "grub"));

			if (IsGrabOrHangState == ENT_Player.InteractType.grab) {
				IsGrabOrHangState = ENT_Player.InteractType.hanging;
			} else if (IsGrabOrHangState == ENT_Player.InteractType.hanging) {
				IsGrabOrHangState = ENT_Player.InteractType.grab;
			}

			_UIManager.ShowStateIcon(IsGrabOrHangState);
			_RPManager.ChangeAllPlayerGrabOrHang(IsGrabOrHangState);
		}
	}

	/// <summary>
	/// 当核心对象被销毁时调用
	/// </summary>
	protected override void OnDestroy() {
		// 订阅场景切换
		SceneManager.sceneLoaded -= OnSceneLoaded;

		// 取消所有事件订阅
		UnsubscribeFromEvents();

		// 重置状态
		ResetStateVariables();

		MPMain.LogInfo(GetLog("MPCore.Destroy"));

		// 关闭输入监听
		_toggleAction.Dispose();

		base.OnDestroy();
	}

	#endregion

	#region[RAII函数]

	/// <summary>
	/// 初始化所有管理器
	/// </summary>
	private void InitializeAllManagers() {
		try {
			// 添加常用泛型容器类型序列化/反序列化委托
			DataCollectionExtensions.RegisterAll();
			// 创建Steamworks组件(无状态)
			_MPSteamworks = MPSteamworks.InitializeOn(gameObject);
			// 创建远程玩家管理器
			_RPManager = RPManager.Instance;
			_RPManager.Initialize(transform);
			// 创建本地信息获取发送管理器
			_LocalPlayer = LocalPlayer.InitializeOn(gameObject);
			_LocalPlayer.Initialize(MPSteamworks.UserSteamId, MPConfig.RemotePlayerModel, MPConfig.RemotePlayerColor);
			// 创建UI管理器
			_UIManager = UI_Manager.InitializeOn(gameObject);
			// 初始化资源管理器
			_MPAssetManager = MPAssetManager.Instance;
			// 初始化网络数据包路由器
			MPPacketRouter.Initialize();
			// 初始化世界同步管理器
			_WorldSyncManager = WorldSyncManager.InitializeOn(gameObject);
			// 订阅网络事件
			SubscribeToEvents();
			// 初始化大厅共用数据
			damageRules = MPConfig.DamageRules;
			IsAllowCheats = MPConfig.AllowCheats;

			MPMain.LogInfo(GetLog("MPCore.AllManagersInitialized"));
		} catch (Exception e) {
			MPMain.LogError(GetLog("MPCore.ManagerInitializationFailed", e.Message));
		}
	}

	/// <summary>
	/// 初始化网络事件订阅
	/// </summary>
	private void SubscribeToEvents() {
		// 订阅大厅事件
		EventBusNet.OnLobbyEntered += HandleLobbyEntered;
		EventBusNet.OnLobbyMemberJoined += HandleLobbyMemberJoined;
		EventBusNet.OnLobbyMemberLeave += HandleLobbyMemberLeft;
		EventBusNet.OnLobbyDataChanged += HandleLobbyDataChanged;
		EventBusNet.OnLobbyHostChanged += HandleLobbyHostChanged;

		// 订阅玩家事件
		EventBusNet.OnPlayerConnected += HandlePlayerConnected;
		EventBusNet.OnPlayerDisconnected += HandlePlayerDisconnected;
		EventBusNet.OnMemberDataChanged += HandleMemberDataChanged;

		// 订阅接收邀请事件
		EventBusNet.OnGameLobbyJoinRequested += Join;

		// 订阅接受邀请事件
		EventBusNet.OnLobbyInvite += HandleLobbyInvite;

		// 订阅游戏事件
		EventBusGame.OnPlayerDamage += HandlePlayerDamage;
		EventBusGame.OnPlayerAddForce += HandlePlayerAddForce;
		EventBusGame.OnPlayerDeath += HandlePlayerDeath;
		EventBusGame.OnPlayerWin += HandlePlayerWin;
		EventBusGame.OnPlayerStopInteraction += HandlePlayerStopInteraction;
	}

	/// <summary>
	/// 取消所有网络事件订阅
	/// </summary>
	private void UnsubscribeFromEvents() {
		// 退订大厅事件
		EventBusNet.OnLobbyEntered -= HandleLobbyEntered;
		EventBusNet.OnLobbyMemberJoined -= HandleLobbyMemberJoined;
		EventBusNet.OnLobbyMemberLeave -= HandleLobbyMemberLeft;
		EventBusNet.OnLobbyDataChanged -= HandleLobbyDataChanged;
		EventBusNet.OnLobbyHostChanged -= HandleLobbyHostChanged;

		// 退订玩家连接事件
		EventBusNet.OnPlayerConnected -= HandlePlayerConnected;
		EventBusNet.OnPlayerDisconnected -= HandlePlayerDisconnected;
		EventBusNet.OnMemberDataChanged -= HandleMemberDataChanged;

		// 退订接收邀请事件
		EventBusNet.OnGameLobbyJoinRequested -= Join;

		// 退订接受邀请事件
		EventBusNet.OnLobbyInvite -= HandleLobbyInvite;

		// 退订游戏事件
		EventBusGame.OnPlayerDamage -= HandlePlayerDamage;
		EventBusGame.OnPlayerAddForce -= HandlePlayerAddForce;
		EventBusGame.OnPlayerDeath -= HandlePlayerDeath;
		EventBusGame.OnPlayerWin -= HandlePlayerWin;
		EventBusGame.OnPlayerStopInteraction -= HandlePlayerStopInteraction;
	}

	#endregion

	#region[玩家数量同步]

	private void CheckAndRepairPlayers() {
		if (!_syncTick.TryTick()) return;
		// 有连接但没有创建对象
		foreach (var (steamId, connection) in _MPSteamworks._allConnections) {
			if (!_RPManager.Players.TryGetValue(steamId, out var player) || !player.IsModelReady) {
				MPMain.LogWarning(GetLog("MPCore.PlayerDataMissing", steamId));
				// 从MemberData获取模型数据
				var data = _MPSteamworks.GetAllMemberData(steamId);
				_RPManager.ProcessMemberData(steamId, data);
				// 发送数据获取包
				var writer = GetWriter(MPSteamworks.UserSteamId, steamId, PacketType.MemberDataMessage);
				// false表示请求
				writer.Put(false);
				MPSteamworks.Instance.SendToPeer(steamId, writer);
			}
		}
	}

	#endregion

	#region[场景切换回调]

	/// <summary>
	/// 场景加载完成时调用
	/// </summary>
	private void OnSceneLoaded(Scene scene, LoadSceneMode mode) {
		// 重置偏移高度
		Patch_CL_GameManager.RestartHeightOffset();
		IsGrabOrHangState = ENT_Player.InteractType.hanging;

		// 必须在游戏资源加载完成后初始化
		_MPAssetManager.Initialize();

		switch (scene.name) {
			case "Game-Main": {
				// 注册命令和初始化世界数据
				ChangeRPFactoryId();
				// 如果是主游戏场景且是房主,抓取当前模式数据并广播给其他人
				if (MPSteamworks.IsHost) {
					// 设置当前游戏模式数据
					var currentModeData = MPGameModeManager.CaptureCurrentModeData();
					if (string.IsNullOrWhiteSpace(_MPSteamworks.LobbyData?.GetValueOrDefault(MPKeys.GAMEMODE_JSON))) {
						_MPSteamworks.SetLobbyData(MPKeys.GAMEMODE_JSON, JsonConvert.SerializeObject(currentModeData));
					}
					// 以后会在这里广播模式数据,用于房主切换游戏模式
					SetStatus(MPStatus.INIT_MASK, MPStatus.Initialized);
				}
				break;
			}
			case "Playground": {
				// 游乐场场景不需要重载地图,但需要初始化玩家模型ID
				SetStatus(MPStatus.INIT_MASK, MPStatus.Initialized);
				ChangeRPFactoryId();
				if (MPSteamworks.IsHost) {
					// 设置当前游戏模式数据
					var currentModeData = MPGameModeManager.CaptureCurrentModeData();
					if (string.IsNullOrWhiteSpace(_MPSteamworks.LobbyData?.GetValueOrDefault(MPKeys.GAMEMODE_JSON))) {
						_MPSteamworks.SetLobbyData(MPKeys.GAMEMODE_JSON, JsonConvert.SerializeObject(currentModeData));
					}
				}
				break;
			}
			case "Main-Menu":
				ResetStateVariables();
				break;

			default:
				ResetStateVariables();
				break;
		}
	}

	#endregion

	#region[状态设置]

	/// <summary>
	/// 退出联机模式时重置设置
	/// </summary>
	public void ResetStateVariables() {
		LocalPlayer.Instance.ShouldSendData = false;
		SetStatus(MPStatus.INIT_MASK, MPStatus.NotInitialized);
		SetStatus(MPStatus.LOBBY_MASK, MPStatus.NotInLobby);
		ClearCurrentData();
		_MPSteamworks?.DisconnectAll();
		_RPManager?.ResetAll();
		_WorldSyncManager?.LeaveAll();
		TeamRuleManager.ClearCache();
		// 是否需要重置饰品/绑定
		if (NeedResetTrinkets && NeedResetGamemodeName != null) {
			StatManager.saveData.SetGamemodeTrinkets(NeedResetGamemodeName, new List<string>());
			NeedResetTrinkets = false;
		}
	}

	/// <summary>
	/// 根据手部皮肤选择玩家模型创建ID
	/// </summary>
	private void ChangeRPFactoryId() {
		// 左右手皮肤相同,尝试映射
		if (CL_CosmeticManager.GetCosmeticInHand(0).cosmeticData.id
			== CL_CosmeticManager.GetCosmeticInHand(1).cosmeticData.id) {
			// 尝试从映射字典中获取对应的玩家模型ID
			if (HandSkinToModelId.TryGetValue(
				CL_CosmeticManager.GetCosmeticInHand(0).cosmeticData.id, out string factoryId)) {
				_LocalPlayer.FactoryId = factoryId;
			}
		}
	}
	#endregion

	#region[游戏数据收集处理]

	/// <summary>
	/// 发送伤害其他玩家数据<br/>
	/// 接受路由函数: <see cref="MPPacketHandlers.HandlePlayerDamage"/>
	/// </summary>
	private void HandlePlayerDamage(IDType steamId, Damageable.DamageInfo info) {
		var writer = GetWriter(MPSteamworks.UserSteamId, steamId, PacketType.PlayerDamage);
		writer.Put(info.amount);
		writer.Put(info.type);
		writer.Write(info.tags);
		writer.Put((IDType)MPSteamworks.UserSteamId);

		_MPSteamworks.SendToPeer(steamId, writer);
	}

	/// <summary>
	/// 发送给予其他玩家冲击力数据<br/>
	/// 接受路由函数: <see cref="MPPacketHandlers.HandlePlayerAddForce"/><br/>
	/// </summary>
	private void HandlePlayerAddForce(IDType steamId, Vector3 force, string source) {
		var writer = GetWriter(MPSteamworks.UserSteamId, steamId, PacketType.PlayerAddForce);
		writer.Put(force);
		writer.Put(source);
		_MPSteamworks.SendToPeer(steamId, writer);
	}

	/// <summary>
	/// 发送玩家死亡信息<br/>
	/// 发送函数: <see cref="Patch_ENT_Player.Kill_NotifyPlayerDeath"/><br/>
	/// 发送PacketType.PlayerDeath: 库存物品 Dictionary&lt;string, short&gt;<br/>
	/// 接受路由函数: <see cref="MPPacketHandlers.HandlePlayerDeath"/><br/>
	/// 发送PacketType.GameUIMessage: 死因 string,UI类型 byte,持续时间 float,是否在控制台显示 bool<br/>
	/// 接受路由函数: <see cref="MPPacketHandlers.HandleSystemUIMessage"/><br/>
	/// </summary>
	private void HandlePlayerDeath(string type, Damageable.DamageInfo info) {
		var writerDeath = GetWriter(MPSteamworks.UserSteamId, MPProtocol.BroadcastId, PacketType.PlayerDeath);
		try {
			// 库存物品字典
			writerDeath.Write(InventoryManager.GetDeathInventoryItems());
		} catch (Exception ex) {
			MPMain.LogError($"Exception in the MPCore.HandlePlayerDeath build PlayerDeath: {ex}");
		} finally {
			// 发送背包道具
			_MPSteamworks.Broadcast(writerDeath);
		}

		string name = SteamClient.Name;
		string sourceName;
		string message;
		try {
			// 被其他玩家杀死时,获取凶手名字
			if (info?.sourceEntity is RemotePlayer remoteEntity
				&& _RPManager.Players.TryGetValue(remoteEntity.playerId, out var container)) {

				sourceName = container.PlayerName;
				// 死亡信息获取
				message = HasKey("0_DeathMessage", "playerKill" + type)
					? GetRandom($"0_DeathMessage.playerKill{type}", name, sourceName)// {0}为死者 {1}为凶手
					: GetRandom("0_DeathMessage.playerKillDefault", name, type, sourceName);// {0}为死者 {1}为未匹配方式 {2}为凶手
			} else {
				message = HasKey("0_DeathMessage", type)
					? GetRandom($"0_DeathMessage.{type}", name)// {0}为死者
					: GetRandom("0_DeathMessage.default", name, type);// {0}为死者 {1}为未匹配方式
			}

			var writerMessage = BuildingMessage(message, UIDisplayType.HighscoreHeader, logToConsole: true);

			if (writerMessage != null)
				// 发送死亡信息
				_MPSteamworks.Broadcast(writerMessage);

			// 顺便显示在自己的界面
			SystemMessage(message, UIDisplayType.HighscoreHeader);
		} catch (Exception ex) {
			MPMain.LogError($"[MP Core] Exception in the MPCore.HandlePlayerDeath build GameUIMessage: {ex}");
		}
	}

	/// <summary>
	/// 发送玩家胜利信息<br/>
	/// </summary>
	private void HandlePlayerWin() {
		var writerMessage = BuildingMessage(GetRandom("0_DisplayMessage.WinMessages", SteamClient.Name), UIDisplayType.TipHeader, logToConsole: true);
		if (writerMessage != null)
			// 发送胜利信息
			_MPSteamworks.Broadcast(writerMessage);
	}

	/// <summary>
	/// 发送玩家停止交互信息<br/>
	/// </summary>
	/// <param name="steamId"></param>
	private void HandlePlayerStopInteraction(IDType steamId) {
		MPSteamworks.Instance.SendToPeer(steamId, GetWriter(MPSteamworks.UserSteamId, steamId, PacketType.PlayerStopInteraction), SendType.Reliable);
	}

	#endregion

	#region[命令注册]

	/// <summary>
	/// 命令注册
	/// </summary>
	public void RegisterCommands() {
		// 将命令注册到 CommandConsole
		RegisterLobbyCommands();
		RegisterRuleCommands();
		RegisterPlayerCommands();
		RegisterRconCommand();

		// 获取大厅全部玩家
		CommandConsole.BuildCommand("allplayer", (args) => {
			foreach (var friend in _MPSteamworks.Members) {
				Vector3 position = friend.Id == MPSteamworks.UserSteamId ? Vector3.zero : _RPManager.GetPlayerObject(friend.Id)?.transform.position ?? Vector3.zero;
				float distance = position == Vector3.zero ? 0 : Vector3.Distance(ENT_Player.GetPlayer().transform.position, position);
				CommandConsole.Log(GetLog(
					"CommandConsole.AllPlayer", friend.Name, friend.Id, distance, position));
			}
		})
			.NotCheat().Description(Get("CommandHelp.AllPlayer"))
			.OverValue(() => _MPSteamworks.IsInLobby
				? $"Player: {_MPSteamworks.Members.Count()}/{_MPSteamworks.LobbySize}"
				: NOT_IN_LOBBY)
			.AutocompleteCustom(NotInLobbyAutocomplete);


		// 邀请其他好友
		CommandConsole.BuildCommand("invite", (args) => {
			if (!EnsureInLobby()) return;
			ulong lobby_id = _MPSteamworks.LobbyId;
			SteamFriends.OpenGameInviteOverlay(lobby_id);

		})
			.NotCheat().Description(Get("CommandHelp.Invite"))
			.OverValue(() => _MPSteamworks.IsInLobby ? _MPSteamworks.LobbyId : NOT_IN_LOBBY)
			.AutocompleteCustom(NotInLobbyAutocomplete);
	}

	/// <summary>
	/// 大厅相关命令注册
	/// </summary>
	public void RegisterLobbyCommands() {
		// 创建大厅
		CommandConsole.BuildCommand("host", Host)
			.NotCheat().Description(Get("CommandHelp.Host"))
			.AutocompleteCustom(HostAutocomplete);

		// 加入大厅
		CommandConsole.BuildCommand("join", Join)
			.NotCheat().Description(Get("CommandHelp.Join"))
			.AutocompleteCustom(JoinAutocomplete);

		// 离开大厅
		CommandConsole.BuildCommand("leave", Leave)
			.NotCheat().Description(Get("CommandHelp.Leave"))
			.OverValue(() => _MPSteamworks.IsInLobby ? Get("CommandConsole.InLobby") : NOT_IN_LOBBY)
			.AutocompleteCustom(NotInLobbyAutocomplete);

		// 获取大厅ID
		CommandConsole.BuildCommand("lobbyid", (args) => {
			if (!EnsureInLobby()) return;
			string lobby_id = _MPSteamworks.LobbyId.ToString();
			CopyToClipboard(lobby_id);
			CommandConsole.Log(GetLog("CommandConsole.LobbyIdOutput", lobby_id));
		})
			.NotCheat().Description(Get("CommandHelp.LobbyId"))
			.OverValue(() => _MPSteamworks.IsInLobby ? _MPSteamworks.LobbyId : NOT_IN_LOBBY)
			.AutocompleteCustom(NotInLobbyAutocomplete);

		// 获取全部大厅
		CommandConsole.BuildCommand("lobbylist", GetAllLobby)
			.NotCheat().Description(Get("CommandHelp.LobbyList"));

		// 设置大厅可见度
		CommandConsole.BuildCommand("lobbytype", SetLobbyVisibility)
			.NotCheat().Description(Get("CommandHelp.LobbyType"))
			.OverValue(() => _MPSteamworks.IsInLobby
				? (_MPSteamworks.LobbyData?.GetValueOrDefault(MPKeys.LOBBY_VISIBILITY) ?? "unknown value")
				: NOT_IN_LOBBY)
			.AutocompleteCustom(autocomplete => {
				NotHostAutocomplete(autocomplete);
				if (autocomplete.activeArg == 0 && MPSteamworks.IsHost)
					autocomplete.FromArray(new[] { "public", "friends", "private" });
			});

		// 设置大厅名称
		CommandConsole.BuildCommand("lobbyname", (args) => {
			if (!EnsureHostPrivileges()) return;
			_MPSteamworks.SetLobbyData(MPKeys.LOBBY_NAME, string.Join(" ", args));
		})
			.NotCheat().Description(Get("CommandHelp.SetLobbyName"));

		// 移交大厅房主
		CommandConsole.BuildCommand("hostset", (args) => {
			if (!EnsureHostPrivileges()) return;
			if (args.Length < 1) {
				CommandConsole.LogError(GetLog("CommandConsole.AutoCommandInsufficientParams"));
				return;
			}
			if (ulong.TryParse(args[0], out ulong playerId)) {
				var ids = DictionaryExtensions.FindByKeySuffix(_MPSteamworks.MemberIDs, playerId);
				// 未找到对应id
				if (ids.Count == 0) {
					CommandConsole.LogError(GetLog("CommandConsole.TargetIdNotFound"));
					return;
				}
				// 找到多个对应id
				if (ids.Count > 1) {
					string idStr = string.Join("\n", ids);
					CommandConsole.LogError(GetLog("CommandConsole.MultipleMatchingIds", idStr));
					return;
				}
				// 找到对应id,转移房主
				_MPSteamworks.SetLobbyHost(ids[0]);
			}
		})
			.NotCheat().Description(Get("CommandHelp.SetHost"))
			.AutocompleteCustom(autocomplete => {
				NotHostAutocomplete(autocomplete);
				if (autocomplete.activeArg == 0 && MPSteamworks.IsHost)
					autocomplete.FromArrayWithDesc(_MPSteamworks.Members.Select(friend => (
						id: friend.Id.ToString(), name: friend.Name)).ToList());
			});

		// 踢出并拉黑玩家
		CommandConsole.BuildCommand("kick", Kick)
			.NotCheat().Description(Get("CommandHelp.Kick"))
			.AutocompleteCustom(autocomplete => {
				NotHostAutocomplete(autocomplete);
				if (autocomplete.activeArg == 0 && MPSteamworks.IsHost)
					autocomplete.FromArrayWithDesc(_MPSteamworks.Members
						.Where(friend => friend.Id.Value != MPSteamworks.UserSteamId)
						.Select(friend => (id: friend.Id.ToString(), name: friend.Name)).ToList());
			});

		// 解除黑名单
		CommandConsole.BuildCommand("unban", Unban)
			.NotCheat().Description(Get("CommandHelp.Unban"))
			.AutocompleteCustom(autocomplete => {
				NotHostAutocomplete(autocomplete);
				if (autocomplete.activeArg == 0 && MPSteamworks.IsHost) {
					var banned = _MPSteamworks.GetLobbyBlacklist();
					autocomplete.FromArray(banned.Select(id => id.ToString()).ToArray());
				}
			});
	}

	/// <summary>
	/// 规则相关命令注册
	/// </summary>
	/// <summary>
	/// 开关类指令的参数解析: 带 true/false 时直接使用; 不带参数时对当前值取反
	/// (当前值优先取大厅数据, 没有时取本地配置). 原先不带参数且大厅无数据时会读取 args[0] 越界.
	/// </summary>
	private bool TryResolveToggle(string[] args, string lobbyKey, bool localValue, out bool value) {
		if (args.Length == 0) {
			bool current = bool.TryParse(_MPSteamworks.LobbyData?.GetValueOrDefault(lobbyKey), out bool lobbyValue)
				? lobbyValue : localValue;
			value = !current;
			return true;
		}
		if (bool.TryParse(args[0], out value)) return true;
		CommandConsole.LogError(Get("CommandConsole.ExpectedBoolean", args[0]));
		return false;
	}

	public void RegisterRuleCommands() {

		// 设置是否可开启作弊模式
		CommandConsole.BuildCommand("allowcheats", (args) => {
			if (!EnsureHostPrivileges()) return;
			if (!TryResolveToggle(args, MPKeys.ALLOW_CHEATS, MPConfig.AllowCheats, out bool enabled)) return;
			MPConfig.AllowCheats = IsAllowCheats = enabled;
			_MPSteamworks.SetLobbyData(MPKeys.ALLOW_CHEATS, enabled.ToString());
		})
			.NotCheat().Description(Get("CommandHelp.AllowCheats"))
			.OverValue(() => _MPSteamworks.IsInLobby
				? (_MPSteamworks.LobbyData?.GetValueOrDefault(MPKeys.ALLOW_CHEATS) ?? "unknown value")
				: NOT_IN_LOBBY)
			.AutocompleteCustom(autocomplete => {
				NotHostAutocomplete(autocomplete);
				if (autocomplete.activeArg == 0 && MPSteamworks.IsHost)
					autocomplete.FromArray(new[] { "true", "false" });
			});

		// 设置是否需要饰品/绑定同步
		CommandConsole.BuildCommand("bindsync", (args) => {
			if (!EnsureHostPrivileges()) return;
			if (!TryResolveToggle(args, MPKeys.BIND_SYNC, MPConfig.BindSync, out bool enabled)) return;
			MPConfig.BindSync = enabled;
		})
			.NotCheat().Description(Get("CommandHelp.BindSync"))
			.OverValue(() => _MPSteamworks.IsInLobby ? (MPConfig.BindSync.ToString()) : NOT_IN_LOBBY)
			.AutocompleteCustom(autocomplete => {
				NotHostAutocomplete(autocomplete);
				if (autocomplete.activeArg == 0 && MPSteamworks.IsHost)
					autocomplete.FromArray(new[] { "true", "false" });
			});

		// 设置敌人实体同步
		CommandConsole.BuildCommand("enemysync", (args) => {
			if (!EnsureHostPrivileges()) return;
			if (!TryResolveToggle(args, MPKeys.ENEMY_SYNC, MPConfig.EnemySync, out bool enabled)) return;
			MPConfig.EnemySync = enabled;
			if (_WorldSyncManager.TryGetModule("EnemySync", out var module)) module.IsEnabled = enabled;
			// 写入大厅数据, 客机在 HandleLobbyDataChanged 中跟随 (原先只改了主机本地)
			_MPSteamworks.SetLobbyData(MPKeys.ENEMY_SYNC, enabled.ToString());
			MPMain.LogInfo(GetLog("MPCore.EnemySyncSet", enabled));
		})
			.NotCheat().Description(Get("CommandHelp.EnemySync"))
			.OverValue(() => _MPSteamworks.IsInLobby
				? (_MPSteamworks.LobbyData?.GetValueOrDefault(MPKeys.ENEMY_SYNC) ?? MPConfig.EnemySync.ToString())
				: NOT_IN_LOBBY)
			.AutocompleteCustom(autocomplete => {
				NotHostAutocomplete(autocomplete);
				if (autocomplete.activeArg == 0 && MPSteamworks.IsHost)
					autocomplete.FromArray(new[] { "true", "false" });
			});

		// 注册 teamrule 指令
		CommandConsole.BuildCommand("teamrule", SetTeamRule)
			.NotCheat().Description(Get("CommandHelp.TeamRule"))
			.AutocompleteCustom(TeamRuleAutocomplete);

		// 注册 teamadd 指令
		CommandConsole.BuildCommand("teamadd", AddTeamCommand)
			.NotCheat().Description(Get("CommandHelp.AddTeam"))
			.OverValue(() => _MPSteamworks.IsInLobby ? (TeamRuleManager.activeTeams) : NOT_IN_LOBBY)
			.AutocompleteCustom(NotHostAutocomplete);

		// 注册 teamremove 指令
		CommandConsole.BuildCommand("teamremove", RemoveTeamCommand)
			.NotCheat().Description(Get("CommandHelp.RemoveTeam"))
			.OverValue(() => _MPSteamworks.IsInLobby ? (TeamRuleManager.activeTeams) : NOT_IN_LOBBY)
			.AutocompleteCustom(autocomplete => {
				if (!MPSteamworks.IsHost) {
					NotHostAutocomplete(autocomplete);
					return;
				}
				// 只能删除当前存在的队伍, 且排除 default
				autocomplete.FromArray(TeamRuleManager.activeTeams
					.Where(t => t != MPKeys.DEFAULT_TEAM.ToLower()).ToList());
			});

		// 设置是否可PVP
		CommandConsole.BuildCommand("allowpvp", SetPvp)
			.NotCheat().Description(Get("CommandHelp.AllowPVP"))
			.OverValue(() => _MPSteamworks.IsInLobby
				? TeamRuleManager.GetRule(MPKeys.DEFAULT_TEAM, MPKeys.DEFAULT_TEAM, RuleType.Pvp)
				: NOT_IN_LOBBY)
			.AutocompleteCustom(autocomplete => {
				NotHostAutocomplete(autocomplete);
				if (autocomplete.activeArg == 0 && MPSteamworks.IsHost)
					autocomplete.FromArray(new[] { "true", "false" });
			});

		CommandConsole.BuildCommand("pvprule", SetDamageRule)
			.NotCheat().Description(Get("CommandHelp.PVPRule"))
			.OverValue(() => damageRules.FloatFieldValues)
			.AutocompleteCustom(DamageRuleAutocomplete);
	}

	/// <summary>
	/// 玩家相关命令注册
	/// </summary>
	public void RegisterPlayerCommands() {

		// 向大厅广播
		CommandConsole.BuildCommand("talk", Talk)
			.NotCheat().Description(Get("CommandHelp.Talk"));
		// 向大厅广播到字幕
		CommandConsole.BuildCommand("subtitletalk", SubtitleTalk)
			.NotCheat().Description(Get("CommandHelp.SubtitleTalk"));

		// tp到某人(同步背包物品)
		CommandConsole.BuildCommand("tpto", TpToPlayer)
			.Description(Get("CommandHelp.TpTo"))
			.AutocompleteCustom(autocomplete => {
				if (autocomplete.activeArg == 0) {
					autocomplete.FromArrayWithDesc(_RPManager.Players.Values
						.Select(container => (id: container.PlayerId.ToString(), name: container.PlayerName))
						.Append((id: MPSteamworks.UserSteamId.ToString(), name: MPConfig.RemotePlayerName))
						.ToList());
				}
			});

		// 修改玩家模型
		CommandConsole.BuildCommand("playermodel", (args) => {
			MPConfig.RemotePlayerModel = args[0];
			_MPSteamworks.SetMemberData(MPKeys.PREFAB_ID, args[0]);
		})
			.NotCheat().Description(Get("CommandHelp.PlayerModel"))
			.AutocompleteCustom(autocomplete => {
				if (autocomplete.activeArg == 0)
					autocomplete.FromArray(RPFactoryManager.ModelIDs);
			});

		CommandConsole.BuildCommand("playercolor", SetPlayerColorCommand)
			.NotCheat().Description(Get("CommandHelp.PlayerColor"))
			.OverValue(() => {
				var color = _LocalPlayer != null ? _LocalPlayer.PlayerColor : MPConfig.RemotePlayerColor;
				return $"{color.r},{color.g},{color.b}";
			})
			.AutocompleteCustom(autocomplete => {
				if (autocomplete.activeArg == 0)
					autocomplete.FromArray(MPUtil.PlayerColorPresets.Keys.ToList());
			})
			.AutocompleteValidator(validator => {
				if (validator.ArgumentAt(2) == "") {
					// 小于3个参数,参数0不在字典中
					if (!MPUtil.PlayerColorPresets.ContainsKey(validator.ArgumentAt(0)))
						validator.Reject();
				} else if (validator.activeArg <= 2) {
					// 大于等于3个参数,是前0,1,2参数,不能转为数字
					if (!MPUtil.TryParseColorChannel(validator.ArgumentAt(validator.activeArg), out var _))
						validator.Reject();
				}
			});

		// 加入队伍
		CommandConsole.BuildCommand("teamjoin", JoinTeam)
			.NotCheat().Description(Get("CommandHelp.JoinTeam"))
			.OverValue(() => _MPSteamworks.IsInLobby ? CurrentTeam : NOT_IN_LOBBY)
			.AutocompleteCustom(autocomplete => {
				if (autocomplete.activeArg == 0)
					autocomplete.FromArray(TeamRuleManager.activeTeams.ToList());
			});


		// 设置名称
		CommandConsole.BuildCommand("playername", (args) => {
			string name = string.Join(", ", args);
			MPConfig.RemotePlayerName = name;
			_MPSteamworks.SetMemberData(MPKeys.PLAYER_NAME, name);
		}).NotCheat().Description(Get("CommandHelp.PlayerName"));

		// 检查其他玩家数据
		CommandConsole.BuildCommand("check", Check)
			.NotCheat().Description(Get("CommandHelp.Check"))
			.AutocompleteCustom(autocomplete => {
				if (autocomplete.activeArg == 0) {
					autocomplete.FromArray(checkOptions);
				} else if (autocomplete.activeArg > 0) {
					autocomplete.FromArrayWithDesc(_RPManager.Players.Values.Select(container => (
								id: container.PlayerId.ToString(), name: container.PlayerName)).ToList());
				}
			});
	}

	/// <summary>
	/// 控制执行远程命令相关命令注册
	/// </summary>
	public void RegisterRconCommand() {
		CommandConsole.BuildCommand("pcmd", ExecutePcmd)
			.Description(Get("CommandHelp.PCMD"))
			.AutocompleteCustom(PcmdAutocomplete);
		CommandConsole.BuildCommand("tcmd", ExecuteTcmd)
			.Description(Get("CommandHelp.TCMD"))
			.AutocompleteCustom(TcmdAutocomplete);
		CommandConsole.BuildCommand("acmd", ExecuteAcmd)
			.Description(Get("CommandHelp.ACMD"))
			.AutocompleteCustom(AcmdAutocomplete);
	}

	/// <summary>
	/// 不在大厅时显示补全
	/// </summary>
	public void NotInLobbyAutocomplete(CommandConsole.CommandAutocomplete autocomplete) {
		if (!_MPSteamworks.IsInLobby) {
			autocomplete.FromArray(new[] { NOT_IN_LOBBY });
			autocomplete.Reject();
			return;
		}
	}

	/// <summary>
	/// 不是房主显示补全
	/// </summary>
	public void NotHostAutocomplete(CommandConsole.CommandAutocomplete autocomplete) {
		if (!_MPSteamworks.IsInLobby) {
			autocomplete.FromArray(new[] { NOT_IN_LOBBY });
			autocomplete.Reject();
			return;
		}
		if (_MPSteamworks.IsInLobby && !MPSteamworks.IsHost) {
			autocomplete.FromArray(new[] { YOU_ARE_NOT_HOST });
			autocomplete.Reject();
			return;
		}
	}
	#endregion

	#region[大厅操作]

	/// <summary>
	/// 创建大厅
	/// </summary>
	public async void Host(string[] args) {
		// 基础状态检查
		if (IsInLobby) {
			CommandConsole.LogError(GetLog("CommandConsole.AlreadyInOnlineMode"));
			return;
		}
		if (args.Length < 1) {
			CommandConsole.LogError(GetLog("CommandConsole.HostUsage"));
			return;
		}
		string lobbyName = args.Length > 1 ? args[0] : "New Lobby";
		string visibility = args.Length >= 2 ? args[1] : "public";
		int maxPlayers = 8;
		if (args.Length > 2 && int.TryParse(args[2], out int parsedMax)) {
			maxPlayers = parsedMax;
		}
		MPMain.LogInfo(GetLog("MPCore.CreatingLobby", lobbyName));
		// 设置状态为正在连接
		SetStatus(MPStatus.LOBBY_MASK, MPStatus.JoiningLobby);
		// 预设置大厅数据
		var lobbyData = new Dictionary<string, string>() {
			{ MPKeys.LOBBY_NAME, lobbyName },         // 大厅名称
		};
		try {
			// 直接 await 异步版本
			bool success = await _MPSteamworks.CreateRoomAsync(maxPlayers, lobbyData);
			if (success) {
				// 连接成功后的逻辑处理
				SetStatus(MPStatus.LOBBY_MASK, MPStatus.InLobby);
				// 设置大厅可见性
				SetLobbyVisibility(new string[] { visibility });
				switch (SceneManager.GetActiveScene().name) {
					// 主游戏需要相同种子的重载地图
					case "Game-Main": {
						WorldLoader.ReloadWithSeed(new string[] { WorldLoader.instance.seed.ToString() });
						break;
					}
					case "Playground": {
						// 设置当前游戏模式数据
						var currentModeData = MPGameModeManager.CaptureCurrentModeData();
						if (string.IsNullOrWhiteSpace(_MPSteamworks.LobbyData?.GetValueOrDefault(MPKeys.GAMEMODE_JSON)))
							_MPSteamworks.SetLobbyData(MPKeys.GAMEMODE_JSON, JsonConvert.SerializeObject(currentModeData));
						SetStatus(MPStatus.INIT_MASK, MPStatus.Initialized);
						break;
					}
					// 其他模式不需要重载地图
					default: {
						break;
					}
				}
				string lobby_id = _MPSteamworks.LobbyId.ToString();
				CopyToClipboard(lobby_id);
				CommandConsole.Log(GetLog("CommandConsole.HostSuccess"));
			} else {
				// 失败处理
				SetStatus(MPStatus.LOBBY_MASK, MPStatus.LobbyConnectionError);
				ResetStateVariables();
				CommandConsole.LogError(GetLog("CommandConsole.CreateLobbyFailed"));
			}
		} catch (Exception ex) {
			// 捕获任何未预料的崩溃
			SetStatus(MPStatus.LOBBY_MASK, MPStatus.LobbyConnectionError);
			MPMain.LogError(GetLog("CommandConsole.CriticalErrorDuringCreate", ex.Message));
		}
	}

	/// <summary>
	/// Host自定义补全
	/// </summary>
	public void HostAutocomplete(CommandConsole.CommandAutocomplete autocomplete) {
		// activeArg 表示当前正在输入的参数位置
		if (autocomplete.activeArg == 1) {// 第二参数
			autocomplete.FromArray(new[] { "public", "friends", "private" });
			string vis = autocomplete.ArgumentAt(1).ToLower();
			if (vis != "public" && vis != "friends" && vis != "private")
				autocomplete.Reject();
		} else if (autocomplete.activeArg == 2) {
			string vis = autocomplete.ArgumentAt(2).Trim();
			var candidates = new List<string> { "2", "4", "8", "16" };
			if (!int.TryParse(vis, out _))
				autocomplete.Reject();
			else if (!string.IsNullOrEmpty(vis) && !candidates.Contains(vis))
				candidates.Add(vis);

			autocomplete.FromArray(candidates);
		}
	}

	/// <summary>
	/// 加入大厅
	/// </summary>
	public async void Join(string[] args) {
		// 已经在大厅
		if (IsInLobby) {
			CommandConsole.LogError(GetLog("CommandConsole.AlreadyInOnlineMode"));
			return;
		}
		// 缺失名称/Id参数
		if (args.Length < 1) {
			CommandConsole.LogError(GetLog("CommandConsole.JoinUsage"));
			return;
		}

		string input = string.Join(" ", args);
		Lobby? targetLobby = null;

		CommandConsole.Log(GetLog("CommandConsole.SearchingLobbyByName", input));

		try {
			// 进行异步查询
			var LobbyList = await _MPSteamworks.RefreshLobbyListAsync();
			var searchResults = LobbyList.Where(lobby => lobby.GetData(MPKeys.LOBBY_NAME) == input).ToList();
			if (searchResults != null && searchResults.Count == 1) {
				// 找到唯一名称大厅
				targetLobby = searchResults[0];
				CommandConsole.Log(GetLog("CommandConsole.FoundLobbyByName", targetLobby.Value.Id));
				if (targetLobby.HasValue) {
					await ExecuteJoinProcess(targetLobby.Value.Id);
					return;
				}
			} else if (searchResults != null && searchResults.Count > 1) {
				// 找到多个同名大厅
				foreach (var lobby in searchResults) {
					var gamemode = lobby.GetData(MPKeys.GAMEMODE_JSON);
					try {
						GameModeData gameModeData = JsonConvert.DeserializeObject<GameModeData>(gamemode);
						if (gameModeData != null) gamemode = gameModeData.gamemodeName;
					} catch (Exception ex) {
						MPMain.LogError(GetLog("MPCore.GamemodeParseError", gamemode, ex.Message));
					}

					CommandConsole.Log(GetLog(
						"CommandConsole.LobbyInfo", lobby.Id, lobby.GetData(MPKeys.LOBBY_NAME),
						lobby.GetData(MPKeys.OWNER_NAME), gamemode));
				}
				return;
			} else {
				// 通过数字寻找大厅并加入
				CommandConsole.Log(GetLog("CommandConsole.NoLobbyByNameTryId"));

				if (ulong.TryParse(input, out ulong lobbyId)) {
					await ExecuteJoinProcess(lobbyId);
					return;
				} else {
					CommandConsole.LogError(GetLog("CommandConsole.InvalidLobbyNameOrId"));
					return;
				}
			}
		} catch (Exception e) {
			MPMain.LogError(GetLog("MPCore.JoinLobbyException", e.Message));
		}
	}

	/// <summary>
	/// 通用的加入大厅流程函数,处理连接逻辑和错误管理
	/// </summary>
	public async void Join(Lobby lobby, SteamId steamId) {
		// 设置初始状态
		SetStatus(MPStatus.LOBBY_MASK, MPStatus.JoiningLobby);
		SetStatus(MPStatus.INIT_MASK, MPStatus.NotInitialized);
		try {
			bool success = await _MPSteamworks.JoinRoomAsync(lobby);

			// 处理结果
			if (success) {
				SetStatus(MPStatus.LOBBY_MASK, MPStatus.InLobby);
			} else {
				SetStatus(MPStatus.LOBBY_MASK, MPStatus.LobbyConnectionError);
				MPMain.LogError(GetLog("MPCore.JoinLobbyFailed"));
				ResetStateVariables();
			}
		} catch (Exception ex) {
			// 捕获任何未预料的异常 (网络崩溃, Steam客户端断开等)
			SetStatus(MPStatus.LOBBY_MASK, MPStatus.LobbyConnectionError);
			MPMain.LogError(GetLog("MPCore.CriticalErrorDuringJoin", ex.Message));
		}
	}

	/// <summary>
	/// Join自定义补全
	/// </summary>
	public void JoinAutocomplete(CommandConsole.CommandAutocomplete autocomplete) {
		// activeArg 表示当前正在输入的参数位置
		_ = _MPSteamworks.RefreshLobbyListAsync();
		if (autocomplete.activeArg == 0) {
			autocomplete.FromArrayWithDesc(_MPSteamworks.LastFetchedLobbies
				.Select(lobby => (desc: lobby.Id.ToString(), name: lobby.GetData(MPKeys.LOBBY_NAME) ?? "Unnamed Lobby"))
				.ToList());
		}
	}

	/// <summary>
	/// 连接到特定Id的大厅
	/// </summary>
	private async Task ExecuteJoinProcess(ulong lobbyId) {
		MPMain.LogInfo(GetLog("MPCore.JoiningLobby", lobbyId.ToString()));

		// 设置初始状态
		SetStatus(MPStatus.LOBBY_MASK, MPStatus.JoiningLobby);

		try {
			// 直接 await 异步结果, 代码逻辑变为线性
			bool success = await _MPSteamworks.JoinRoomAsync(new Lobby(lobbyId));

			// 处理结果
			if (success) {
				SetStatus(MPStatus.LOBBY_MASK, MPStatus.InLobby);
			} else {
				SetStatus(MPStatus.LOBBY_MASK, MPStatus.LobbyConnectionError);
				CommandConsole.LogError(GetLog("CommandConsole.JoinLobbyFailed"));
				ResetStateVariables();
			}
		} catch (Exception ex) {
			// 捕获任何未预料的异常 (网络崩溃, Steam客户端断开等)
			SetStatus(MPStatus.LOBBY_MASK, MPStatus.LobbyConnectionError);
			MPMain.LogError(GetLog("CommandConsole.CriticalErrorDuringJoin", ex.Message));
		}
	}

	/// <summary>
	/// 离开大厅
	/// </summary>
	public void Leave(string[] args) {
		ResetStateVariables();
		MPMain.LogInfo(GetLog("MPCore.DisconnectedAndCleaned"));
	}

	/// <summary>
	/// 踢出并拉黑指定玩家 (仅限房主)
	/// </summary>
	public void Kick(string[] args) {
		if (!EnsureHostPrivileges()) return;
		if (args.Length < 1) {
			CommandConsole.LogError(GetLog("CommandConsole.AutoCommandInsufficientParams"));
			return;
		}

		if (ulong.TryParse(args[0], out ulong playerId)) {
			var ids = DictionaryExtensions.FindByKeySuffix(_MPSteamworks.MemberIDs, playerId);
			if (ids.Count == 0) {
				CommandConsole.LogError(GetLog("CommandConsole.TargetIdNotFound"));
				return;
			}
			if (ids.Count > 1) {
				string idStr = string.Join("\n", ids);
				CommandConsole.LogError(GetLog("CommandConsole.MultipleMatchingIds", idStr));
				return;
			}
			IDType targetId = ids[0];
			if (targetId == MPSteamworks.UserSteamId) {
				CommandConsole.LogError(GetLog("CommandConsole.CannotKickSelf"));
				return;
			}
			if (_MPSteamworks.SetLobbyBlacklist(targetId, true)) 
				CommandConsole.Log(GetLog("CommandConsole.KickSuccess", targetId));
			else CommandConsole.LogError(GetLog("CommandConsole.KickFailed", targetId));
		}
	}

	/// <summary>
	/// 解除玩家黑名单
	/// </summary>
	public void Unban(string[] args) {
		if (!EnsureHostPrivileges()) return;
		if (args.Length < 1) {
			CommandConsole.LogError(GetLog("CommandConsole.AutoCommandInsufficientParams"));
			return;
		}

		if (ulong.TryParse(args[0], out ulong suffixOrId)) {
			var bannedSet = _MPSteamworks.GetLobbyBlacklist();
			var ids = DictionaryExtensions.FindByKeySuffix(bannedSet, suffixOrId);
			if (ids.Count == 0) {
				CommandConsole.LogError(GetLog("CommandConsole.TargetIdNotFound"));
				return;
			}
			if (ids.Count > 1) {
				string idStr = string.Join("\n", ids);
				CommandConsole.LogError(GetLog("CommandConsole.MultipleMatchingIds", idStr));
				return;
			}

			IDType targetId = ids[0];
			if (_MPSteamworks.SetLobbyBlacklist(targetId, false)) 
				CommandConsole.Log(GetLog("CommandConsole.UnbanSuccess", targetId));
			 else CommandConsole.LogError(GetLog("CommandConsole.UnbanFailed", targetId));
		}
	}

	/// <summary>
	/// 设置大厅可见性 参数: public/friends/private
	/// </summary>
	public void SetLobbyVisibility(string[] args) {

		if (!EnsureHostPrivileges()) return;

		bool success = args[0].ToLower() switch {
			"public" => _MPSteamworks._currentLobby.SetPublic(),
			"friends" => _MPSteamworks._currentLobby.SetFriendsOnly(),
			"private" => _MPSteamworks._currentLobby.SetPrivate(),
			_ => false
		};
		if (success) {
			_MPSteamworks._currentLobby.SetData(MPKeys.LOBBY_VISIBILITY, args[0].ToLower());
			CommandConsole.Log(GetLog("CommandConsole.LobbyVisibilitySet", args[0]));
		} else {
			CommandConsole.LogError(GetLog("CommandConsole.LobbyVisibilitySetFailed"));
		}


	}

	#endregion

	#region[队伍/规则操作]

	/// <summary>
	/// 设置队伍规则. 支持批量设置, 以逗号分隔不同队伍间的规则块. 每个规则块格式: [队伍A] [队伍B] [规则名] [true|false] ...<br/>
	/// 例 : teamrule Red Blue pvp true grab false , Red Green pvp false hang true<br/>
	/// </summary>
	/// <param name="args"></param>
	public void SetTeamRule(string[] args) {
		if (!EnsureHostPrivileges()) {
			CommandConsole.LogError(YOU_ARE_NOT_HOST);
			return;
		}

		if (args == null || args.Length < 4) {
			CommandConsole.LogError(GetLog("CommandConsole.TeamRuleInsufficientParams"));
			return;
		}

		string fullInput = string.Join(" ", args);
		string[] chunks = fullInput.Split(',');

		foreach (string chunk in chunks) {
			string[] parts = chunk.Trim().Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
			if (parts.Length < 4) continue;

			string sourceTeam = parts[0];
			string targetTeam = parts[1];
			string key = TeamRuleManager.GetRuleKey(sourceTeam, targetTeam);
			// 获取现有规则克隆副本, 或创建新规则
			TeamRule rule = TeamRuleManager.GetAllRules().TryGetValue(key, out var existing)
				? existing.Clone() : new TeamRule();
			// 循环让规则对象自己更新自己
			for (int i = 2; i + 1 < parts.Length; i += 2) 
				rule.UpdateRule(parts[i].ToLower(), parts[i + 1].ToLower());
			// 序列化, 同步, 持久化
			string compressedData = rule.SerializeTeamRule();
			TeamRuleManager.UpdateRuleCache(key, compressedData);
			_MPSteamworks.SetLobbyData(key, compressedData);
		}

		RuleConfigLoader.SaveCurrentRulesToFile();
	}

	/// <summary>
	/// TeamRule补全函数
	/// </summary>
	private void TeamRuleAutocomplete(CommandConsole.CommandAutocomplete autocomplete) {
		// 计算有效索引 (遇到逗号重置)
		int argIndex = autocomplete.activeArg;
		for (int i = argIndex; i > 0; i--) {
			if (autocomplete.ArgumentAt(i - 1) == ",") {
				argIndex -= i;
				break;
			}
		}
		// 输入
		string currentArg = autocomplete.ArgumentAt(autocomplete.activeArg).Trim().ToLower();
		if (argIndex == 0 || argIndex == 1) {
			// 参数 0 和 1: 目标队伍
			var teams = TeamRuleManager.activeTeams.ToArray();
			// 添加非Host标识
			if (!MPSteamworks.IsHost) {
				teams.Append(YOU_ARE_NOT_HOST);
				autocomplete.Reject();
			}
			autocomplete.FromArray(teams);
			// 输入验证 不为空 && 不在队伍列表中, 爆红提示
			if (!string.IsNullOrEmpty(currentArg) && !teams.Contains(currentArg))
				autocomplete.Reject();
			return;
		} else if ((argIndex & 1) == 0) {
			// argIndex % 2 == 0
			// 获取当前对应队伍
			string sourceTeam = autocomplete.ArgumentAt(autocomplete.activeArg - argIndex).Trim().ToLower();
			string targetTeam = autocomplete.ArgumentAt(autocomplete.activeArg - argIndex + 1).Trim().ToLower();
			string teamKey = TeamRuleManager.GetRuleKey(sourceTeam, targetTeam);
			// 不是活跃队伍, 爆红提示
			if (!TeamRuleManager.activeTeams.Contains(sourceTeam)|| !TeamRuleManager.activeTeams.Contains(targetTeam)) {
				autocomplete.FromArray(new[] { "Error Team Name" });
				autocomplete.Reject();
				return;
			}
			// 没有规则 创建缓存
			if (!TeamRuleManager.GetAllRules().TryGetValue(teamKey, out var existing) || existing == null) {
				existing = new TeamRule();
				string compressedData = existing.SerializeTeamRule();
				TeamRuleManager.UpdateRuleCache(teamKey, compressedData);
			}
			// 获取规则格式列表
			var rulesList = existing.FormattedRules.ToList();
			// 添加非Host标识
			if (!MPSteamworks.IsHost) {
				rulesList.Add((YOU_ARE_NOT_HOST, Get("CommandConsole.PleaseCallHost")));
				autocomplete.Reject();
			}
			// 偶数位置: 规则名称 + 当前启用情况
			autocomplete.FromArrayWithDesc(rulesList);
			return;
		} else {
			// argIndex % 2 == 1
			var values = new[] { "true", "false", "default" };
			autocomplete.FromArray(values);
			if (!string.IsNullOrEmpty(currentArg) && !values.Contains(currentArg)) autocomplete.Reject();
			return;
		}
	}

	/// <summary>
	/// 添加一个活跃队伍, 活跃队伍会出现在规则设置中供选择. 格式: addteam [队伍名]
	/// </summary>
	public void AddTeamCommand(string[] args) {
		if (!EnsureHostPrivileges()) return;
		if (args == null || args.Length < 1) {
			CommandConsole.LogError(GetLog("CommandConsole.TeamRuleAddTeamInsufficientParams"));
			return;
		}

		string teamName = args[0].Trim().ToLower();
		if (string.IsNullOrEmpty(teamName)) return;

		TeamRuleManager.AddActiveTeam(teamName);

		// 更新大厅中的队伍列表字符串, 触发客户端同步
		_MPSteamworks.SetLobbyData(MPKeys.ACTIVE_TEAMS, string.Join(",", TeamRuleManager.activeTeams));
	}

	/// <summary>
	/// 删除一个活跃队伍及其相关规则, 格式: removeteam [队伍名]. 注意无法删除系统默认队伍 (default)
	/// </summary>
	public void RemoveTeamCommand(string[] args) {
		if (!EnsureHostPrivileges()) return;
		if (args == null || args.Length < 1) {
			CommandConsole.LogError(GetLog("CommandConsole.TeamRuleRemoveTeamInsufficientParams"));
			return;
		}

		string teamName = args[0].Trim().ToLower();
		if (teamName == MPKeys.DEFAULT_TEAM.ToLower()) {
			CommandConsole.LogError(GetLog("CommandConsole.TeamRuleCannotRemoveDefaultTeam"));
			return;
		}

		// 该方法内部会同步清理相关规则路由
		TeamRuleManager.RemoveActiveTeam(teamName);

		// 网络同步与持久化
		_MPSteamworks.SetLobbyData(MPKeys.ACTIVE_TEAMS, string.Join(",", TeamRuleManager.activeTeams));
		RuleConfigLoader.SaveCurrentRulesToFile();
	}

	/// <summary>
	/// 设置是否默认队伍间是否允许PVP
	/// </summary>
	public void SetPvp(string[] args) {
		if (!EnsureHostPrivileges()) return;
		bool enabled = false;
		if (args.Length == 0) {
			enabled = !TeamRuleManager.GetRule(MPKeys.DEFAULT_TEAM, MPKeys.DEFAULT_TEAM, RuleType.Pvp);
		} else if (bool.TryParse(args[0], out bool result)) {
			enabled = result;
		} else {
			CommandConsole.LogError(GetLog("CommandConsole.SetPvpInvalidParams"));
			return;
		}
		MPConfig.AllowPVP = enabled;
		_MPSteamworks.SetLobbyData(
			TeamRuleManager.GetRuleKey(MPKeys.DEFAULT_TEAM, MPKeys.DEFAULT_TEAM),
			TeamRuleManager.SetRule(MPKeys.DEFAULT_TEAM, MPKeys.DEFAULT_TEAM, RuleType.Pvp, enabled));
		RuleConfigLoader.SaveCurrentRulesToFile();
	}

	/// <summary>
	/// 设置PVP伤害倍率
	/// </summary>
	public void SetDamageRule(string[] args) {
		if (!EnsureHostPrivileges()) return;
		// 循环解析
		for (int i = 0; i + 1 < args.Length; i += 2) {
			if (DamageRules.FloatFieldNames.Contains(args[i].ToLower())
				&& float.TryParse(args[i + 1], out var value))
				damageRules.SetField(args[i].ToLower(), value);
		}

		_MPSteamworks.SetLobbyData(
			MPKeys.DAMAGE_CONFIG,
			JsonConvert.SerializeObject(damageRules.FloatFieldValues));
	}

	/// <summary>
	/// PVPRule补全函数
	/// </summary>
	public void DamageRuleAutocomplete(CommandConsole.CommandAutocomplete autocomplete) {
		int argIndex = autocomplete.activeArg;
		// argIndex % 2 == 0
		if ((argIndex & 0b1) == 0b0) {
			// 转为键值对
			var desc = damageRules.FloatFieldValues.Select(field => (
						name: field.Key, value: field.Value.ToString()));
			// 添加非Host标识
			if (!MPSteamworks.IsHost) {
				desc.Append((YOU_ARE_NOT_HOST, Get("CommandConsole.PleaseCallHost")));
				autocomplete.Reject();
			}
			autocomplete.FromArrayWithDesc(desc.ToList());
		} else {
			string vis = autocomplete.ArgumentAt(argIndex).Trim();
			var candidates = new List<string> { "0", "0.1", "0.2", "0.5", "1", "2", "5", "10" };
			if (!float.TryParse(vis, out _)) autocomplete.Reject();
			else if (!string.IsNullOrEmpty(vis) && !candidates.Contains(vis)) candidates.Add(vis);
			// 添加非Host标识
			if (!MPSteamworks.IsHost) {
				candidates.Add(YOU_ARE_NOT_HOST);
				autocomplete.Reject();
			}
			autocomplete.FromArray(candidates);
		}
	}

	/// <summary>
	/// 加入一个队伍
	/// </summary>
	public void JoinTeam(string[] args) {
		if (!EnsureInLobby()) return;
		string teamName = (args == null || args.Length < 1)
			? MPKeys.DEFAULT_TEAM
			: args[0].Trim().ToLower();

		if (string.IsNullOrEmpty(teamName)) return;

		if (!TeamRuleManager.activeTeams.Contains(teamName)) {
			CommandConsole.LogError(GetLog("CommandConsole.TeamNotExist", teamName));
			return;
		}
		// 更新当前队伍和玩家间规则
		CurrentTeam = teamName;
		TeamRuleManager.UpdateActiveRules(CurrentTeam);
		// 执行加入队伍远程命令
		if (_MPSteamworks.LobbyData.TryGetValue(MPKeys.JOIN_TEAM_COMMAND + "_" + teamName, out string? joinCmd))
			Patch_CommandConsole.ExecuteCommandForcefully(joinCmd);
		// 更新玩家数据, 触发同步
		_MPSteamworks.SetMemberData(MPKeys.TEAM, teamName);
		// 场景物品同步刷新
		SceneItemModule.Instance.ChangeTeam();
		//_MPSteamworks.SendAllMemberData();
		CommandConsole.Log(GetLog("CommandConsole.JoinedTeam", teamName));
	}

	#endregion

	#region[玩家间操作]

	/// <summary>
	/// 发送信息到他人控制台<br/>
	/// 接受函数 <see cref="MPPacketHandlers.HandleBroadcastMessage"/><br/>
	/// </summary>
	public void Talk(string[] args) {
		if (!EnsureInLobby()) return;
		var name = MPConfig.RemotePlayerName == "" ? SteamClient.Name : MPConfig.RemotePlayerName;
		var writer = GetWriter(MPSteamworks.UserSteamId, MPProtocol.BroadcastId, PacketType.BroadcastMessage);
		writer.Put(true);// 显示在tag中
		writer.Put(name + ": " + string.Join(" ", args));

		// 发送给所有人
		_MPSteamworks.Broadcast(writer);
	}

	/// <summary>
	/// 发送信息到他人字幕
	/// </summary>
	public void SubtitleTalk(string[] args) {
		if (!EnsureInLobby()) return;
		var name = MPConfig.RemotePlayerName == "" ? SteamClient.Name : MPConfig.RemotePlayerName;
		var writerMessage = BuildingMessage(name + ": " + string.Join(" ", args), UIDisplayType.Subtitle, logToConsole: false);
		if (writerMessage != null)
			_MPSteamworks.Broadcast(writerMessage);
	}

	public void SetPlayerColorCommand(string[] args) {
		if (args == null || args.Length == 0) {
			CommandConsole.LogError(GetLog("CommandConsole.PlayerColorUsage"));
			return;
		}

		if (!TryParsePlayerColor(args, out var color, out var parseError)) {
			CommandConsole.LogError(parseError);
			return;
		}

		_LocalPlayer.SetPlayerColor(color);
		MPConfig.RemotePlayerColor = color;
		SyncLocalPlayerColor();
		CommandConsole.Log(GetLog("CommandConsole.PlayerColorSet", color.r, color.g, color.b));
	}

	/// <summary>
	/// 向某人TP
	/// </summary>
	public void TpToPlayer(string[] args) {
		if (!EnsureInLobby()) return;

		if (!IsInitialized) {
			CommandConsole.LogError(GetLog("CommandConsole.WorldNotInitialized"));
			return;
		}

		if (ulong.TryParse(args[0], out ulong playerId)) {
			var ids = DictionaryExtensions.FindByKeySuffix(_RPManager.Players.Keys, playerId);
			// 未找到对应id
			if (ids.Count == 0) {
				CommandConsole.LogError(GetLog("CommandConsole.TargetIdNotFound"));
				return;
			}
			// 找到多个对应id
			if (ids.Count > 1) {
				string idStr = string.Join("\n", ids);
				CommandConsole.LogError(GetLog("CommandConsole.MultipleMatchingIds", idStr));
				return;
			}
			// 找到对应id,发出传送请求
			var writer = GetWriter(MPSteamworks.UserSteamId, ids[0], PacketType.PlayerTeleportMessage);
			writer.Put(false);
			_MPSteamworks.SendToPeer(ids[0], writer);
		}
	}

	/// <summary>
	/// 通过指令获取全部大厅信息,包含Id/名称/房主/游戏模式等
	/// </summary>
	public async void GetAllLobby(string[] args) {
		await _MPSteamworks.RefreshLobbyListAsync();
		foreach (var lobby in _MPSteamworks.LastFetchedLobbies) {
			var gamemode = lobby.GetData(MPKeys.GAMEMODE_JSON);
			try {
				GameModeData gameModeData = JsonConvert.DeserializeObject<GameModeData>(gamemode);
				if (gameModeData != null) gamemode = gameModeData.gamemodeName;
			} catch (Exception ex) {
				MPMain.LogError(GetLog("MPCore.GamemodeParseError", gamemode, ex.Message));
			}

			CommandConsole.Log(GetLog(
				"CommandConsole.LobbyInfo", lobby.Id, lobby.GetData(MPKeys.LOBBY_NAME),
				lobby.GetData(MPKeys.OWNER_NAME), gamemode));
		}
	}

	public void Check(string[] args) {
		if (!EnsureInLobby()) return;

		if (args.Length == 0 || !checkOptions.Contains(args[0].ToLower())) {
			CommandConsole.LogError("[MP Debug] use parameter");
			return;
		}

		for (int i = 1; i < args.Length; ++i) {
			if (ulong.TryParse(args[i], out ulong playerId)) {
				// 发送请求检查项目
				var writer = GetWriter(MPSteamworks.UserSteamId, playerId, PacketType.PlayerCheckRequest);
				writer.Put(args[0].ToLower());
				_MPSteamworks.SendToPeer(playerId, writer);
			} else {
				CommandConsole.LogError($"[MP Debug] {args[i]} is not a playerId");
			}
		}
	}

	#endregion

	#region[执行远程命令操作]

	/// <summary>
	/// 玩家远程命令执行核心逻辑
	/// </summary>
	private void ExecutePcmd(string[] args) {
		if (!EnsureHostPrivileges()) return;
		if (args.Length == 0) {
			CommandConsole.LogError(GetLog("CommandConsole.RemoteCommandInsufficientParams"));
			return;
		}
		// 严格约束: 命令必须在分号之后分号后的所有内容由原版 CancelCommandExecution 截获
		string? payload = CommandConsole.instance?.CancelCommandExecution()?.Trim();
		if (string.IsNullOrEmpty(payload)) return;

		var writer = GetWriter(MPSteamworks.UserSteamId, MPProtocol.BroadcastId, PacketType.RemoteCommand);
		writer.Put(payload);

		bool sentToAll = false;
		HashSet<ulong> targetIds = new HashSet<ulong>(); // 使用 HashSet 防止玩家输入重复 ID 发送多次
		// 遍历分号前的所有参数作为目标
		foreach (var arg in args) {
			string targetStr = arg.ToLower();
			if (targetStr == "all") {
				sentToAll = true;
				break; // 如果有 all, 直接中断目标解析, 按全员处理
			} else if (ulong.TryParse(targetStr, out ulong targetId)) targetIds.Add(targetId);
			else CommandConsole.LogError(GetLog("CommandConsole.RemoteCommandInvalidTarget"));
		}
		// 执行分发
		if (sentToAll) {
			MPSteamworks.Instance.Broadcast(writer);
			Patch_CommandConsole.ExecuteCommandForcefully(payload);
			CommandConsole.Log(GetLog("CommandConsole.RemoteCommandSentToAll", payload));
		} else if (targetIds.Count > 0) {
			foreach (var id in targetIds) {
				if (_RPManager.Players.TryGetValue(id, out var container))
					MPSteamworks.Instance.SendToPeer(id, writer);
				CommandConsole.Log(GetLog("CommandConsole.RemoteCommandSentToPlayer", container.PlayerName, payload));
			}
		}
	}

	/// <summary>
	/// rcon 专属的嵌套补全代理
	/// </summary>
	private void PcmdAutocomplete(CommandConsole.CommandAutocomplete autocomplete) {
		if (!MPSteamworks.IsHost) {
			autocomplete.FromArray(new[] { YOU_ARE_NOT_HOST });
			autocomplete.Reject(); // 不是房主直接标红拒绝
			return;
		}

		// 提供下拉菜单候选
		var targets = _RPManager.Players.Values.Select(p => (id: p.PlayerId.ToString(), name: p.PlayerName)).ToList();
		targets.Insert(0, ("all", "all player"));
		autocomplete.FromArrayWithDesc(targets);

		// 实时输入验证 (输错目标时字体变红)
		string currentArg = autocomplete.ArgumentAt(autocomplete.activeArg).ToLower();
		if (!string.IsNullOrEmpty(currentArg)) {
			// 合法条件: 要么是 all, 要么是分号, 要么是纯数字(SteamID)
			bool isValid = currentArg == "all" || currentArg == ";" || ulong.TryParse(currentArg, out _);
			if (!isValid) autocomplete.Reject();
		}
	}

	/// <summary>
	/// 队伍远程命令: tcmd [Team1] [Team2] ; [Cmd1] ; [Cmd2]
	/// </summary>
	private void ExecuteTcmd(string[] args) {
		if (!EnsureHostPrivileges()) return;
		if (args.Length == 0) {
			CommandConsole.LogError(GetLog("CommandConsole.TeamRemoteCommandInsufficientParams"));
			return;
		}

		string? payload = CommandConsole.instance?.CancelCommandExecution()?.Trim();
		if (string.IsNullOrEmpty(payload)) return;

		var writer = GetWriter(MPSteamworks.UserSteamId, MPProtocol.BroadcastId, PacketType.RemoteCommand);
		writer.Put(payload);

		HashSet<ulong> sentPlayers = new HashSet<ulong>();
		List<string> validTeams = new List<string>();
		bool localNeedsExec = false;
		// 遍历所有目标队伍
		foreach (var arg in args) {
			string targetStr = arg.ToLower();
			if (TeamRuleManager.activeTeams.TryGetValue(targetStr, out var team)) {
				validTeams.Add(team);
				if (CurrentTeam == team) localNeedsExec = true;
				// 给队伍里的每个玩家发包 (利用 HashSet 自动去重, 防止某玩家在多个逻辑队伍里被重复发包)
				foreach (var playerId in _RPManager.GetPlayersInTeam(targetStr)) 
					if (sentPlayers.Add(playerId)) MPSteamworks.Instance.SendToPeer(playerId, writer);
			} else CommandConsole.LogError(GetLog("CommandConsole.TeamRemoteCommandInvalidTarget"));
		}
		if (localNeedsExec) Patch_CommandConsole.ExecuteCommandForcefully(payload);
		if (validTeams.Count > 0) CommandConsole.Log(GetLog("CommandConsole.TeamRemoteCommandSent", string.Join(", ", validTeams), payload));
	}

	/// <summary>
	/// tcon 专属的嵌套补全代理
	/// </summary>
	private void TcmdAutocomplete(CommandConsole.CommandAutocomplete autocomplete) {
		if (!MPSteamworks.IsHost) {
			autocomplete.FromArray(new[] { YOU_ARE_NOT_HOST });
			autocomplete.Reject();
			return;
		}

		// 提供下拉菜单候选
		var targets = TeamRuleManager.activeTeams.Select(t => (name: t, desc: "Team")).ToList();
		autocomplete.FromArrayWithDesc(targets);

		// 实时输入验证
		string currentArg = autocomplete.ArgumentAt(autocomplete.activeArg).ToLower();
		if (!string.IsNullOrEmpty(currentArg)) {
			// 合法条件: 要么是分号, 要么存在于活动队伍字典中
			bool isValid = currentArg == ";" || TeamRuleManager.activeTeams.Contains(currentArg);
			if (!isValid) autocomplete.Reject();
		}
	}

	/// <summary>
	/// 自动命令执行
	/// </summary>
	private void ExecuteAcmd(string[] args) {
		if (!EnsureHostPrivileges()) return;
		if (args.Length == 0) {
			CommandConsole.LogError(GetLog("CommandConsole.AutoCommandInvalidFormat"));
			return;
		}

		string? payload = CommandConsole.instance?.CancelCommandExecution()?.Trim();
		if (string.IsNullOrEmpty(payload)) return;
		List<string> registeredKeys = new List<string>();
		// 遍历所有触发时机
		foreach (var arg in args) {
			string trigger = arg.ToLower();
			string triggerKey = "";

			if (trigger == "join") triggerKey = MPKeys.JOIN_COMMAND;
			else if (trigger == "restart") triggerKey = MPKeys.RESTART_COMMAND;
			else if (trigger.StartsWith("jointeam_")) {
				// 取出前缀后的具体队伍名
				string teamName = trigger.Substring("jointeam_".Length);
				triggerKey = MPKeys.JOIN_TEAM_COMMAND + "_" + teamName;
			} else {
				CommandConsole.LogError(GetLog("CommandConsole.AutoCommandInvalidTrigger"));
				continue;
			}

			_MPSteamworks.SetLobbyData(triggerKey, payload);
			registeredKeys.Add(triggerKey);
		}

		if (registeredKeys.Count > 0) CommandConsole.Log(GetLog("CommandConsole.AutoCommandRegisterSuccess", string.Join(", ", registeredKeys), payload));
	}

	/// <summary>
	/// acmd 专属的嵌套补全代理 (支持动态多级参数)
	/// </summary>
	private void AcmdAutocomplete(CommandConsole.CommandAutocomplete autocomplete) {
		if (!MPSteamworks.IsHost) {
			autocomplete.FromArray(new[] { YOU_ARE_NOT_HOST });
			autocomplete.Reject();
			return;
		}

		// 提供下拉菜单候选
		var targets = new List<(string name, string desc)> {
			("join", "player join lobby"),
			("restart", "player restart game")
		};
		foreach (var team in TeamRuleManager.activeTeams) 
			targets.Add(("jointeam_" + team, $"player join {team} team"));
		autocomplete.FromArrayWithDesc(targets);

		// 2. 实时输入验证
		string currentArg = autocomplete.ArgumentAt(autocomplete.activeArg).ToLower();
		if (!string.IsNullOrEmpty(currentArg)) {
			// 合法条件: 要么是分号, 要么存在于我们刚刚构建的合法列表中
			bool isValid = currentArg == ";" || targets.Any(t => t.name == currentArg);
			if (!isValid) autocomplete.Reject();
		}
	}

	#endregion

	#region[大厅/连接事件触发函数]

	/// <summary>
	/// 处理加入大厅事件
	/// </summary>
	/// <param name="lobby"></param>
	private void HandleLobbyEntered(Lobby lobby) {
		MPMain.LogInfo(GetLog("MPCore.EnteringLobby", lobby.Id.ToString()));

		// 启动协程发送请求初始化数据
		if (IsInLobby && !IsInitialized && !MPSteamworks.IsHost) {
			StartCoroutine(InitGamemodeRoutine());
		}

		// 设置加入时玩家数据信息
		joinedMemberData();

		// 显示加入大厅信息
		StartCoroutine(ShowLobbyData());

		// 显示加入大厅信息
		IEnumerator ShowLobbyData() {
			// 在大厅未初始化
			while (IsInLobby && !IsInitialized) yield return null;
			// 初始地图加载
			if (WorldLoader.initialized)
				while (!WorldLoader.isLoaded)
					yield return null;

			yield return new WaitForSecondsRealtime(0.5f);
			// 地图重载等待
			if (WorldLoader.initialized)
				while (!WorldLoader.isLoaded)
					yield return null;

			var message = GetRandom("0_DisplayMessage.EnteredMessages",
				lobby.GetData(MPKeys.LOBBY_NAME), lobby.MemberCount, lobby.MaxMembers, lobby.Id.Value);
			SystemMessage(message, UIDisplayType.AscentHeader);
		}
	}

	/// <summary>
	/// 获取游戏模式数据的协程
	/// </summary>
	private IEnumerator InitGamemodeRoutine() {
		if (MPSteamworks.IsHost || IsInitialized || !IsInLobby) yield break;

		for (int i = 0; i < 3; i++) {
			if (!IsInLobby || IsInitialized) yield break;

			string rawData = _MPSteamworks._currentLobby.GetData(MPKeys.GAMEMODE_JSON);
			// 空数据尝试重试, 同时请求一次数据刷新
			if (string.IsNullOrEmpty(rawData)) {
				MPMain.LogWarning(GetLog("MPCore.GamemodeDataNotSynced", (i + 1).ToString()));
				_MPSteamworks.RefreshLobbyData();
				yield return new WaitForSeconds(1.0f);
				continue; // 提前进入下一次重试
			}

			MPMain.LogInfo(GetLog("MPCore.GamemodeDataReceived", rawData));
			// 尝试解析 JSON
			GameModeData data = null;
			try {
				data = JsonConvert.DeserializeObject<GameModeData>(rawData);
			} catch (JsonException ex) {
				MPMain.LogError(GetLog("MPCore.GamemodeParseError", rawData, ex.Message));
			}
			// 解析失败, 等待后重试
			if (data == null) {
				yield return new WaitForSeconds(1.0f);
				continue;
			}

			// 解析成功则加载
			LoadGameMode(data);
			// 等待地图加载完成
			yield return new WaitUntil(() => WorldLoader.isLoaded == true);
			// 加载完成后执行加入指令
			string cmdData = _MPSteamworks._currentLobby.GetData(MPKeys.JOIN_COMMAND);
			if (!string.IsNullOrEmpty(cmdData))
				Patch_CommandConsole.ExecuteCommandForcefully(cmdData);

			yield break;
		}

		if (!IsInitialized && !MPSteamworks.IsHost) {
			MPMain.LogError(GetLog("MPCore.HandshakeFailed"));
			Leave(null);
		}
	}

	/// <summary>
	/// 加入房间完成后设置的玩家数据
	/// </summary>
	void joinedMemberData() {
		// 设置玩家个人数据
		var joinMsgArray = GetAll("0_DisplayMessage.JoinMessages");
		var leaveMsgArray = GetAll("0_DisplayMessage.LeaveMessages");

		int joinLen = joinMsgArray?.Length ?? 0;
		int leaveLen = leaveMsgArray?.Length ?? 0;
		int minLength = Math.Min(joinLen, leaveLen);

		var random = new System.Random();
		int randomInt = minLength > 0 ? random.Next(minLength) : -1;
		// 获取玩家名称
		var playerName = MPConfig.RemotePlayerName == "" ? SteamClient.Name : MPConfig.RemotePlayerName;

		// 保底格式化
		string rawJoinTemplate = (randomInt >= 0 && joinMsgArray != null) ? joinMsgArray[randomInt] : "{0} join";
		string rawLeaveTemplate = (randomInt >= 0 && leaveMsgArray != null) ? leaveMsgArray[randomInt] : "{0} leave";

		string finalJoinMsg = SafeFormat(rawJoinTemplate, playerName);
		string finalLeaveMsg = SafeFormat(rawLeaveTemplate, playerName);

		// 获取玩家颜色
		var playerColor = MPUtil.SerializePlayerColor(_LocalPlayer != null ? _LocalPlayer.PlayerColor : MPConfig.RemotePlayerColor);

		_MPSteamworks.SetMemberData(new Dictionary<string, string>() {
				{ MPKeys.PREFAB_ID, _LocalPlayer != null ? _LocalPlayer.FactoryId : "" },
				{ MPKeys.PLAYER_NAME, playerName },
				{ MPKeys.PLAYER_COLOR, playerColor},
				{ MPKeys.JOIN_MESSAGE, finalJoinMsg },
				{ MPKeys.LEAVE_MESSAGE, finalLeaveMsg },
				{ MPKeys.TEAM, MPKeys.DEFAULT_TEAM },
			});
	}

	/// <summary>
	/// 处理大厅成员加入
	/// </summary> 
	private void HandleLobbyMemberJoined(Friend friend) {

	}

	/// <summary>
	/// 处理离开大厅事件
	/// </summary>
	/// <param name="friend"></param>
	private void HandleLobbyMemberLeft(Friend friend) {
		_RPManager.ProcessPlayerLeave(friend.Id);
		// 如果在大厅且已初始化且有连接,允许发送数据
		LocalPlayer.Instance.ShouldSendData = IsInLobby && IsInitialized && MPSteamworks.Instance.HasConnections;
	}

	/// <summary>
	/// 处理玩家连接事件
	/// </summary>
	private void HandlePlayerConnected(SteamId steamId) {
		if (MPSteamworks.IsHost) {
			SceneItemModule.Instance.HandleSceneRemoveChunkRequest(steamId);
			EnemySyncModule.Instance.HandleSnapshotRequest(steamId);
			ClimbableSyncModule.Instance.HandleChunkRequest(steamId);
		}
		// 如果在大厅且已初始化且有连接,允许发送数据
		LocalPlayer.Instance.ShouldSendData = IsInLobby && IsInitialized && MPSteamworks.Instance.HasConnections;
	}

	/// <summary>
	/// 处理玩家断连事件
	/// </summary>
	private void HandlePlayerDisconnected(SteamId steamId) {
		MPMain.LogInfo(GetLog("MPCore.PlayerDisconnected", steamId.ToString()));
		_RPManager.ProcessPlayerLeave(steamId);
		// 如果在大厅且已初始化且有连接,允许发送数据
		LocalPlayer.Instance.ShouldSendData = IsInLobby && IsInitialized && MPSteamworks.Instance.HasConnections;
	}

	/// <summary>
	/// 处理事件总线 大厅邀请OnLobbyInvite
	/// </summary>
	private void HandleLobbyInvite(Friend friend, Lobby lobby) {
		var message = GetRandom("0_DisplayMessage.InviteReceivedMessages", friend.Name, lobby.GetData(MPKeys.LOBBY_NAME));
		SystemMessage(message, UIDisplayType.AscentHeader);
	}

	/// <summary>
	/// 处理事件总线 大厅数据(规则)改变OnLobbyDataChange<br/>
	/// 调用者: <see cref="MPSteamworks.HandleLobbyDataChanged"/><br/>
	/// 调用者: <see cref="MPSteamworks.RefreshLobbyData"/><br/>
	/// </summary>
	private void HandleLobbyDataChanged(Dictionary<string, string> changedData) {
		MPMain.LogInfo(GetLog("MPCore.LobbyDataChanged", string.Join(", ", changedData.Select(kvp => $"{kvp.Key}={kvp.Value}"))));
		if (changedData == null) return;
		// 游戏模式切换
		if (changedData.TryGetValue(MPKeys.GAMEMODE_JSON, out var gameModeValue))
			StartCoroutine(InitGamemodeRoutine());
		// 处理是否允许作弊的特殊键, 直接影响游戏机制
		if (changedData.TryGetValue(MPKeys.ALLOW_CHEATS, out var cheatsValue)) {
			IsAllowCheats = bool.TryParse(cheatsValue, out var parsed) && parsed;
			// 明确要求关闭作弊
			if (!IsAllowCheats) {
				CommandConsole.cheatsEnabled = false;
				ENT_Player.GetPlayer()?.noclip = false;
				ENT_Player.GetPlayer()?.SetGodMode(false);
			}
		}
		// 处理活跃队伍列表的特殊键, 直接影响规则设置界面和规则应用逻辑
		if (changedData.TryGetValue(MPKeys.ACTIVE_TEAMS, out var activeTeamsValue)) {
			var teams = activeTeamsValue.Split(',').Select(s => s.Trim()).Where(s => !string.IsNullOrEmpty(s));
			TeamRuleManager.UpdateActiveTeams(teams);
			// 队伍消失 切换为默认队伍
			if (!TeamRuleManager.activeTeams.Contains(CurrentTeam)) JoinTeam([MPKeys.DEFAULT_TEAM]);
		}
		// 规则相关的键以 "Rule_" 开头,例如 "Rule_{TeamA}_{TeamB}"为两个队伍之间的规则的键
		// 值为 "pvp:1,grab:0,hang:1" 等
		var ruleChange = false;
		foreach (var kvp in changedData) {
			var teamNames = kvp.Key.Split('_');
			if (teamNames.Length == 3 && teamNames[0] == "Rule") {
				// 更新规则缓存
				TeamRuleManager.UpdateRuleCache(kvp.Key, kvp.Value);
				if (teamNames[1] == CurrentTeam || teamNames[1] == MPKeys.DEFAULT_TEAM) ruleChange = true;
			}
		}
		// 如果规则对当前玩家有影响, 则更新当前玩家的实际规则
		if (ruleChange) TeamRuleManager.UpdateActiveRules(CurrentTeam);
		// 伤害规则
		if (changedData.TryGetValue(MPKeys.DAMAGE_CONFIG, out var damageValue))
			damageRules = JsonConvert.DeserializeObject<DamageRules>(damageValue) ?? new DamageRules();
		// 生物同步切换
		// (原先误把 MonoBehaviour.enabled 赋给开关, 客机的生物同步状态与主机设置无关)
		if (changedData.TryGetValue(MPKeys.ENEMY_SYNC, out var enemySyncValue)
			&& bool.TryParse(enemySyncValue, out var enemySync)
			&& _WorldSyncManager.TryGetModule("EnemySync", out var enemyModule)) {
			if (enemyModule.IsEnabled != enemySync) MPMain.LogInfo(GetLog("MPCore.EnemySyncFollowHost", enemySync));
			enemyModule.IsEnabled = enemySync;
		}
	}

	/// <summary>
	/// 处理事件总线 玩家数据改变OnMemberDataChanged<br/>
	/// </summary>
	private void HandleMemberDataChanged(Friend steamId, Dictionary<string, string> data) {
		if (steamId.Id == MPSteamworks.UserSteamId) return;
		if (!_MPSteamworks._allConnections.ContainsKey(steamId.Id)) return;
		MPMain.LogInfo(GetLog("MPCore.SteamIdDataDebug",
			steamId.Id, string.Join(", ", data.Select(kvp => $"{kvp.Key}={kvp.Value}"))));
		_RPManager.ProcessMemberData(steamId.Id, data);
	}

	/// <summary>
	/// 处理事件总线 大厅房主变更
	/// </summary>
	private void HandleLobbyHostChanged(Friend steamId, bool isHost) {
		if (isHost) {
			_MPSteamworks.LobbyData.TryGetValue(MPKeys.ACTIVE_TEAMS, out var teams);
			TeamRuleManager.AddActiveTeams(teams.Split(','));
		}
	}

	#endregion

	#region[联机状态函数]
	public static void SetStatus(MPStatus mask, MPStatus value) {
		MultiPlayerStatus.SetField(mask, value);
	}

	#endregion

	#region[工具函数]

	/// <summary>
	/// 在主要UI显示系统消息,并在控制台输出
	/// </summary>
	public static void SystemMessage(string message, UIDisplayType displayType, float duration = 5.0f) {
		UI_Manager.DisplayMessage(message, displayType, duration);
		CommandConsole.Log($"[SYSTEM] {message}");
	}

	/// <summary>
	/// 将内容复制到系统剪贴板
	/// </summary>
	private static void CopyToClipboard(string text) {
		GUIUtility.systemCopyBuffer = text;
	}

	private void SyncLocalPlayerColor() {
		if (_MPSteamworks.IsInLobby) {
			_MPSteamworks.SetMemberData(MPKeys.PLAYER_COLOR, MPUtil.SerializePlayerColor(_LocalPlayer.PlayerColor));
		}
	}

	private bool TryParsePlayerColor(string[] args, out Color32 color, out string errorMessage) {
		if (args.Length == 1) {
			if (MPUtil.PlayerColorPresets.TryGetValue(args[0], out color)) {
				errorMessage = string.Empty;
				return true;
			}

			errorMessage = GetLog(
				"CommandConsole.PlayerColorInvalidPreset",
				string.Join(", ", MPUtil.PlayerColorPresets.Keys.OrderBy(name => name)));
			return false;
		}

		if (args.Length == 3) {
			if (MPUtil.TryParseColorChannel(args[0], out var r)
				&& MPUtil.TryParseColorChannel(args[1], out var g)
				&& MPUtil.TryParseColorChannel(args[2], out var b)) {
				color = new Color32((byte)r, (byte)g, (byte)b, 255);
				errorMessage = string.Empty;
				return true;
			}

			color = default;
			errorMessage = GetLog("CommandConsole.PlayerColorInvalidRgb");
			return false;
		}

		color = default;
		errorMessage = GetLog("CommandConsole.PlayerColorUsage");
		return false;
	}



	/// <summary>
	/// 确保在大厅中使用指令
	/// </summary>
	private bool EnsureInLobby() {
		if (!_MPSteamworks.IsInLobby) {
			CommandConsole.LogError(GetLog("CommandConsole.NeedToBeInLobby"));
			return false;
		}
		return true;
	}

	/// <summary>
	/// 确保使用指令的是主机
	/// </summary>
	private bool EnsureHostPrivileges() {
		if (!_MPSteamworks.IsInLobby) {
			CommandConsole.LogError(GetLog("CommandConsole.NeedToBeInLobby"));
			return false;
		}
		if (!MPSteamworks.IsHost) {
			CommandConsole.LogError(GetLog("CommandConsole.NeedToBeHost"));
			return false;
		}
		return true;
	}

	#endregion
}
