using HarmonyLib;
using Steamworks.Data;
using System;
using System.Collections.Generic;
using Unity.VisualScripting;
using UnityEngine;
using WKMPMod.Core;
using WKMPMod.Data;
using WKMPMod.NetWork;
using WKMPMod.RemotePlayers;
using WKMPMod.Util;
using static ENT_Player;
using static WKMPMod.Data.MPWriterPool;
using Quaternion = UnityEngine.Quaternion;
using Vector3 = UnityEngine.Vector3;

namespace WKMPMod.Components;

//仅获取本地玩家信息并触发事件给其他系统使用
//仅在联机时创建一个实例
public class LocalPlayer : MonoSingleton<LocalPlayer> {

	#region[字段和属性 - 更新数据状态缓存]

	// 状态缓存
	public PlayerData LastPlayerData => _lastPlayerData;
	private PlayerData _lastPlayerData;
	private string[] _handItemPrefabNames = new string[2];
	private List<IDType> _farPlayersBuffer = new List<IDType>(16);
	public List<IDType> _nearPlayersBuffer = new List<IDType>(16);  // 近处玩家,大部分数据可以仅对near发送
	public Dictionary<string, string> extraPlayerData = new();  // 玩家额外数据字典(背包状态 perk状态等)
	public const float LIMIT_SENDING_DISTANCE = 2400.0f;             // 超过该距离时仅保证最小更新频率发送数据

	#endregion

	#region[字段和属性 - 本地其他数据]

	// 玩家标识
	public IDType UserId { get; private set; }          // 本地玩家SteamID
	public string FactoryId { get; set; }// 预制体工厂ID
	public Color32 PlayerColor { get; private set; }

	#endregion

	#region[字段和属性 - 玩家间交互]

	// 状态存储: 谁正在对本地玩家施加交互
	private readonly HashSet<IDType> _playersGrabbingMe = new();    // 被该Id的玩家拖拽
	private readonly HashSet<IDType> _playersHangingMe = new();   // 被该Id的玩家抓取

	#endregion

	#region[字段和属性 - 定时器]

	// 定时器
	private TickTimer _sendDataTimer;// 本地玩家数据频率器, 定时发送玩家数据
	private TickTimer _teleportCooldownTimer;// 传输状态定时器, 期间内传送标记为真
	private TickTimer _minUpdateFrequencyTimer = new TickTimer(10.0f, true);// 最小更新频率定时器

	#endregion

	#region[字段和属性 - 缓存引用]

	// 缓存引用
	private ENT_Player _cachedPlayer;
	private Hand[] _cachedHands;

	#endregion

	#region[字段和属性 - 其他]

	// 网络发送控制
	public bool ShouldSendData { get; set; } = false;

	private static readonly AccessTools.FieldRef<Item, HandItem> _handItemField =
		AccessTools.FieldRefAccess<Item, HandItem>("handItem");

	#endregion

	#region[Unity生命周期函数]

	public void Start() {
		DataReader.Register<PlayerData>(PlayerData.Deserialize);
		DataWriter.Register<PlayerData>(PlayerData.Serialize);
		InitializeTimers();
		CachePlayerReferences();
		EventBusGame.OnRemoteHangStateChanged += HandleRemoteHangChanged;
		EventBusGame.OnRemoteGrabStateChanged += HandleRemoteGrabChanged;
	}

	public void Update() {
		// 不需要发送时停止更新, 该值由 联机管理类 控制
		if (!ShouldSendData) return;
		// 发送本地玩家数据
		TrySendLocalPlayerData();
	}

	protected override void OnDestroy() {
		base.OnDestroy();
		// 组件销毁时必须注销事件, 防止内存泄漏
		EventBusGame.OnRemoteHangStateChanged -= HandleRemoteHangChanged;
		EventBusGame.OnRemoteGrabStateChanged -= HandleRemoteGrabChanged;
	}
	#endregion

	#region[初始化方法]

	// 初始化定时器
	private void InitializeTimers() {
		_sendDataTimer = new TickTimer(MPConfig.DataSendFrequency, true);  // 20Hz
		_teleportCooldownTimer = new TickTimer(1.0f);         // 传送冷却1秒
	}

