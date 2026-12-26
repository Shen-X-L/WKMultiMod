using HarmonyLib;
using Steamworks.Data;
using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using Unity.Core;
using UnityEngine;
using WKMPMod.Components;
using WKMPMod.Core;
using WKMPMod.Data;
using WKMPMod.NetWork;
using WKMPMod.RemotePlayers;
using WKMPMod.Team;
using WKMPMod.Util;
using static WKMPMod.Data.MPWriterPool;
using Object = UnityEngine.Object;

namespace WKMPMod.World;

/// <summary>
/// 多人游戏物品同步操作类型 (P2P 协议标签).
/// </summary>
public enum SceneItemSyncAction : byte {
	// 场景物品相关
	Create = 0,        // 创建物品: 场景物品创建(暂时不使用 死亡掉落物品会做成场景物品)
	Remove = 1,        // 移除物品: 场景物品消除
	RemoveChunk = 2,   // 移除物品: 主机发送的物品移除包
	RemoveChunkRequest = 3,    // 请求数据: 在重置场景/切换队伍时想主机申请移除物品网络包
	SceneToDropped = 4, // 所有权广播: 在使用抓钩/合成天下挪动物品时将物品申请所有者
}

public enum DroppedItemSyncAction : byte {
	Create = 0,// 创建物品: 广播在指定位置生成/注册一个掉落物
	PickupRequest = 1,// 拾取申请: 拾取非自己持有物品时, 单播给该物品的所有者申请所有权
	Remove = 2,// 移除物品: 广播全局销毁掉落物 (同时清除世界物体与背包数据)
	PickupReject = 3,// 拾取拒绝: 所有者确认物品已被别人抢先取走, 通知申请者回滚背包
	UpdateTransform = 4,// 更新位置: 所有者更新物品位置
	TransferRequest = 5,// 转移请求: 向所有者请求转移掉落物所有权
	TransferConfirm = 6,// 转移成立: 所有者广播掉落物新所有者
	TransferReject = 7,// 转移拒绝: 所有者向请求者发送转移拒绝
}

public enum ItemType : byte {
	NoneItem = 0,// 单机物品,如果在联机情况下读取,默认场景物品
	SceneItem = 1,// 场景物品,简单的静态物品,无归属权
	DroppedItem = 2,// 丢弃物品,复杂的动态物品,有归属权,有位置更新
}

/// <summary>
/// 场景物品管理器 P2P广播物品层级ID->hashID来确定唯一物品 主机仅记录场景物品消失记录
/// 场景内自带物品
/// 相关网络组件 <see cref="NetworkedItem"/>
/// </summary>
public class SceneItemModule : Singleton<SceneItemModule>, ISyncModule {
	// 快照协议每帧最多发送/注册物品数量, 防止大批量物品导致帧率下降
	private const int TombstonesPerChunk = 20;
	// 被其他玩家拿走过的场景id集合 可能会重复多发
	private HashSet<int> _sceneTombstones = new();
	// 注册到场景缓存
	private Dictionary<int, Item_Object> _sceneItems = new();
	// 主机端数据结构: TeamId 该队伍已销毁的物品 ID 集合
	private Dictionary<string, HashSet<int>> _teamTombstones = new();
	// 主机对每个玩家的发送协程
	private Dictionary<IDType, Coroutine> _sendCoroutines = new();

	#region[ISyncModule接口实现]

	public string ModuleName => "SceneItemSync";

	/// <summary>
	/// 是否开启了物品同步
	/// </summary>
	public bool IsEnabled { get; set; } = true;

	public void OnResetMap() {
		ResetState();
	}

	// 切换地图 清空场景物品拾取记录
	public void OnChangeMap() {
		// 清空所有状态
		_sceneTombstones.Clear();
		_sceneItems.Clear();

		foreach (var tombstone in _teamTombstones.Values) tombstone.Clear();
		_teamTombstones.Clear();

		foreach (var coroutine in _sendCoroutines.Values)
			if (coroutine != null) WorldSyncManager.Instance.StopCoroutine(coroutine);
		_sendCoroutines.Clear();

		ResetState();
	}

	public void OnLeave() {
		OnChangeMap();
	}

	public void OnEnd() => OnLeave();

	public void SyncUpdate(float deltaTime) { }

	#endregion

	#region[API]

	/// <summary>
	/// 对所有记录进行重置, 在游戏地图重置,玩家队伍切换时调用 重新申请销毁物品表
	/// </summary>
	public void ResetState() {
		// 如果是场景切换 删除场景缓存物品记录
		_sceneItems.Clear();
		// 重启后物品消失不同步
		// 注释后 重启也会导致之前物品消失
		_sceneTombstones.Clear();
	}

	/// <summary>
	/// 玩家转移队伍 刷新场景物品记录
	/// </summary>
	public void ChangeTeam() {
		_sceneTombstones.Clear();
		if (!MPSteamworks.IsHost) SendSceneRemoveChunkRequest();
		else if (_teamTombstones.TryGetValue(MPCore.CurrentTeam, out var newTombstones))
			_sceneTombstones = new HashSet<int>(newTombstones);
	}

	/// <summary>
	/// 场景物品被首次加载调用 检测该物品是否被其他同规则玩家拿走过
	/// </summary>
	public void OnSceneItemStarted(Item_Object itemObject) {
		if (itemObject == null || !MPCore.IsReady) return;
		// 黑名单或无法同步
		if (!IsSyncableWorldItem(itemObject) || IsBlacklisted(itemObject.gameObject)) return;
		// 由p2p创建的物品
		if (itemObject.TryGetComponent<NetworkedItem>(out var tempIdentity)
			&& tempIdentity.itemCreateType != ItemType.SceneItem) return;
		// 生成场景序列Hash
		int instanceId = GetSceneInstanceId(itemObject);
		if (instanceId == 0) return;
		// 该场景物品在客机加载前就已经被别人拾取/销毁了
		if (_sceneTombstones.Contains(instanceId)) {
			// 销毁对象并删除记录
			MPMain.LogInfo($"[ItemSync] Suppressing deleted scene item on load: {instanceId}");
			itemObject.gameObject.SetActive(false);
			Object.Destroy(itemObject.gameObject);
			_sceneItems.Remove(instanceId);
			return;
		}
		// 建立 NetworkId (场景物品无归属 OwnerId = default)
		var identity = GetOrCreateIdentity(itemObject.gameObject);
		var networkId = new NetworkObjectId(default, instanceId);
		string prefabKey = itemObject.itemData != null && !string.IsNullOrEmpty(itemObject.itemData.prefabName)
			? itemObject.itemData.prefabName
			: MPUtil.CleanCloneName(itemObject.gameObject.name);
		identity.SetupIdentity(networkId, prefabKey, ItemType.SceneItem);
		// 缓存到 O(1) 检索字典
		_sceneItems[instanceId] = itemObject;
	}

	/// <summary>
	/// 广播物品标签删除
	/// </summary>
	public void NotifyLocalRemove(NetworkedItem identity) {
		if (identity == null || !MPCore.IsReady || identity.itemCreateType != ItemType.SceneItem) return;
		int instanceId = identity.InstanceId;
		if (instanceId == 0) return;
		// 遗忘物品网络ID
		_sceneItems.Remove(instanceId);
		BroadcastSceneRemove(instanceId);
		// 自队伍场景同步
		if (TeamRuleManager.GetRule(MPCore.CurrentTeam, MPCore.CurrentTeam, RuleType.SyncSceneItem))
			ProcessSceneItemRemoval(instanceId);
		// 重置网络ID
		identity.SetupIdentity(default, ItemType.SceneItem);
	}

	/// <summary>
	/// 广播场景物品进行个人所有权获取
	/// </summary>
	public void SceneToDropped(NetworkedItem identity) {
		if (identity == null || !MPCore.IsReady || identity.itemCreateType != ItemType.SceneItem) return;
		int instanceId = identity.InstanceId;
		if (instanceId == 0) return;
		// 遗忘场景物品缓存
		_sceneItems.Remove(instanceId);
		DroppedItemModule.Instance.ConvertFromScene(identity, MPSteamworks.UserSteamId, true);
		BroadcastToDropped(instanceId);
	}