	// 缓存玩家引用
	public void CachePlayerReferences() {
		_cachedPlayer = ENT_Player.GetPlayer();
		if (_cachedPlayer != null) {
			_cachedHands = _cachedPlayer.hands;
		}
	}

	// 重置状态缓存
	public void Initialize(IDType userId, string factoryId, Color32 playerColor) {
		MPMain.LogDebug(userId.ToString());
		UserId = userId;
		FactoryId = factoryId;
		PlayerColor = playerColor;
		_lastPlayerData = default;

		_playersGrabbingMe.Clear();
		_playersHangingMe.Clear();
	}

	#endregion

	#region[网络事件回调]

	/// <summary>
	/// 被其他玩家拖拽
	/// </summary>
	private void HandleRemoteHangChanged(IDType remoteId, bool isActive) {
		if (isActive) _playersHangingMe.Add(remoteId);
		else _playersHangingMe.Remove(remoteId);
	}

	/// <summary>
	/// 被其他玩家抓住
	/// </summary>
	private void HandleRemoteGrabChanged(IDType remoteId, bool isActive) {
		if (isActive) _playersGrabbingMe.Add(remoteId);
		else _playersGrabbingMe.Remove(remoteId);
	}

	#endregion

	#region[数据发送核心逻辑]

	/// <summary>
	/// 尝试发送本地玩家数据 (结合距离剔除算法)
	/// 接收函数: <see cref="MPPacketHandlers.HandlePlayerDataUpdate"/>
	/// </summary>
	private void TrySendLocalPlayerData() {
		// 发送给近距离玩家 常规频率定时器 && 位置发生了变化
		bool tickNormal = _sendDataTimer.TryTick();
		bool tickMinFreq = _minUpdateFrequencyTimer.TryTick();
		// 如果没有任何定时器触发, 返回
		if ((!tickNormal && !tickMinFreq) || !ValidatePlayerReferences() || _cachedPlayer.IsDead()) return;
		// 检查是否发生大于50米的位移 (50 * 50 = 2500)
		if (_lastPlayerData.unmanagedData.TimestampTicks != 0
			&& (_cachedPlayer.transform.position - _lastPlayerData.unmanagedData.position).sqrMagnitude >= 2500.0f) {
			// 强制本帧作为保底帧发送, 确保原本在近处(现在变成远处)的玩家A能收到这个离去包
			tickMinFreq = true;
			_minUpdateFrequencyTimer.Reset(); // 重新开始计算10秒
		}
		// 如果没有显著变换 && 不强制发送, 返回
		if (!CheckLocalPlayerUpdates(tickMinFreq)) return;
		// 获取距离分层列表 (将本地玩家当前位置作为中心点)
		// 2400m/玩家数量, 最小100m, 远距离玩家仅保证最小频率发送数据
		RPManager.Instance.GetPlayersByDistance(
			_cachedPlayer.transform.position,
			Math.Max(LIMIT_SENDING_DISTANCE / RPManager.Instance.Players.Count, 100.0f),
			_farPlayersBuffer,
			_nearPlayersBuffer
		);
		// 发送近距离玩家位置数据
		if (tickNormal && !tickMinFreq) {
			var writer = GetWriter(MPSteamworks.UserSteamId, MPProtocol.BroadcastId, PacketType.PlayerDataUpdate);
			writer.Write<PlayerData>(_lastPlayerData);
			writer.Put(false);

			foreach (ulong targetId in _nearPlayersBuffer)
				MPSteamworks.Instance.SendToPeer(targetId, writer, SendType.Unreliable | SendType.NoNagle);
			return;
		}
		// 发送全玩家位置数据+玩家数据
		if (tickMinFreq) {
			var writerFreq = GetWriter(MPSteamworks.UserSteamId, MPProtocol.BroadcastId, PacketType.PlayerDataUpdate);
			writerFreq.Write<PlayerData>(_lastPlayerData);
			writerFreq.Put(true);
			writerFreq.Write<Dictionary<string,string>>(BuildExtraPlayerData());

			foreach (ulong targetId in _nearPlayersBuffer)
				MPSteamworks.Instance.SendToPeer(targetId, writerFreq, SendType.Unreliable | SendType.NoNagle);
			foreach (ulong targetId in _farPlayersBuffer)
				MPSteamworks.Instance.SendToPeer(targetId, writerFreq, SendType.Unreliable | SendType.NoNagle);
		}
	}