	/// <summary>
	/// 收到其他对等端发来的物品同步包时, 按 action 类型分发给对应处理函数.
	/// 由 MPPacketHandlers.HandleItemStateSync 调用.
	/// </summary>
	[MPPacketHandler(PacketType.SceneItemSync)]
	public static void HandleItemState(IDType senderId, DataReader reader) {
		var module = Instance;
		if (module == null || !module.IsEnabled) return;

		var action = (SceneItemSyncAction)reader.Get<byte>();
		MPMain.LogDebug("SceneItem" + action.ToString());
		try {
			switch (action) {
				case SceneItemSyncAction.Create:
					module.HandleSceneCreate(senderId, reader);
					break;
				case SceneItemSyncAction.Remove:
					module.HandleSceneRemove(senderId, reader);
					break;
				case SceneItemSyncAction.RemoveChunk:
					module.HandleSceneRemoveChunk(reader);
					break;
				case SceneItemSyncAction.RemoveChunkRequest:
					module.HandleSceneRemoveChunkRequest(senderId);
					break;
				case SceneItemSyncAction.SceneToDropped:
					module.HandleSceneToDropped(senderId, reader);
					break;
			}
		} catch (Exception e) {
			MPMain.LogError($"[MP ItemSync] HandleItemState failed for action {action}: {e.Message}");
		}
	}

	#endregion

	#region[场景ID生成]

	/// <summary>
	/// 生成/获取场景物品的稳定唯一 InstanceId.
	/// 格式: sceneItem:{层级路径}
	/// <para>
	/// 主客双方加载同一关卡后对同一 Item_Object 生成相同 ID, 实现精确匹配无需模糊搜索.
	/// </para>
	/// </summary>
	private int GetSceneInstanceId(Item_Object itemObject) {
		if (itemObject == null || itemObject.gameObject == null) return 0;
		if (!itemObject.gameObject.scene.IsValid() || string.IsNullOrEmpty(itemObject.gameObject.scene.name))
			return 0;
		// 尝试获取NetworkedItem 存在时返回自带InstanceId
		if (itemObject.TryGetComponent<NetworkedItem>(out var identity) 
			&& identity.itemCreateType == ItemType.SceneItem && identity.InstanceId != 0)
			return identity.InstanceId;

		string path = MPUtil.BuildFullPath(itemObject.transform);
		return unchecked((int)MPUtil.Hash32("sceneItem:" + path));
	}

	#endregion

	#region[网络数据发送]

	/// <summary>
	/// 发送场景物品被拾取数据
	/// 接收函数: <see cref="HandleSceneRemove"/>
	/// </summary>
	private void BroadcastSceneRemove(int instanceId) {
		if (instanceId == 0) return;

		var writer = GetWriter(MPSteamworks.UserSteamId, MPProtocol.BroadcastId, PacketType.SceneItemSync);
		writer.Put((byte)SceneItemSyncAction.Remove);
		writer.Put(instanceId);

		// 仅广播给物品同步队伍的玩家 和 主机必须的一份
		var playerIds = RPManager.Instance.GetPlayersMatchingRule(RuleType.SyncSceneItem, true);
		foreach (var targetId in playerIds)
			if (targetId != MPSteamworks.Instance.HostSteamId)
				MPSteamworks.Instance.SendToPeer(targetId, writer, SendType.Reliable);

		// 通知主机进行删除记录
		if (!MPSteamworks.IsHost) MPSteamworks.Instance.SendToHost(writer, SendType.Reliable);
		else {
			if (!_teamTombstones.TryGetValue(MPCore.CurrentTeam, out var tombstones)) {
				tombstones = new HashSet<int>();
				_teamTombstones[MPCore.CurrentTeam] = tombstones;
			}
			tombstones.Add(instanceId);
		}
	}

	/// <summary>
	/// 客机向主机请求场景物品销毁表 (NeedRemoveChunk)
	/// 接收函数: <see cref="HandleSceneRemoveChunkRequest"/>
	/// </summary>
	private void SendSceneRemoveChunkRequest() {
		if (MPSteamworks.IsHost) return;

		MPMain.LogInfo("[MP ItemSync] Requesting Scene Tombstone Chunk from Host...");
		var writer = GetWriter(MPSteamworks.UserSteamId, MPSteamworks.Instance.HostSteamId, PacketType.SceneItemSync);
		writer.Put((byte)SceneItemSyncAction.RemoveChunkRequest);

		MPSteamworks.Instance.SendToHost(writer, SendType.Reliable);
	}

	/// <summary>
	/// 协程: 分帧向客户端补发墓碑列表, 防止大批量数据导致帧率卡顿或网络拥塞
	/// 接收函数: <see cref="HandleSceneRemoveChunk"/>
	/// </summary>
	private IEnumerator SendTombstoneChunksCoroutine(IDType clientId, IReadOnlyCollection<int> tombstones) {
		int total = tombstones.Count;
		if (total == 0) yield break;

		using var enumerator = tombstones.GetEnumerator();
		int sentCount = 0;

		while (sentCount < total) {
			int countToSend = Mathf.Min(TombstonesPerChunk, total - sentCount);

			var writer = GetWriter(MPSteamworks.UserSteamId, clientId, PacketType.SceneItemSync);
			writer.Put((byte)SceneItemSyncAction.RemoveChunk);
			writer.Put(countToSend);

			for (int i = 0; i < countToSend; i++)
				if (enumerator.MoveNext()) writer.Put(enumerator.Current);

			MPSteamworks.Instance.SendToPeer(clientId, writer, SendType.Reliable);
			sentCount += countToSend;

			yield return null; // 等待下一帧继续发送
		}

		MPMain.LogInfo($"[MP ItemSync] Finished sending {total} tombstones to client {clientId}");
		_sendCoroutines.Remove(clientId);
	}

	/// <summary>
	/// 发送场景物品被接管权限
	/// 接收函数: <see cref="HandleSceneToDropped"/>
	/// </summary>
	private void BroadcastToDropped(int instanceId) {
		if (instanceId == 0) return;
		var writer = GetWriter(MPSteamworks.UserSteamId, MPProtocol.BroadcastId, PacketType.SceneItemSync);
		writer.Put((byte)SceneItemSyncAction.SceneToDropped);
		writer.Put(instanceId);
		// 广播给其他开启场景物品同步的玩家
		var playerIds = RPManager.Instance.GetPlayersMatchingRule(RuleType.SyncSceneItem, true);
		foreach (var targetId in playerIds) {
			if (targetId != MPSteamworks.Instance.HostSteamId)
				MPSteamworks.Instance.SendToPeer(targetId, writer, SendType.Reliable);
		}
		// 主机额外记录销毁列表
		if (!MPSteamworks.IsHost) {
			MPSteamworks.Instance.SendToHost(writer, SendType.Reliable);
		} else {
			if (!_teamTombstones.TryGetValue(MPCore.CurrentTeam, out var tombstones)) {
				tombstones = new HashSet<int>();
				_teamTombstones[MPCore.CurrentTeam] = tombstones;
			}
			tombstones.Add(instanceId);
		}
	}

	#endregion

	#region[网络数据接收]

	public void HandleSceneCreate(IDType senderId, DataReader reader) {
	}

	/// <summary>
	/// 接收场景物品消失数据, 物品存在则消除, 不存在则记录为待删除
	/// 发送函数: <see cref="BroadcastSceneRemove"/>
	/// </summary>
	public void HandleSceneRemove(IDType senderId, DataReader reader) {
		int instanceId = reader.Get<int>();
		if (instanceId == 0) return;
		// 是主机 记录该玩家所在队伍的销毁项
		if (MPSteamworks.IsHost) {
			var teamName = RPManager.Instance.GetPlayerTeam(senderId);
			if (!_teamTombstones.TryGetValue(teamName, out var tombstones)) {
				tombstones = new HashSet<int>();
				_teamTombstones[teamName] = tombstones;
			}
			tombstones.Add(instanceId);
			// 不在相同队伍 不执行遗忘
			if (!RPManager.Instance.GetPlayerRuleValue(senderId, RuleType.SyncSceneItem)) return;
		}
		// 执行本地销毁与遗忘
		ProcessSceneItemRemoval(instanceId);
	}

	/// <summary>
	/// 接收主机补发的场景物品销毁表 Chunk (SceneRemoveChunk)
	/// 发送函数: <see cref="SendTombstoneChunksCoroutine"/>
	/// </summary>
	public void HandleSceneRemoveChunk(DataReader reader) {
		int count = reader.Get<int>();
		MPMain.LogInfo($"[MP ItemSync] Received Tombstone Chunk with {count} items.");
		for (int i = 0; i < count; i++) {
			int instanceId = reader.Get<int>();
			ProcessSceneItemRemoval(instanceId);
		}
	}

	/// <summary>
	/// 主机收到客机申请销毁表请求 (NeedRemoveChunk)
	/// 发送函数: <see cref="SendSceneRemoveChunkRequest"/>
	/// </summary>
	public void HandleSceneRemoveChunkRequest(IDType senderId) {
		if (!MPCore.CanSync || !MPSteamworks.IsHost || WorldSyncManager.Instance == null) return;
		if (senderId == 0 || senderId == MPSteamworks.UserSteamId) return;
		var teamName = RPManager.Instance.GetPlayerTeam(senderId);
		if (teamName == string.Empty) teamName = MPKeys.DEFAULT_TEAM;
		// 获取所有对 teamA同步过的队伍列表
		var teams = TeamRuleManager.GetTeamsWithRuleTo(teamName, RuleType.SyncSceneItem, true);
		// 停止旧协程
		if (_sendCoroutines.TryGetValue(senderId, out var coroutine) && coroutine != null)
			WorldSyncManager.Instance.StopCoroutine(coroutine);
		HashSet<int> tombstones = new();
		foreach (var activeTeam in teams)
			if (_teamTombstones.TryGetValue(activeTeam, out var teamStones))
				tombstones.UnionWith(teamStones);
		if (tombstones.Count == 0) return;
		// 启动协程分帧发送
		_sendCoroutines[senderId] = WorldSyncManager.Instance.StartCoroutine(SendTombstoneChunksCoroutine(senderId, tombstones));
	}

	/// <summary>
	/// 接收场景物品所有权转移
	/// 发送函数: <see cref="BroadcastToDropped"/>
	/// </summary>
	private void HandleSceneToDropped(IDType senderId, DataReader reader) {
		int instanceId = reader.Get<int>();
		if (instanceId == 0) return;
		// 是主机 记录该玩家所在队伍的销毁项
		if (MPSteamworks.IsHost) {
			var teamName = RPManager.Instance.GetPlayerTeam(senderId);
			if (!_teamTombstones.TryGetValue(teamName, out var tombstones)) {
				tombstones = new HashSet<int>();
				_teamTombstones[teamName] = tombstones;
			}
			tombstones.Add(instanceId);
			// 不在相同队伍 不执行遗忘
			if (!RPManager.Instance.GetPlayerRuleValue(senderId, RuleType.SyncSceneItem)) return;
		}
		// 写入本地墓碑记录
		_sceneTombstones.Add(instanceId);
		// 若场景中已有该实体, 转移所有权
		if (_sceneItems.TryGetValue(instanceId, out var itemObject)) {
			_sceneItems.Remove(instanceId);
			if (itemObject != null && itemObject.TryGetComponent<NetworkedItem>(out var identity))
				DroppedItemModule.Instance.ConvertFromScene(identity, senderId, false);
		}
	}

	#endregion

	#region[工具函数]

	/// <summary>
	/// 处理场景物品销毁的统一核心逻辑 (本地/网络单条/网络 Chunk 均调用此函数)
	/// </summary>
	private void ProcessSceneItemRemoval(int instanceId) {
		if (instanceId == 0) return;

		// 写入本地墓碑记录
		_sceneTombstones.Add(instanceId);

		// 若场景中已有该实体, 进行销毁并移除缓存
		if (_sceneItems.TryGetValue(instanceId, out var itemObject)) {
			MPMain.LogInfo($"[MP ItemSync] Suppressing deleted scene item: {instanceId}");
			if (itemObject != null && itemObject.gameObject != null) {
				itemObject.gameObject.SetActive(false);
				Object.Destroy(itemObject.gameObject);
			}
			_sceneItems.Remove(instanceId);
		}
	}

	/// <summary>获取或添加 NetworkedItem 组件.</summary>
	public static NetworkedItem GetOrCreateIdentity(GameObject gameObject) {
		return gameObject.GetComponent<NetworkedItem>() ?? gameObject.AddComponent<NetworkedItem>();
	}

	#endregion

	#region[黑名单判定]

	private static readonly HashSet<string> _blacklistedPrefabNames = new(StringComparer.OrdinalIgnoreCase) {
		"Item_Flashlight",		// 手电筒
		"Item_Flaregun",		// 信号枪
		"Item_Cryogun",			// 冷冻枪
		"Item_Handgun",			// 手枪
		"Item_Handgun_Debug",	// 手枪
		"Item_10mm_Ammo",		// 手枪子弹
		"Item_EntityScanner",	// 扫描仪
		"Item_Powercell",		// 电池
		"Item_Inoculator",		// 注射器
	};

	private static readonly HashSet<string> _blacklistedItemTags = new(StringComparer.OrdinalIgnoreCase) {
		"artifact",		// 神器
		"disk",			// 磁盘
		"trinket",		// 饰品
		"firearm",		// 枪
		"notsync",		// 不同步
		"cavitykey",	// 钥匙
		"handwheel",	// 转盘
	};

	private static readonly HashSet<string> _blacklistedObjectTagger = new(StringComparer.OrdinalIgnoreCase) {
		"ItemLocked",// 锁定物品
		"Disk"      ,// 磁盘
	};

	/// <summary>检查预制体名称是否在黑名单.</summary>
	public static bool IsBlacklisted(string prefabName) {
		if (string.IsNullOrEmpty(prefabName)) return false;
		return _blacklistedPrefabNames.Contains(MPUtil.CleanCloneName(prefabName));
	}

	/// <summary>检查 Item 数据是否在黑名单 (物品标签).</summary>
	public static bool IsBlacklisted(Item item) {
		if (item == null) return false;
		if (item.itemTags != null)
			foreach (var tag in item.itemTags)
				if (_blacklistedItemTags.Contains(tag)) return true;
		return IsBlacklisted(item.prefabName);
	}

	/// <summary>检查 ObjectTagger 是否在黑名单.</summary>
	public static bool IsBlacklisted(ObjectTagger tagger) {
		if (tagger?.tags == null) return false;

		foreach (var tag in tagger.tags)
			if (_blacklistedObjectTagger.Contains(tag)) return true;

		return false;
	}

	public static bool IsBlacklisted(GameObject go) {
		if (go == null) return false;
		// 检查对象名称
		if (IsBlacklisted(go.name)) return true;
		// 检查数据组件 Item_Object
		if (go.TryGetComponent<Item_Object>(out var itemObj) && IsBlacklisted(itemObj.itemData)) return true;
		// 检查标签组件 ObjectTagger
		if (go.TryGetComponent<ObjectTagger>(out var tagger) && IsBlacklisted(tagger)) return true;
		return false;
	}

	/// <summary>
	/// 判断 Item_Object 是否为有效的可同步世界物品 (场景枚举与快照使用).
	/// <para>
	/// 排除条件: null/已销毁 · 不活跃 · 不在有效场景 · 无 itemData · inBag=true (背包物品)
	/// </para>
	/// </summary>
	private static bool IsSyncableWorldItem(Item_Object itemObject) {
		if (itemObject == null || itemObject.gameObject == null) return false;
		if (!itemObject.gameObject.activeInHierarchy) return false;
		if (string.IsNullOrEmpty(itemObject.gameObject.scene.name)) return false;
		if (itemObject.itemData == null) return false;
		if (itemObject.itemData.inBag) return false;
		return true;
	}

	#endregion
}

/// <summary>
/// 生成物品管理器 P2P广播物品个人ID (OwnerId + InstanceId) 来确定唯一物品
/// 生成者对物品有所有权 其他人需要进行申请
/// 玩家生成物品
/// 相关网络组件 <see cref="NetworkedItem"/>
/// </summary>
public class DroppedItemModule : Singleton<DroppedItemModule>, ISyncModule {
	#region[	字段反射工具]

	public Func<Item, bool> _inHandMethod =
		AccessTools.MethodDelegate<Func<Item, bool>>(AccessTools.Method(typeof(Item), "InHand"));

	#endregion

	#region[	数据储存]

	private readonly Dictionary<NetworkObjectId, NetworkedItem> _p2pItems = new();
	private readonly Dictionary<NetworkObjectId, NetworkedItem> _ownedItems = new();

	#endregion

	#region[	申请冷却]

	private readonly HashSet<NetworkObjectId> _transferRequestWindow = new(); // 窗口内申请记录
	private const float TRANSFER_REQUEST_COOLDOWN = 0.5f; // 所有者转移申请冷却
	private float _transferRequestCooldownTimer; // 运行时冷却期

	#endregion

	#region[	分帧更新控制]

	// 周期性更新间隔 (秒 约10Hz)
	private const float PeriodicUpdateInterval = 0.10f;
	private int _maxScanPerFrame = 50; // 单帧最多扫描/检查的物品数量 (扫描上限)
	private int _maxSyncPerFrame = 10; // 单帧最多打包发送的物品数量 (发送上限)
	private float _timer = 0f;