	/// <summary>
	/// 获取玩家数据, 更新缓存状态, 并返回是否发生了变化
	/// </summary>
	/// <param name="forceUpdate">是否是强制更新</param>
	/// <returns>是否有显著变化</returns>
	public bool CheckLocalPlayerUpdates(bool forceUpdate) {
		GetHandData(0, forceUpdate, out var currentLHand, out bool leftItemChanged, out string leftItemPrefabName);
		GetHandData(1, forceUpdate, out var currentRHand, out bool rightItemChanged, out string rightItemPrefabName);

		var newState = new PlayerUnmanagedData {
			playId = UserId,
			TimestampTicks = DateTime.UtcNow.Ticks,
			position = _cachedPlayer.transform.position,
			rotation = _cachedPlayer.transform.rotation,
			LeftHand = currentLHand,
			RightHand = currentRHand,
		};
		// 更新纯值类型玩家状态 此方法只在显著变化或强制更新时替换缓存 
		bool stateChanged = _lastPlayerData.unmanagedData.UpdateIfChanged(newState, forceUpdate);
		// handItemUpdate 使用两个 bit 分别表示左手和右手物品是否更新 
		// itemPrefabName 只存储发生变化的物品名称, 顺序固定为左手 右手 
		byte itemUpdateMask = 0;
		if (leftItemChanged) itemUpdateMask |= 0b01;
		if (rightItemChanged) itemUpdateMask |= 0b10;

		if (itemUpdateMask != 0) {
			// 固定双槽位: [0] = 左手, [1] = 右手
			string[] slotNames = _lastPlayerData.itemPrefabNames ?? new string[2];
			if (slotNames.Length < 2) Array.Resize(ref slotNames, 2);
			if (leftItemChanged) slotNames[0] = leftItemPrefabName ?? string.Empty;
			if (rightItemChanged) slotNames[1] = rightItemPrefabName ?? string.Empty;
			_lastPlayerData.itemPrefabNames = slotNames;
		}

		_lastPlayerData.handItemUpdate = itemUpdateMask;
		if (stateChanged || itemUpdateMask != 0) {
			_lastPlayerData.unmanagedData.TimestampTicks = newState.TimestampTicks;
			return true;
		}
		return false;
	}

	/// <summary>
	/// 获取手部数据
	/// </summary>
	/// <param name="handIndex">手部索引</param>
	/// <param name="forceUpdate">是否强制更新</param>
	private bool UpdateHandItemPrefab(int handIndex,bool forceUpdate,
		string prefabName, out string changedPrefabName
	) {
		changedPrefabName = prefabName;
		bool changed = forceUpdate || !string.Equals(_handItemPrefabNames[handIndex], prefabName, StringComparison.Ordinal);
		if (changed) _handItemPrefabNames[handIndex] = prefabName;
		return changed;
	}