	// 扫描控制字段
	private bool _isScanning = false;
	private int _scanIndex = 0;

	// 发送控制字段
	private bool _isSweeping = false;
	private int _sweepIndex = 0;

	// 缓存与队列 (复用集合避免 GC)
	private readonly List<NetworkedItem> _sweepQueue = new();
	private readonly List<NetworkedItem> _batchBuffer = new();
	private readonly List<int> _localKeysCache = new(); // 本地已持有物品的 InstanceId 缓存
	private readonly List<int> _pendingRemoveKeys = new(); // 失效本地物品的 InstanceId

	private void ResetSweepState() {
		_timer = 0f;
		_isScanning = false;
		_scanIndex = 0;
		_isSweeping = false;
		_sweepIndex = 0;
		_sweepQueue.Clear();
		_batchBuffer.Clear();
		_localKeysCache.Clear();
		_pendingRemoveKeys.Clear();
	}

	#endregion

	#region[ISyncModule接口实现]

	public string ModuleName => "DroppedItemSync";

	/// <summary>
	/// 是否开启了物品同步
	/// </summary>
	public bool IsEnabled { get; set; } = true;

	public void OnResetMap() {
		_p2pItems.Clear();
		_ownedItems.Clear();

		_transferRequestWindow.Clear();
		_transferRequestCooldownTimer = 0f;

		ResetSweepState();
	}

	public void OnChangeMap() {
		OnResetMap();
	}

	// 没有联机情况 清空状态
	public void OnLeave() {
		OnChangeMap();
	}

	public void OnEnd() => OnLeave();

	#endregion

	#region[分帧同步]

	public void SyncUpdate(float deltaTime) {
		_transferRequestCooldownTimer += deltaTime;
		if (_transferRequestCooldownTimer >= TRANSFER_REQUEST_COOLDOWN) {
			_transferRequestCooldownTimer = 0f;
			_transferRequestWindow.Clear();
		}
		if (!MPCore.CanSync || !IsEnabled) {
			ResetSweepState();
			return;
		}
		// 1. 空闲阶段: 累加定时器, 等待下一个同步周期到来
		if (!_isScanning && !_isSweeping) {
			_timer += deltaTime;
			if (_timer >= PeriodicUpdateInterval) {
				_timer = Mathf.Max(0f, _timer - PeriodicUpdateInterval); // 保留余数保证计时精准
				StartNewScanCycle(); // 触发新一轮扫描
			}
		}
		// 2. 分帧扫描阶段: 每帧最多检查 _maxScanPerFrame 个本地物品
		if (_isScanning) StepScan();
		// 3. 分帧发送阶段: 扫描完成后, 分帧将数据冲刷给客户端
		if (_isSweeping) FlushNextBatch();
	}

	/// <summary>
	/// 开启新一轮同步, 拍照缓存当前所有本地持有物品的 InstanceId
	/// </summary>
	private void StartNewScanCycle() {
		_sweepQueue.Clear();
		_scanIndex = 0;
		_localKeysCache.Clear();
		// 添加到更新扫描列表
		foreach (var key in _ownedItems.Keys) 
			if (key.InstanceId != 0) _localKeysCache.Add(key.InstanceId);
		// 如果当前持有物品存在, 启动分帧扫描
		if (_localKeysCache.Count > 0) _isScanning = true;
	}

	/// <summary>
	/// 扫描并收集所有需要更新位置/状态的本地持有物品
	/// </summary>
	private void StepScan() {
		int scannedThisFrame = 0;
		// 逐个检查, 检查数量达到上限 _maxScanPerFrame 或 遍历完列表 时停下
		while (_scanIndex < _localKeysCache.Count && scannedThisFrame < _maxScanPerFrame) {
			int instanceId = _localKeysCache[_scanIndex];
			_scanIndex++;
			scannedThisFrame++;
			// 构建NetworkObjectId
			if (instanceId == 0) continue;
			var netId = new NetworkObjectId(instanceId);
			// 容错: 防止因其他逻辑提前从字典中删除了 key
			if (!_ownedItems.TryGetValue(netId, out var identity) || identity == null) continue;
			// 二次校验物品有效性与失效判定
			if (identity.gameObject == null || !identity.gameObject.activeInHierarchy || !identity.IsValidSyncItem())
				_pendingRemoveKeys.Add(instanceId);
			// 变化检测 (只要有变动就加入待发送队列)
			else if (identity.HasMeaningfulChange) _sweepQueue.Add(identity);
		}
		// 统一清理本轮检查到的失效本地物品 Key
		if (_pendingRemoveKeys.Count > 0) {
			for (int i = 0; i < _pendingRemoveKeys.Count; i++) {
				int keyInstanceId = _pendingRemoveKeys[i];
				if (keyInstanceId != 0) {
					var netId = new NetworkObjectId(keyInstanceId);
					_ownedItems.Remove(netId);
					_p2pItems.Remove(netId);
				}
			}
			_pendingRemoveKeys.Clear();
		}
		// 检查是否已扫描完全部物品
		if (_scanIndex >= _localKeysCache.Count) {
			_isScanning = false;
			_localKeysCache.Clear(); // 释放缓存引用
			// 扫描完成！如果有需要同步的物品, 进入发送冲刷阶段
			if (_sweepQueue.Count > 0) {
				_isSweeping = true;
				_sweepIndex = 0;
			}
		}
	}

	/// <summary>
	/// 连续分帧打包, 单帧最多打包并发送 _maxSyncPerFrame 个丢弃物品 Transform
	/// </summary>
	private void FlushNextBatch() {
		_batchBuffer.Clear();
		// 截取当前帧能容纳的上限数据
		while (_sweepIndex < _sweepQueue.Count && _batchBuffer.Count < _maxSyncPerFrame) {
			var identity = _sweepQueue[_sweepIndex];
			_sweepIndex++;
			// 跨帧二次有效性校验 (防止在前几帧冲刷期间物品被彻底 Destroy)
			if (identity != null && identity.gameObject != null && identity.gameObject.activeInHierarchy)
				_batchBuffer.Add(identity);
		}
		// 发送 Transform 批量包
		if (_batchBuffer.Count > 0) BroadcastUpdateTransformBatch(_batchBuffer);
		// 如果队列已经全部发完, 关闭冲刷, 等待下一个 PeriodicUpdateInterval 触发
		if (_sweepIndex >= _sweepQueue.Count) {
			_isSweeping = false;
			_sweepQueue.Clear();
		}
	}

	#endregion

	#region[API]

	/// <summary>
	/// 本地玩家丢弃物品时调用 (由 Harmony 补丁 Patch_Inventory_DropItemIntoWorld_ItemSync 在 Postfix 触发).
	/// 检查可同步性后调用 SyncAndBroadcast.
	/// SyncAndBroadcast 内部会判断是否已有 NetworkId (防止重复广播).
	/// </summary>
	public void NotifyLocalDrop(Item item) {
		if (item == null || !MPCore.CanSync) return;
		// 获取物品对象进行黑名单检查
		var itemObject = item.GetDropObject();
		if (!IsSyncableDropItem(itemObject)) return;
		if (IsBlacklisted(itemObject.gameObject)) return;
		// 赋予身份并广播
		SyncAndBroadcast(itemObject);
	}

	public void NotifyLocalDrop(Item_Object itemObject) {
		if (!MPCore.CanSync) return;
		// 获取物品对象进行黑名单检查
		if (!IsSyncableDropItem(itemObject)) return;
		if (IsBlacklisted(itemObject.gameObject)) return;
		// 赋予身份并广播
		SyncAndBroadcast(itemObject);
	}

	/// <summary>
	/// p2p物品拾取API
	/// 所有者: 广播物品被拾取移除
	/// 非所有者: 乐观拾取->发送申请
	///		拒绝: 物品回滚消失
	///		允许: 物品正常保留并更改所有者
	/// </summary>
	public void NotifyLocalRemove(NetworkedItem identity) {
		if (identity == null || !MPCore.IsReady || identity.itemCreateType != ItemType.DroppedItem) return;
		if (identity.NetworkId.InstanceId == 0) return;
		if (identity.IsOwnedByMe) {
			// 我是所有者: 直接广播 Remove 并且仅隐藏物品而不移除
			BroadcastRemove(identity.NetworkId, MPSteamworks.UserSteamId);
			Forget(identity.NetworkId, false);
		} else {
			// 他人所有: 乐观拾取, 向所有者申请所有权
			SendPickupRequest(identity.NetworkId, identity.OwnerId);
		}
	}

	/// <summary>
	/// 脚本/触发器直接在本地生成一个同步的世界掉落物.
	/// 实例化物品后调用 SyncAndBroadcast 使其进入 P2P 网络.
	/// </summary>
	public void SpawnSyncedWorldDrop(string prefabKey, Vector3 position, Quaternion rotation, Vector3 velocity) {
		if (!MPCore.CanSync || string.IsNullOrWhiteSpace(prefabKey)) return;
		var (itemObject, identity) = InstantiateWorldItem(prefabKey, position, rotation);
		if (itemObject == null) return;
		SyncAndBroadcast(itemObject);
	}

	/// <summary>
	/// 为 Item_Object 赋予网络身份并广播创建.
	/// <para>
	/// 若该物体已有 NetworkedItem 组件且 NetworkId 非空 (说明已经在网络中), 直接复用并重新广播.
	/// 若没有 (本地新物品), 添加组件, 分配 ID, 设置 OwnerId = 我, 广播 Create.
	/// <br/>
	/// 适用场景: 玩家丢弃物品, 关卡触发器生成, 临时联网化黑名单道具等.
	/// </para>
	/// </summary>
	/// <returns>NetworkedItem 同步组件, 失败返回 null</returns>
	public NetworkedItem SyncAndBroadcast(Item_Object itemObject) {
		if (itemObject == null || itemObject.gameObject == null) return null;
		// 获取或创建组件
		var identity = GetOrCreateIdentity(itemObject.gameObject);
		string prefabKey = !string.IsNullOrEmpty(identity.prefabKey) ? identity.prefabKey : GetPrefabKey(itemObject);
		// 如果没有同步组件 (或 ID 为空), 当场进行 P2P 注册
		if (identity.InstanceId == 0 || identity.OwnerId == default) {
			int instanceId = itemObject.gameObject.GetInstanceID();
			if (instanceId == 0) instanceId = unchecked((int)MPUtil.Hash32($"{itemObject.gameObject.name}:{Time.frameCount}"));
			var newId = new NetworkObjectId(instanceId);
			identity.SetupIdentity(newId, prefabKey, ItemType.DroppedItem);
			_p2pItems[newId] = identity;
			_ownedItems[newId] = identity;
		} else {
			// 如果它已经有网络 ID, 必须确保它存在于追踪字典中
			if (!_p2pItems.ContainsKey(identity.NetworkId)) {
				var newId = new NetworkObjectId(identity.InstanceId);
				identity.SetupIdentity(newId, prefabKey, ItemType.DroppedItem);
				_p2pItems[newId] = identity;
				_ownedItems[newId] = identity;
			}
		}
		// 广播 Create, 告知网络中所有对等端生成或注册此物体
		BroadcastDropCreate(identity, itemObject, identity.CurrentVelocity);
		return identity;
	}

	/// <summary>
	/// 进行所有权转移申请
	/// </summary>
	public void NotifyLocalTransfer(NetworkedItem identity) {
		if (identity == null || identity.NetworkId.InstanceId == 0) return;
		// 是玩家物品 清除异常的标签并结束
		if (identity.IsOwnedByMe) {
			identity.ItemObject?.itemData?.itemTags?.Remove(MPKeys.OTHER_PLAYER_ITEM);
			return;
		}
		// 目标玩家不存在或已经离开
		if (identity.OwnerId == default || !MPSteamworks.Instance.Members.Any(f => f.Id == identity.OwnerId)) {
			var oldId = identity.NetworkId;
			var newId = new NetworkObjectId(identity.InstanceId);
			// 进行所有权转移广播
			BroadcastTransferConfirm(oldId, identity.OwnerId, MPSteamworks.UserSteamId);
			_p2pItems.Remove(oldId);
			_ownedItems.Remove(oldId);
			// 重设身份
			identity.SetupIdentity(newId, ItemType.DroppedItem);
			_p2pItems[newId] = identity;
			_ownedItems[newId] = identity;
			identity.ItemObject?.itemData?.itemTags?.Remove(MPKeys.OTHER_PLAYER_ITEM);
			return;
		}
		// 向目标所有者发送所有权转移请求
		SendTransferRequest(identity.NetworkId, identity.OwnerId);
	}

	/// <summary>
	/// 从场景物品转移物品为丢弃物品
	/// </summary>
	/// <param name="isOwner">是否是物品所有者</param>
	public void ConvertFromScene(NetworkedItem identity, IDType ownerId, bool isOwner) {
		if (identity == null || identity.InstanceId == 0) return;
		// 重设身份
		var newId = new NetworkObjectId(ownerId, identity.InstanceId);
		identity.SetupIdentity(newId, ItemType.DroppedItem);
		_p2pItems[newId] = identity;
		if (isOwner) _ownedItems[newId] = identity;
	}

	/// <summary>
	/// 收到其他对等端发来的物品同步包时, 按 action 类型分发给对应处理函数.
	/// </summary>
	[MPPacketHandler(PacketType.DroppedItemSync)]
	public static void HandleItemState(IDType senderId, DataReader reader) {
		var module = Instance;
		if (module == null || !module.IsEnabled) return;
		var action = (DroppedItemSyncAction)reader.Get<byte>();
		if (action != DroppedItemSyncAction.UpdateTransform)
			MPMain.LogDebug("DroppedItem" + action.ToString());
		try {
			switch (action) {
				case DroppedItemSyncAction.Create:
					module.HandleDropCreate(senderId, reader);
					break;
				case DroppedItemSyncAction.PickupRequest:
					module.HandlePickupRequest(senderId, reader);
					break;
				case DroppedItemSyncAction.Remove:
					module.HandleRemove(senderId, reader);
					break;
				case DroppedItemSyncAction.PickupReject:
					module.HandlePickupReject(reader);
					break;
				case DroppedItemSyncAction.TransferRequest:
					module.HandleTransferRequest(senderId, reader);
					break;
				case DroppedItemSyncAction.TransferConfirm:
					module.HandleTransferConfirm(reader);
					break;
				case DroppedItemSyncAction.TransferReject:
					module.HandleTransferReject(reader);
					break;
				case DroppedItemSyncAction.UpdateTransform:
					module.HandleUpdateTransform(reader);
					break;
			}
		} catch (Exception e) {
			MPMain.LogError($"[MP ItemSync] HandleItemState failed for action {action}: {e.Message}");
		}
	}

	#endregion

	#region[网络数据发送]

	/// <summary>
	/// 向全网广播创建物品.
	/// 接收函数: <see cref="HandleDropCreate"/>
	/// </summary>
	private void BroadcastDropCreate(NetworkedItem identity, Item_Object itemObject, Vector3 velocity) {
		if (identity == null || itemObject == null || identity.NetworkId.InstanceId == 0) return;

		var writer = GetWriter(MPSteamworks.UserSteamId, MPProtocol.BroadcastId, PacketType.DroppedItemSync);
		writer.Put((byte)DroppedItemSyncAction.Create);
		writer.Put(identity.NetworkId);
		writer.Put(identity.prefabKey);
		writer.Put(itemObject.transform.position);
		writer.Put(itemObject.transform.rotation);
		writer.Put(velocity);
		// 仅广播给物品同步队伍的玩家
		var playerIds = RPManager.Instance.GetPlayersMatchingRule(RuleType.SyncDropItem, true);
		foreach (var targetId in playerIds)
			MPSteamworks.Instance.SendToPeer(targetId, writer, SendType.Reliable);
	}

	/// <summary>
	/// 向物品所有者单播拾取申请.
	/// 接收函数: <see cref="HandlePickupRequest"/>
	/// </summary>
	private void SendPickupRequest(NetworkObjectId networkId, IDType ownerId) {
		if (ownerId == 0) return;
		var writer = GetWriter(MPSteamworks.UserSteamId, ownerId, PacketType.DroppedItemSync);
		writer.Put((byte)DroppedItemSyncAction.PickupRequest);
		writer.Put(networkId);
		MPSteamworks.Instance.SendToPeer(ownerId, writer, SendType.Reliable);
	}

	/// <summary>
	/// 向拾取申请者单播拒绝消息.
	/// 接收函数: <see cref="HandlePickupReject"/>
	/// </summary>
	private void SendPickupReject(NetworkObjectId networkId, IDType targetId) {
		if (targetId == 0) return;
		var writer = GetWriter(MPSteamworks.UserSteamId, targetId, PacketType.DroppedItemSync);
		writer.Put((byte)DroppedItemSyncAction.PickupReject);
		writer.Put(networkId);
		MPSteamworks.Instance.SendToPeer(targetId, writer, SendType.Reliable);
	}