	private void GetHandData(int handIndex, bool forceUpdate,
		out PlayerUnmanagedData.HandData data, out bool itemChanged, out string itemPrefabName
	) {
		ENT_Player.Hand hand = handIndex == 0 ? _cachedHands[0] : _cachedHands[1];
		// 获取手部位置
		var currentItem = hand.inventoryHand.currentItem;
		Transform itemTransform = currentItem != null ? _handItemField(currentItem)?.transform : null;
		Vector3 position = itemTransform?.position ?? hand.GetHoldWorldPosition();
		data = new PlayerUnmanagedData.HandData {
			position = position,
		};
		itemChanged = false;
		itemPrefabName = null;
		IDType targetRemoteId = 0;
		switch (hand.interactState) {
			// 无交互时同步当前手持物品
			case InteractType.none: {
				itemChanged = UpdateHandItemPrefab(handIndex, forceUpdate, currentItem?.prefabName ?? RemoteHand.NONE_ITEM_NAME, out itemPrefabName);
				data.interactState = (byte)InteractType.none;
				break;
			}
			// 拖拽玩家时, 带有被抓玩家ID和目标点
			case InteractType.grab: {
				if (hand.grabTarget?.gameObject.TryGetComponent<RPContainerRef>(out var parent) == true) {
					targetRemoteId = parent.container.PlayerId;
					if (targetRemoteId != 0 && _playersGrabbingMe.Contains(targetRemoteId)) {
						data.interactState = (byte)InteractType.none;
						itemChanged = UpdateHandItemPrefab(handIndex, forceUpdate, RemoteHand.NONE_ITEM_NAME, out itemPrefabName);
						ReleaseAndRepelLocalHand(handIndex, targetRemoteId);
					} else {
						data.interactState = (byte)InteractType.grab;
						data.targetId = targetRemoteId;
						data.desiredPos = _cachedPlayer.camTransform.position + _cachedPlayer.camTransform.forward * 1.8f;
					}
				} else {
					data.interactState = (byte)InteractType.grab;
				}
				break;
			}
			// 抓取玩家时, 带有被抓玩家ID
			case InteractType.hanging: {
				if (hand.handhold?.gameObject.TryGetComponent<RPContainerRef>(out var parent) == true) {
					targetRemoteId = parent.container.PlayerId;
					if (targetRemoteId != 0 && _playersHangingMe.Contains(targetRemoteId)) {
						data.interactState = (byte)InteractType.none;
						itemChanged = UpdateHandItemPrefab(handIndex, forceUpdate, RemoteHand.NONE_ITEM_NAME, out itemPrefabName);
						ReleaseAndRepelLocalHand(handIndex, targetRemoteId);
					} else {
						data.interactState = (byte)InteractType.hanging;
						data.targetId = targetRemoteId;
					}
				} else {
					data.interactState = (byte)InteractType.hanging;
				}
				break;
			}
			default: {
				data.interactState = (byte)hand.interactState;
				break;
			}
		}
	}

	// 玩家数据字典(背包物品,是否携带道具等)
	public Dictionary<string, string> BuildExtraPlayerData() {
		extraPlayerData.Clear();
		// 背包物品
		foreach (var (item, count) in InventoryManager.GetInventoryItems(checkBag: true, checkHands: false, checkPouches: true)) {
			extraPlayerData[item] = count.ToString();
		}
		// 胶囊判定大型
		var playerCharacter = _cachedPlayer.GetComponent<CharacterController>();
		var height = _cachedPlayer.transform.localScale.y * playerCharacter.height;
		var radius = Math.Sqrt(playerCharacter.transform.localScale.x * playerCharacter.transform.localScale.z) * playerCharacter.radius;
		extraPlayerData[MPKeys.PLAYER_SCALE] = $"{height},{radius}";

		return extraPlayerData;
	}

	#endregion

	#region[辅助函数]

	// 验证或获取玩家引用
	private bool ValidatePlayerReferences() {
		if (_cachedPlayer == null) {
			_cachedPlayer = GetPlayer();
			if (_cachedPlayer == null) {
				MPMain.LogError(Localization.GetLog("LocalPlayer.DataAcquisitionException"));
				return false;
			}
			_cachedHands = _cachedPlayer.hands;
		}

		if (_cachedHands == null || _cachedHands.Length < 2) {
			MPMain.LogError(Localization.GetLog("LocalPlayer.HandDataAcquisitionException"));
			return false;
		}

		return true;
	}

	#endregion

	#region[工具函数]

	// 触发传送事件
	public void TriggerTeleport() {
		_teleportCooldownTimer.Reset();
	}

	public void ReleaseAndRepelLocalHand(int handIndex, IDType targetRemoteId) {
		_cachedPlayer.StopInteraction(handIndex);
		_cachedPlayer.AddForce(-_cachedPlayer.camTransform.forward, "RepelByRemote");
		EventBusGame.NotifyPlayerStopInteraction(targetRemoteId);
	}


	#endregion

	#region[API函数]

	public static bool IsHoldingMe(IDType targetRemoteId) {
		if (Instance._cachedPlayer == null) return false;
		return Instance._playersGrabbingMe.Contains(targetRemoteId) || Instance._playersHangingMe.Contains(targetRemoteId);
	}

	public void SetPlayerColor(Color32 color) {
		PlayerColor = color;
	}

	#endregion
}