	/// <summary>
	/// 向启用物品同步的玩家广播移除物品.
	/// holderId 标识最终持有物品的一方: 收到此广播时若 holderId == 自身则跳过 ForceCleanup
	/// (因为持有者本地已在发包前完成了清理).
	/// <see cref="HandleRemove"/>
	/// </summary>
	private void BroadcastRemove(NetworkObjectId networkId, IDType holderId) {
		var writer = GetWriter(MPSteamworks.UserSteamId, MPProtocol.BroadcastId, PacketType.DroppedItemSync);
		writer.Put((byte)DroppedItemSyncAction.Remove);
		writer.Put(networkId);
		writer.Put(holderId);
		// 仅广播给物品同步队伍的玩家
		var playerIds = RPManager.Instance.GetPlayersMatchingRule(RuleType.SyncDropItem, true);
		foreach (var targetId in playerIds)
			MPSteamworks.Instance.SendToPeer(targetId, writer, SendType.Reliable);
	}

	/// <summary>
	/// 向物品所有者单播所有权转移请求
	/// 接收函数: <see cref="HandleTransferRequest"/>
	/// </summary>
	private void SendTransferRequest(NetworkObjectId networkId, IDType ownerId) {
		if (ownerId == 0) return;
		if (!_transferRequestWindow.Add(networkId)) return;
		var writer = GetWriter(MPSteamworks.UserSteamId, ownerId, PacketType.DroppedItemSync);
		writer.Put((byte)DroppedItemSyncAction.TransferRequest);
		writer.Put(networkId);
		MPSteamworks.Instance.SendToPeer(ownerId, writer, SendType.Reliable);
	}

	/// <summary>
	/// 广播所有权转移成功
	/// 接收函数: <see cref="HandleTransferConfirm"/>
	/// </summary>
	private void BroadcastTransferConfirm(NetworkObjectId networkId, IDType oldOwnerId, IDType newOwnerId) {
		var writer = GetWriter(MPSteamworks.UserSteamId, MPProtocol.BroadcastId, PacketType.DroppedItemSync);
		writer.Put((byte)DroppedItemSyncAction.TransferConfirm);
		writer.Put(networkId);
		writer.Put(oldOwnerId);
		writer.Put(newOwnerId);

		var playerIds = RPManager.Instance.GetPlayersMatchingRule(RuleType.SyncDropItem, true);
		foreach (var targetId in playerIds)
			MPSteamworks.Instance.SendToPeer(targetId, writer, SendType.Reliable);
	}

	/// <summary>
	/// 向所有权转移申请者单播拒绝
	/// 接收函数: <see cref="HandleTransferReject"/>
	/// </summary>
	private void SendTransferReject(NetworkObjectId networkId, IDType targetId) {
		if (targetId == 0) return;
		var writer = GetWriter(MPSteamworks.UserSteamId, targetId, PacketType.DroppedItemSync);
		writer.Put((byte)DroppedItemSyncAction.TransferReject);
		writer.Put(networkId);
		MPSteamworks.Instance.SendToPeer(targetId, writer, SendType.Reliable);
	}

	/// <summary>
	/// 批量广播更新 Transform 及速度
	/// 接收函数: <see cref="HandleUpdateTransform"/>
	/// </summary>
	private void BroadcastUpdateTransformBatch(List<NetworkedItem> batch) {
		if (batch == null || batch.Count == 0) return;

		var writer = GetWriter(MPSteamworks.UserSteamId, MPProtocol.BroadcastId, PacketType.DroppedItemSync);
		writer.Put((byte)DroppedItemSyncAction.UpdateTransform);
		writer.Put((byte)batch.Count);

		for (int i = 0; i < batch.Count; i++) {
			var identity = batch[i];
			identity.RememberSyncState();

			writer.Put(identity.NetworkId);
			writer.Put(identity.transform.position);
			writer.Put(identity.transform.rotation);
			writer.Put(identity.CurrentVelocity);
		}

		var playerIds = RPManager.Instance.GetPlayersMatchingRule(RuleType.SyncDropItem, true);
		foreach (var targetId in playerIds) 
			MPSteamworks.Instance.SendToPeer(targetId, writer, SendType.Unreliable | SendType.NoNagle);
	}

	#endregion

	#region[网络数据处理]

	/// <summary>
	/// 收到创建消息: 按优先级匹配候选或实例化新物品, 应用初始状态并写入追踪.
	/// 发送函数: <see cref="BroadcastDropCreate"/>
	/// </summary>
	private void HandleDropCreate(IDType senderId, DataReader reader) {
		var networkId = reader.Get<NetworkObjectId>();
		var prefabKey = reader.GetString();
		var position = reader.Get<Vector3>();
		var rotation = reader.Get<Quaternion>();
		var velocity = reader.Get<Vector3>();
		// ID为空或预制体不存在
		if (networkId.InstanceId == 0 || string.IsNullOrEmpty(prefabKey)) return;

		bool isRemote = senderId != MPSteamworks.UserSteamId;
		// 如果已经追踪过此 ID, 直接刷新状态
		if (_p2pItems.TryGetValue(networkId, out var existing) && existing != null) {
			existing.SetupIdentity(networkId, prefabKey, ItemType.DroppedItem);
			existing.ApplyRemoteState(position, rotation, velocity);
			existing.SetRemoteControlled(isRemote);
			return;
		}
		// 是玩家丢弃产生的 p2p 物品, 直接实例化并注册网络身份
		var (itemObject, identity) = InstantiateWorldItem(prefabKey, position, rotation, networkId: networkId, ownerId: senderId);
		// 物品已经销毁或无法实例化, 直接忽略
		if (itemObject == null || identity == null) return;
		// 身份注册
		_p2pItems[networkId] = identity;
		identity.ApplyRemoteState(position, rotation, velocity);
		identity.SetRemoteControlled(isRemote);
	}

	/// <summary>
	/// 收到拾取申请 (PickupRequest): 判断我是否是该物品的所有者并决定批准或拒绝.
	/// <br/>
	/// 批准条件: _items 中有此物品 且 OwnerId == 我.
	///		BroadcastRemove(holderId=申请者): 全网清理 (申请者因 holderId==其自身 自动跳过 ForceCleanup)
	///		本地 Forget
	/// <br/>
	/// 拒绝条件: _items 中无此物品 (已被别人先拿) 或 OwnerId != 我 (所有权信息不一致).
	///		SendPickupReject: 申请者收到后执行 ForceCleanup 回滚背包
	/// <br/>
	/// 包是单播给所有者的, 正常情况下 OwnerId==我 恒成立.
	/// 发送函数: <see cref="SendPickupRequest"/>
	/// </summary>
	private void HandlePickupRequest(IDType requesterId, DataReader reader) {
		var networkId = reader.Get<NetworkObjectId>();
		if (networkId.InstanceId == 0) return;
		// 物品已不在我这里 (已被别人先拿), 拒绝申请
		if (!_p2pItems.TryGetValue(networkId, out var identity) || identity == null) {
			SendPickupReject(networkId, requesterId);
			return;
		}
		// 物品在背包 拒绝申请
		if (identity.IsInLocalInventory(_inHandMethod)) {
			MPMain.LogWarning($"[MP ItemSync] PickupRequest denied: Item {networkId} is already in local inventory.");
			SendPickupReject(networkId, requesterId);
			return;
		}
		// 所有权异常 (不应发生): 拒绝申请
		if (!identity.IsOwnedByMe || !_ownedItems.ContainsKey(networkId)) {
			SendPickupReject(networkId, requesterId);
			return;
		}
		// 批准: 广播 Remove (holderId=申请者) + 本地遗忘
		BroadcastRemove(networkId, requesterId);
		Forget(networkId, true);
	}

	/// <summary>
	/// 收到全局移除消息 (Remove): 执行清理
	/// <br/>
	/// holderId == 我: 我就是发起拾取请求 Remove 特殊对待的那方 (别人的 PickupRequest 批准了 或 自己拾起了自己的物品).
	/// <br/>
	/// holderId != 我: 他人拾起了物品, 执行 ForceCleanupItemPhysicalAndInventory.
	/// 发送函数: <see cref="BroadcastRemove"/>
	/// </summary>
	private void HandleRemove(IDType senderId, DataReader reader) {
		var networkId = reader.Get<NetworkObjectId>();
		var holderId = reader.Get<ulong>();
		// 与目标队伍间没有启用物品同步
		if (!RPManager.Instance.GetPlayerRuleValue(senderId, RuleType.SyncDropItem)|| networkId.InstanceId == 0) return;
		// 己拾起了自己的物品
		if (holderId == MPSteamworks.UserSteamId) {
			// 物品已经在背包里了,跳过清理,但剥夺网络记录
			// 否则下次扔出来时,依然附带旧的 OwnerId,导致别人的拾取申请方向错误
			if (!_p2pItems.TryGetValue(networkId, out var identity) || identity == null) return;
			identity.SetupIdentity(default, ItemType.DroppedItem);
			_p2pItems.Remove(networkId);
			_ownedItems.Remove(networkId);
			return;
		}
		// 进行物品回滚
		ForceCleanupItemPhysicalAndInventory(networkId);
	}

	/// <summary>
	/// 收到拾取拒绝 (PickupReject): 乐观拾取失败, 强制回滚背包中已装入的该物品数据.
	/// 执行背包清理与世界实体清除.
	/// 发送函数: <see cref="SendPickupReject"/>
	/// </summary>
	private void HandlePickupReject(DataReader reader) {
		var networkId = reader.Get<NetworkObjectId>();
		if (networkId.InstanceId == 0) return;
		MPMain.LogWarning($"[MP ItemSync] PickupReject received! Rolling back inventory for {networkId}");
		ForceCleanupItemPhysicalAndInventory(networkId);
	}

	/// <summary>
	/// 收到所有者转移申请 (TransferRequest): 判断我是否是该物品的所有者并决定批准或拒绝.
	/// 发送函数: <see cref="SendTransferRequest"/>
	/// </summary>
	private void HandleTransferRequest(IDType requesterId, DataReader reader) {
		var networkId = reader.Get<NetworkObjectId>();
		if (networkId.InstanceId == 0) return;
		// 物品已不在我这里 (已被别人先拿), 拒绝申请
		if (!_p2pItems.TryGetValue(networkId, out var identity) || identity == null) {
			SendTransferReject(networkId, requesterId);
			return;
		}
		// 物品在背包 拒绝申请
		if (identity.IsInLocalInventory(_inHandMethod)) {
			MPMain.LogWarning($"[MP ItemSync] TransferRequest denied: Item {networkId} is already in local inventory.");
			SendTransferReject(networkId, requesterId);
			return;
		}
		// 所有权异常 (不应发生): 拒绝申请
		if (!identity.IsOwnedByMe || !_ownedItems.ContainsKey(networkId)) {
			SendTransferReject(networkId, requesterId);
			return;
		}
		var oldId = identity.NetworkId;
		var newId = new NetworkObjectId(requesterId, identity.InstanceId);
		// 权限转移 并 添加所有者标记
		_ownedItems.Remove(oldId);
		_p2pItems.Remove(oldId);
		identity.SetupIdentity(newId, ItemType.DroppedItem);
		_p2pItems[newId] = identity;
		identity.SetRemoteControlled(true);
		// 设置物品的远程标签
		var itemData = identity.ItemObject?.itemData;
		if (itemData != null) {
			itemData.itemTags ??= new List<string>();
			if (!itemData.itemTags.Contains(MPKeys.OTHER_PLAYER_ITEM))
				itemData.itemTags.Add(MPKeys.OTHER_PLAYER_ITEM);
		}
		// 广播新所有者
		BroadcastTransferConfirm(oldId, MPSteamworks.UserSteamId, requesterId);
	}

	/// <summary>
	/// 收到所有权转移信息 对该物品进行所有权转移
	/// 发送函数: <see cref="BroadcastTransferConfirm"/>
	/// </summary>
	private void HandleTransferConfirm(DataReader reader) {
		var oldNetworkId = reader.Get<NetworkObjectId>();
		var oldOwnerId = reader.Get<ulong>();
		var newOwnerId = reader.Get<ulong>();
		// 与目标队伍间没有启用物品同步
		if (oldOwnerId != default && !RPManager.Instance.GetPlayerRuleValue(oldOwnerId, RuleType.SyncDropItem)) return;
		// 物品不存在
		if (oldNetworkId.InstanceId == 0 || !_p2pItems.TryGetValue(oldNetworkId, out var identity) || identity == null) return;
		// 重设标志
		var newNetworkId = new NetworkObjectId(newOwnerId, oldNetworkId.InstanceId);
		bool isOwnedByMe = newOwnerId == MPSteamworks.UserSteamId;
		_p2pItems.Remove(oldNetworkId);
		_ownedItems.Remove(oldNetworkId);
		identity.SetupIdentity(newNetworkId, ItemType.DroppedItem);
		_p2pItems[newNetworkId] = identity;
		// 设置物品的远程标签
		var itemData = identity.ItemObject?.itemData;
		// 曾经属于我 && 现在不属于我 添加标签
		if (oldOwnerId == MPSteamworks.UserSteamId && !isOwnedByMe) {
			identity.SetRemoteControlled(true);
			if (itemData != null) {
				itemData.itemTags ??= new List<string>();
				if (!itemData.itemTags.Contains(MPKeys.OTHER_PLAYER_ITEM)) 
					itemData.itemTags.Add(MPKeys.OTHER_PLAYER_ITEM);
			}
		} else if (isOwnedByMe) {
			// 所有权转移到本玩家 去掉标签
			_ownedItems[newNetworkId] = identity;
			identity.SetRemoteControlled(false);
			itemData?.itemTags?.Remove(MPKeys.OTHER_PLAYER_ITEM);
		}
	}

	/// <summary>
	/// 收到所有权转移拒绝 使用悲观转移申请 失败后无操作
	/// 接收函数: <see cref="SendTransferReject"/>
	/// </summary>
	private void HandleTransferReject(DataReader reader) {
		var networkId = reader.Get<NetworkObjectId>();
	}

	/// <summary>
	/// 处理远程广播的批量 UpdateTransform 数据
	/// 发送函数: <see cref="BroadcastUpdateTransformBatch"/>
	/// </summary>
	private void HandleUpdateTransform(DataReader reader) {
		byte count = reader.Get<byte>();
		for (int i = 0; i < count; i++) {
			var networkId = reader.Get<NetworkObjectId>();
			Vector3 pos = reader.Get<Vector3>();
			Quaternion rot = reader.Get<Quaternion>();
			Vector3 vel = reader.Get<Vector3>();

			if (_p2pItems.TryGetValue(networkId, out var identity) && identity != null)
				identity.ApplyRemoteState(pos, rot, vel);
		}
	}

	#endregion

	#region[工具函数]

	/// <summary>
	/// 实例化世界物品并返回其 Item_Object 组件与 NetworkedItem 组件.
	/// <para>
	/// ApplyingRemoteState=true: 阻止 Item_Object.Start() 触发的游戏回调进入同步链路.
	/// 手动调用 InitializeItemData: 立即建立 Item.dropObject 引用, 不等待 Start().
	/// levelRoot 父级: 与游戏本体 Item.Drop() 保持一致.
	/// </para>
	/// </summary>
	private static (Item_Object, NetworkedItem) InstantiateWorldItem(
		string prefabKey, Vector3 position, Quaternion rotation, NetworkObjectId networkId = default, IDType ownerId = 0
	) {
		if (!MPUtil.TryGetItemPrefab(prefabKey, out Item_Object prefab)) return (null, null);
		// 记录 Prefab 原始状态并临时关闭 Prefab
		bool originalActive = prefab.gameObject.activeSelf;
		prefab.gameObject.SetActive(false);
		// 克隆对象
		var itemComponent = Object.Instantiate(prefab, position, rotation);
		// 还原预制体状态
		prefab.gameObject.SetActive(originalActive);
		// 创建失败
		if (itemComponent == null) return (null, null);
		// 完成网络数据的配置
		var identity = GetOrCreateIdentity(itemComponent.gameObject);
		// 存在预设身份,设置
		if (networkId.InstanceId != 0)
			identity.SetupIdentity(networkId, prefabKey, ItemType.DroppedItem);
		// 存在其他所有者 设置标签
		if (ownerId != MPSteamworks.UserSteamId && ownerId != default && itemComponent.itemData != null) {
			itemComponent.itemData.itemTags ??= new List<string>();
			itemComponent.itemData.itemTags.Add(MPKeys.OTHER_PLAYER_ITEM);
		}
		// 获取所在关卡
		var closeLevelRoot = WorldLoader.GetClosestLevelToPosition(position);
		var nowLevelRoot = WorldLoader.GetCurrentLevelFromBounds();
		// 不同关卡时零重力
		if (closeLevelRoot != nowLevelRoot) itemComponent.GetComponent<Rigidbody>()?.useGravity = false;
		if (nowLevelRoot != null) itemComponent.transform.SetParent(closeLevelRoot.GetLevel().GetParentRoot());
		// 绑定数据
		if (itemComponent.itemData != null)
			itemComponent.itemData.InitializeItemData(itemComponent);
		// 正常激活
		itemComponent.gameObject.SetActive(true);
		return (itemComponent, identity);
	}

	/// <summary>
	/// 获取物品的预制体键: 优先 itemData.prefabName, 否则取去 Clone 后缀的 GameObject 名.
	/// </summary>
	private static string GetPrefabKey(Item_Object itemObject) {
		if (itemObject == null) return string.Empty;
		if (itemObject.itemData != null && !string.IsNullOrEmpty(itemObject.itemData.prefabName))
			return itemObject.itemData.prefabName;
		return MPUtil.CleanCloneName(itemObject.gameObject.name);
	}

	/// <summary>获取或添加 NetworkedItem 组件.</summary>
	public static NetworkedItem GetOrCreateIdentity(GameObject gameObject) {
		return gameObject.GetComponent<NetworkedItem>() ?? gameObject.AddComponent<NetworkedItem>();
	}

	#endregion

	#region[网络标签控制]

	/// <summary>
	/// 清除世界 Item_Object 实体 + 清除背包 Item 数据.
	/// <para>
	/// 触发场景:
	/// HandleRemove: 收到全网广播销毁时
	/// HandlePickupReject: 乐观拾取被所有者拒绝, 回滚背包数据
	/// </para>
	/// </summary>
	public void ForceCleanupItemPhysicalAndInventory(NetworkObjectId networkId) {
		if (networkId.InstanceId == 0) return;
		// 物体存在判断
		if (!_p2pItems.TryGetValue(networkId, out var identity) || identity == null) return;
		// 委派给组件自身完成清理
		identity.ForceCleanup();
		// 清除记录
		_p2pItems.Remove(networkId);
		_ownedItems.Remove(networkId);
	}

	/// <summary>
	/// 从追踪中遗忘物品: 隐藏/销毁 GameObject, 从 _p2pItems 与 _ownedItems 移除.
	/// </summary>
	private void Forget(NetworkObjectId networkId, bool needDestroy) {
		if (!_p2pItems.TryGetValue(networkId, out var identity) || identity == null) return;
		if (needDestroy && identity.gameObject != null) {
			identity.gameObject.SetActive(false);
			Object.Destroy(identity.gameObject);
		}
		_p2pItems.Remove(networkId);
		_ownedItems.Remove(networkId);
	}

	#endregion

	#region[黑名单判定]

	private static readonly HashSet<string> _blacklistedPrefabNames = new(StringComparer.OrdinalIgnoreCase) {
		"Denizen_Roach_Woolly",
	};

	private static readonly HashSet<string> _blacklistedItemTags = new(StringComparer.OrdinalIgnoreCase) {
		"notsync", // 不同步
	};

	private static readonly HashSet<string> _blacklistedObjectTagger = new(StringComparer.OrdinalIgnoreCase) {
		"ItemLocked" // 锁定物品
	};

	/// <summary>检查预制体名称是否在黑名单.</summary>
	public static bool IsBlacklisted(string prefabName) {
		if (string.IsNullOrEmpty(prefabName)) return false;
		return _blacklistedPrefabNames.Contains(MPUtil.CleanCloneName(prefabName));
	}

	/// <summary>
	/// 检查 Item 数据是否在黑名单 (物品标签).
	/// </summary>
	public static bool IsBlacklisted(Item item) {
		if (item == null) return false;
		if (item.itemTags != null) foreach (var tag in item.itemTags)
			if (_blacklistedItemTags.Contains(tag)) return true;
		return false;
	}

	/// <summary>
	/// 检查 ObjectTagger 是否在黑名单.
	/// </summary>
	public static bool IsBlacklisted(ObjectTagger tagger) {
		if (tagger?.tags == null) return false;
		foreach (var tag in tagger.tags)
			if (_blacklistedObjectTagger.Contains(tag)) return true;
		return false;
	}

	public static bool IsBlacklisted(GameObject go) {
		if (go == null) return false;
		// 检查对象名称
		if (IsBlacklisted(go.name)) return true;
		// 检查数据组件 Item_Object
		if (go.TryGetComponent<Item_Object>(out var itemObj) && IsBlacklisted(itemObj.itemData)) return true;
		// 检查标签组件 ObjectTagger
		if (go.TryGetComponent<ObjectTagger>(out var tagger) && IsBlacklisted(tagger)) return true;
		return false;
	}

	/// <summary>
	/// 判断丢弃产生的 Item_Object 是否可同步 (NotifyLocalDrop 使用).
	/// <para>
	/// 判定逻辑与 IsSyncableWorldItem 相同, 保留独立入口便于未来分离两类物品的过滤规则.
	/// 注意: 黑名单物品在 IsSyncableWorldItem 中被排除 (场景枚举), 但丢弃路径不经过此函数,
	/// 即黑名单物品可以被丢弃并同步 (这是设计意图: 场景生成不同步, 但丢弃同步).
	/// </para>
	/// </summary>
	private static bool IsSyncableDropItem(Item_Object itemObject) {
		if (itemObject == null || itemObject.gameObject == null) return false;
		if (!itemObject.gameObject.activeInHierarchy) return false;
		if (itemObject.itemData == null) return false;
		if (itemObject.itemData.inBag) return false;
		return true;
	}

	#endregion
}

public static class ItemSyncBridge {
	/// <summary>
	/// 统一的本地拾取/移除处理入口
	/// </summary>
	public static void OnLocalPickup(Item_Object itemObject) {
		if (itemObject == null || !MPCore.IsReady || !itemObject.TryGetComponent<NetworkedItem>(out var identity)) return;
		MPMain.LogInfo($"[MP ItemSync] LocalPickup: {itemObject.name}, ID={identity.NetworkId}, Owner={identity.OwnerId}");
		if (identity.itemCreateType == ItemType.SceneItem) {
			// 场景物品被拾取
			SceneItemModule.Instance.NotifyLocalRemove(identity);
		} else if (identity.itemCreateType == ItemType.DroppedItem) {
			// P2P 掉落物被拾取
			DroppedItemModule.Instance.NotifyLocalRemove(identity);
		} else MPMain.LogError($"未知物品创建方式");
	}

	/// <summary>
	/// 统一的本地丢弃/生成处理入口
	/// </summary>
	public static void OnLocalDrop(Item item) {
		if (item == null || !MPCore.CanSync) return;

		// 任何物品丢弃到世界中, 一律作为 DroppedItem 进行广播
		DroppedItemModule.Instance.NotifyLocalDrop(item);
	}

	/// <summary>
	/// 是否可以执行移动物品操作
	/// </summary>
	public static bool OnLocalMove(Item_Object itemObject) {
		if (itemObject == null || !MPCore.IsReady || !itemObject.TryGetComponent<NetworkedItem>(out var identity)) return true;
		if (identity.itemCreateType == ItemType.SceneItem) {
			// 场景物品被移动 广播所有权转移
			SceneItemModule.Instance.SceneToDropped(identity);
			return true;
		} else if (identity.itemCreateType == ItemType.DroppedItem) {
			// 其他人物品 申请所有权
			if (identity.OwnerId != MPSteamworks.UserSteamId) {
				DroppedItemModule.Instance.NotifyLocalTransfer(identity);
				return false;
			} else return true;
		} else MPMain.LogError($"未知物品创建方式");

		return false;
	}

	public static bool OnLocalRemove(Item_Object itemObject) {
		if (itemObject == null || !MPCore.IsReady || !itemObject.TryGetComponent<NetworkedItem>(out var identity)) return true;
		MPMain.LogInfo($"[MP ItemSync] LocalRemove: {itemObject.name}, ID={identity.NetworkId}, Owner={identity.OwnerId}");
		if (identity.itemCreateType == ItemType.SceneItem) {
			// 场景物品消失 广播物品消失
			SceneItemModule.Instance.NotifyLocalRemove(identity);
			return true;
		} else if (identity.itemCreateType == ItemType.DroppedItem) {
			// 其他人物品 申请所有权
			if (identity.OwnerId != MPSteamworks.UserSteamId) {
				DroppedItemModule.Instance.NotifyLocalTransfer(identity);
				return false;
			} else {
				// 本机物品 执行销毁并广播
				DroppedItemModule.Instance.NotifyLocalRemove(identity);
				return true;
			}
		} else MPMain.LogError($"未知物品创建方式 HasTag:{itemObject.itemData.HasTag(MPKeys.OTHER_PLAYER_ITEM)} ownerId:{identity.OwnerId}");
		return false;
	}

}