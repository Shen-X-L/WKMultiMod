using Steamworks;
using Steamworks.Data;
using System;
using System.Buffers;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using Unity.VisualScripting;
using UnityEngine;
using WKMPMod.Components;
using WKMPMod.Core;
using WKMPMod.Data;
using WKMPMod.NetWork;
using WKMPMod.RemotePlayers;
using WKMPMod.Util;
using static WKMPMod.Data.MPWriterPool;
using static WKMPMod.Util.ReusableCollectionPool;

namespace WKMPMod.World;

#region[优化实体订阅者分组]

/// <summary>
/// 自定义结构体数组包装, 用于作为订阅者分组字典的键
/// </summary>
public readonly struct GroupKey<T> : IEquatable<GroupKey<T>> where T : struct {
	private readonly T[] _array;
	private readonly int _length;
	private readonly int _hashCode;

	public GroupKey(T[] array, int length, int hashCode) {
		_array = array;
		_length = length;
		_hashCode = hashCode;
	}

	public ReadOnlySpan<T> Span => new ReadOnlySpan<T>(_array, 0, _length);

	public bool Equals(GroupKey<T> other) {
		if (_length != other._length) return false;
		for (int i = 0; i < _length; i++)
			if (!EqualityComparer<T>.Default.Equals(_array[i], other._array[i])) return false;
		return true;
	}

	public override bool Equals(object obj) => obj is GroupKey<T> other && Equals(other);
	public override int GetHashCode() => _hashCode;
}

/// <summary>
/// 实体订阅者分组管理器
/// </summary>
public class CollectionGroupingManager<K, V> : IDisposable where K : struct, IEquatable<K>, IComparable<K> {
	// Key是订阅者组合(Struct), Value是拥有该组合的EntityId集合
	private Dictionary<GroupKey<K>, List<V>> _groupedData;
	private readonly List<K[]> _rentedArrays = new();
	private readonly Stack<List<V>> _listPool = new();

	/// <summary>构造函数: 初始化分组字典与容量</summary>
	public CollectionGroupingManager(int capacity = 32) {
		_groupedData = new Dictionary<GroupKey<K>, List<V>>(capacity);
	}

	/// <summary>
	/// 清空所有分组: 回收 List 到对象池、归还租用的数组、清空字典
	/// </summary>
	public void Clear() {
		foreach (var kvp in _groupedData) {
			var set = kvp.Value;
			set.Clear();
			if (_listPool.Count < 1024)
				_listPool.Push(set);
		}
		_groupedData.Clear();

		foreach (var arr in _rentedArrays)
			System.Buffers.ArrayPool<K>.Shared.Return(arr);
		_rentedArrays.Clear();
	}

	/// <summary>
	/// 释放资源: 清空后置空字典与列表池, 之后不可再使用
	/// </summary>
	public void Dispose() {
		Clear();
		_groupedData = null;
		_listPool.Clear();
	}

	/// <summary>
	/// 记录实体订阅组合: 将订阅者集合排序并计算 hash 生成组键, 把实体加入对应分组的列表
	/// </summary>
	public void Record(V entityId, HashSet<K> subscribers) {
		if (subscribers == null || subscribers.Count == 0) return;
		int count = subscribers.Count;
		K[] tempArr = System.Buffers.ArrayPool<K>.Shared.Rent(count);
		subscribers.CopyTo(tempArr, 0);
		Array.Sort(tempArr, 0, count);

		int hash = 17;
		for (int i = 0; i < count; i++) {
			hash = hash * 31 + tempArr[i].GetHashCode();
		}

		_rentedArrays.Add(tempArr);
		var key = new GroupKey<K>(tempArr, count, hash);

		if (!_groupedData.TryGetValue(key, out var entityIds)) {
			entityIds = _listPool.Count > 0 ? _listPool.Pop() : new List<V>();
			_groupedData[key] = entityIds;
		}
		entityIds.Add(entityId);
	}

	#region[迭代器 API]
	public Enumerator GetEnumerator() => new Enumerator(_groupedData.GetEnumerator());

	public struct Enumerator : IEnumerator<KeyValuePair<GroupKey<K>, List<V>>> {
		private Dictionary<GroupKey<K>, List<V>>.Enumerator _inner;

		public Enumerator(Dictionary<GroupKey<K>, List<V>>.Enumerator inner) {
			_inner = inner;
		}

		public KeyValuePair<GroupKey<K>, List<V>> Current => _inner.Current;
		object IEnumerator.Current => Current;
		public bool MoveNext() => _inner.MoveNext();
		public void Reset() => ((IEnumerator)_inner).Reset();
		public void Dispose() => _inner.Dispose();
	}

	#endregion

	public int Count => _groupedData.Count;

	public bool TryGetValue(GroupKey<K> key, out List<V> valueList) {
		return _groupedData.TryGetValue(key, out valueList);
	}
}

#endregion

#region[枚举 - 敌人同步操作类型]

/// <summary>
/// 敌人同步操作类型 (主机权威分配所有权, 实体所有者分发状态)
/// </summary>
public enum EnemySyncAction : byte {
	OwnerRequest = 1,          // 所有权请求: 客机请求主机分配所有权
	OwnerResponse = 2,         // 所有权响应: 主机响应/广播实体所有权
	OwnerAbandon = 3,          // 所有权放弃: 所有者广播放弃所有权
	SubscriptionRequest = 4,   // 订阅请求: 向所有者请求订阅状态
	UnsubscriptionRequest = 5, // 退订阅请求: 向所有者取消订阅
	OwnerTransfer = 6,         // 所有权转移: 转移实体所有权 (新所有者附带订阅者列表)

	Heartbeat = 10,             // 心跳包: 所有者向订阅者发送保活心跳
	StateBatch = 11,           // 状态更新包: 所有者发送变动模块状态
	Damage = 12,               // 伤害请求: 向所有者转发伤害信息
	Kill = 13,                 // 死亡广播: 所有者广播生物死亡
	Create = 14,               // 生物创建: 预留
	CustomFeature = 15,        // 自定义模块同步消息
	CustomFeatureReply = 16,   // 自定义模块失败回复
	InitialStateBatch = 17,    // 初始完整状态包: 所有者向新订阅者发送初始状态

	SnapshotRequest = 20,       // 快照请求: 客机请求主机发送 (生物所有者表 / 生物死亡表)
	SnapshotChunk = 21,         // 快照分片: 主机发送的快照数据
}

#endregion

/// 实体启用, 注册网络实体 ID, 请求接管或订阅
///		-> 接管尝试或订阅, 检查本地所有权记录
///			-> 没有所有者 向主机发送接管请求
///			-> 已有有效所有者 向所有者发送订阅请求

/// 实体禁用, 注销网络实体 ID, 广播放弃或退订阅
///		-> 是所有者 广播放弃所有权
///		-> 不是所有者 向所有者发送退订阅

/// 接管流程 
/// 主机接收接管请求
///		-> 查询是否已经有所有者
///			-> 没有所有者, 发送者为新所有者, 并广播
///			-> 有所有者, 向发送者发送正确所有者
///				-> 客户端收到新所有者, 更新本地所有权记录
///					-> 新所有者其他人 && 存在实体, 向新所有者发送订阅请求
///					-> 新所有者是自己 && 存在实体, 创建订阅并接管实体

/// 放弃流程
/// 非所有者接收放弃广播 / 订阅SteamMemberLeave
///		-> 没有相应实体, 删除对应所有权记录
///		-> 有相应实体 && 是主机, 默认成为新所有者并广播
///		-> 有相应实体 && 非主机, 进行接管尝试或订阅

/// 订阅流程
/// 接收订阅
///		-> 是所有者, 加入订阅表, (可以向订阅者立刻发送一份数据)
///		-> 有其他所有者, 忽略(可以换成发送所有者并向主机确认)
///		-> 无所有者, 进行缓存记录

/// <summary>
/// 敌人/生物同步管理器:
/// - 使用路径 Hash32 作为场景共识 ID (存于 NetworkObjectId.InstanceId)
/// - _entityOwners 只保存当前生效的所有者 (Key = 路径 Hash32, Value = 所有者 ID)
/// - 实体启用时绑定身份并尝试订阅/接管; 禁用或死亡时注销并放弃所有权/退订阅
/// 相关网络组件 <see cref="NetworkedGameEntity"/>
/// </summary>
public class EnemySyncModule : Singleton<EnemySyncModule>, ISyncModule {

	#region[ISyncModule接口实现]

	public string ModuleName => "EnemySync";

	public bool IsEnabled { get; set; }

	public void OnResetMap() {
		ResetState();
	}

	public void OnChangeMap() {
		_diedEntities.Clear();
		if (WorldSyncManager.Instance != null)
			foreach (var coroutine in _snapshotSyncRoutines.Values)
				if (coroutine != null) WorldSyncManager.Instance.StopCoroutine(coroutine);
		_snapshotSyncRoutines.Clear();
		ResetState();
	}

	public void OnLeave() => OnChangeMap();

	public void OnEnd() => OnLeave();

	#endregion

	#region[字段和属性]

	#region[	新玩家记录同步]

	// 稳定层级路径 Hash32 -> 死亡方式 (跨关卡/跨客户端匹配场景预置实体)
	private readonly Dictionary<int, string> _diedEntities = new();

	// 稳定层级路径 Hash32 -> 实体当前生效所有者 (仅存当前生效所有者, 用于快照同步)
	private readonly Dictionary<int, IDType> _entityOwners = new();

	// 快照发送协程 (Key = 客户端 ID)
	private readonly Dictionary<IDType, Coroutine> _snapshotSyncRoutines = new();
	private const int ChunkItemsPerFrame = 20;

	#endregion

	#region[	同步时数据]

	// 当前本机拥有所有权的实体订阅者列表 (Key = 路径 Hash32, Value = 订阅者 ID 集合)
	private readonly Dictionary<int, HashSet<IDType>> _entitySubscribers = new();

	// 所有已注册的敌人字典 (Key = 路径 Hash32, Value = NetworkedGameEntity)
	public readonly Dictionary<int, NetworkedGameEntity> enemies = new();

	// 按 Unity GameObject.GetInstanceID() 索引的字典
	private readonly Dictionary<int, NetworkedGameEntity> _byInstanceId = new();

	// 还在申请/确认所有权时的待处理订阅 (Key = 路径 Hash32, Value = 请求订阅的玩家 ID 列表)
	private readonly Dictionary<int, List<IDType>> _pendingSubscriptions = new();

	public bool ApplyingRemoteState { get; private set; }

	#endregion

	#region[	分帧更新控制]

	private float _syncInterval = 0.20f;
	private int _maxScanPerFrame = 50;
	private int _maxSyncPerFrame = 20;
	private float _timer = 0f;
	private bool _isScanning = false;	// 状态机状态
	private int _scanIndex = 0;			// 上一次处理索引
	private bool _isSweeping = false;	// 状态机状态
	private int _groupIndex = 0;		// 上一次处理索引
	private int _entityIndexWithinGroup = 0;

	private float _heartbeatInterval = 0.8f;
	private float _heartbeatTimer = 0f;

	private readonly List<NetworkedGameEntity> _batchBuffer;
	private readonly List<int> _localKeysCache = new();
	private readonly List<NetworkedGameEntity> _pendingAbandonList = new();
	private readonly CollectionGroupingManager<IDType, NetworkedGameEntity> _groupManager = new();
	private readonly List<GroupKey<IDType>> _activeGroupKeys = new();
	private readonly List<(GameEntity entity, string diedType)> _pendingKills = new();

	private void ResetSweepState() {
		_timer = 0f;
		_isScanning = false;
		_scanIndex = 0;
		_isSweeping = false;
		_groupIndex = 0;
		_entityIndexWithinGroup = 0;
		_batchBuffer.Clear();
		_localKeysCache.Clear();
		_pendingAbandonList.Clear();
		_groupManager.Clear();
		_activeGroupKeys.Clear();
		_pendingKills.Clear();
	}

	#endregion

	#region[	高频率短激活关闭合并消除]

	private readonly Dictionary<NetworkedGameEntity, bool> _pendingEntityChanges = new();
	private byte _cleanupCountdown;

	#endregion

	#endregion

	#region[生命周期函数]

	private EnemySyncModule() {
		IsEnabled = MPConfig.EnemySync;
		float freq = MPConfig.EnemySendFrequency > 0 ? MPConfig.EnemySendFrequency : 5f;
		_syncInterval = Mathf.Max(0.016f, 1f / freq);
		_maxSyncPerFrame = MPConfig.MaxEnemySendCount;
		_batchBuffer = new(_maxSyncPerFrame);
		// 订阅玩家离开事件
		EventBusNet.OnLobbyMemberLeave += HandleOwnerLeave;
	}

	public void ResetState() {
		ResetSweepState();
		enemies.Clear();
		_entitySubscribers.Clear();
		_pendingSubscriptions.Clear();
		_entityOwners.Clear();
		_byInstanceId.Clear();
		_pendingEntityChanges.Clear();
		ApplyingRemoteState = false;
		// 广播所有权放弃
		BroadcastOwnerAbandon(Array.Empty<int>(), abandonAll: true);
	}

	#endregion

	#region[Hook 事件接入 接口]

	/// <summary>
	/// 实体启用时的增量回调: 绑定身份并进入待合并的启用队列
	/// </summary>
	public void OnEntityEnabled(GameEntity entity) {
		if (entity == null || !MPCore.IsReady || !IsEnabled) return;
		if (!IsSyncableEnemy(entity)) return;
		// 主机与客机均在实体启用时直接建立身份绑定
		var identity = EnsureIdentity(entity);
		if (identity != null && identity.NetworkId.InstanceId != 0)
			TogglePendingEntityChange(identity, true);
	}

	/// <summary>
	/// 实体禁用/销毁时的增量回调: 注销本地记录并进入待合并的禁用队列
	/// </summary>
	public void OnEntityDisabled(GameEntity entity) {
		if (entity == null || !MPCore.IsReady || !IsEnabled) return;
		int unityInstanceId = entity.gameObject.GetInstanceID();
		if (_byInstanceId.TryGetValue(unityInstanceId, out var identity)) {
			RemoveEnemyRecord(identity);
			TogglePendingEntityChange(identity, false);
		}
	}

	/// <summary>
	/// 生物死亡回调: 所有者记录死亡方式并广播, 随后清理记录与所有权/订阅
	/// </summary>
	public void OnEntityKill(GameEntity entity, string type) {
		if (entity == null) return;

		int unityInstanceId = entity.gameObject.GetInstanceID();
		if (_byInstanceId.TryGetValue(unityInstanceId, out var identity) && identity != null) {
			int sceneId = identity.NetworkId.InstanceId;
			if (sceneId != 0 && identity.IsOwnedByMe && !_diedEntities.ContainsKey(sceneId)) {
				_diedEntities[sceneId] = type;
				BroadcastKill(identity, type);
			}
			RemoveEnemyRecord(identity);
			AbandonOwnerOrUnsubscribe(identity);
		}
	}

	/// <summary>
	/// 缓存生物激活-关闭, 并合并消除快速的激活-关闭对
	/// </summary>
	private void TogglePendingEntityChange(NetworkedGameEntity identity, bool isEnable) {
		if (identity == null || identity.NetworkId.InstanceId == 0) return;
		if (_pendingEntityChanges.TryGetValue(identity, out var pendingState)) {
			if (pendingState == isEnable) return;
			_pendingEntityChanges.Remove(identity);
			return;
		}
		_pendingEntityChanges.Add(identity, isEnable);
	}

	#endregion

	#region[API]

	/// <summary>
	/// 处理接收到的敌人同步数据包: 根据操作类型分发到对应处理方法.
	/// </summary>
	[MPPacketHandler(PacketType.EnemySync)]
	public static void HandleEnemyState(IDType senderId, DataReader reader) {
		var module = Instance;
		if (module == null || !module.IsEnabled) return;

		var action = (EnemySyncAction)reader.Get<byte>();
		if (action != EnemySyncAction.StateBatch 
			&& action != EnemySyncAction.Heartbeat) MPMain.LogDebug(action.ToString());
		try {
			switch (action) {
				case EnemySyncAction.OwnerRequest:
					module.HandleOwnerRequest(senderId, reader);
					break;
				case EnemySyncAction.OwnerResponse:
					module.HandleOwnerResponse(reader);
					break;
				case EnemySyncAction.OwnerAbandon:
					module.HandleOwnerAbandon(senderId, reader);
					break;
				case EnemySyncAction.SubscriptionRequest:
					module.HandleSubscriptionRequest(senderId, reader);
					break;
				case EnemySyncAction.UnsubscriptionRequest:
					module.HandleUnsubscriptionRequest(senderId, reader);
					break;
				case EnemySyncAction.StateBatch:
					module.HandleState(senderId, reader);
					break;
				case EnemySyncAction.Damage:
					module.HandleDamage(senderId, reader);
					break;
				case EnemySyncAction.Kill:
					module.HandleKill(reader);
					break;
				case EnemySyncAction.SnapshotRequest:
					module.HandleSnapshotRequest(senderId);
					break;
				case EnemySyncAction.SnapshotChunk:
					module.HandleSnapshotChunk(reader);
					break;
				case EnemySyncAction.CustomFeature:
					module.HandleCustomFeature(senderId, reader);
					break;
				case EnemySyncAction.CustomFeatureReply:
					module.HandleCustomFeatureReply(senderId, reader);
					break;
				case EnemySyncAction.InitialStateBatch:
					module.HandleInitialStateBatch(senderId, reader);
					break;
				case EnemySyncAction.Heartbeat:
					module.HandleHeartbeat(reader);
					break;
				case EnemySyncAction.OwnerTransfer:
					module.HandleOwnerTransfer(senderId, reader);
					break;
				default:
					MPMain.LogWarning($"[MP EnemySync] Unknown action: {action}");
					break;
			}
		} catch (Exception ex) {
			MPMain.LogError($"[MP EnemySync] Failed to apply {action}: {ex.Message}");
		}
	}

	/// <summary>
	/// 查询实体订阅者
	/// <param name="instanceId">全局通过场景id hash生成的InstanceId</param>
	/// <param name="subscribers">只读订阅者列表</param>
	/// </summary>
	public static bool TryGetSubscribers(int instanceId, out IReadOnlyList<IDType> subscribers) {
		if (!Instance._entitySubscribers.TryGetValue(instanceId, out var subscribersSet)) {
			subscribers = null;
			return false;
		}
		subscribers = subscribersSet.ToArray();
		return true;
	}

	/// <summary>
	/// 
	/// </summary>
	/// <param name="unityInstanceId">gameObject.GetInstanceID()的单机InstanceID</param>
	/// <param name="entity">对应的网络组件</param>
	public static bool TryGetNetworked(int unityInstanceId, out NetworkedGameEntity entity) {
		if (!Instance._byInstanceId.TryGetValue(unityInstanceId, out entity) || entity == null) return false;
		return true;
	}

	#endregion

	#region[分帧同步]

	// 对真正的非短激活/关闭对象进行所有权操作
	public void ReadyUpdate(float deltaTime) {
		if (_pendingEntityChanges.Count == 0) {
			_cleanupCountdown = 5;
			return;
		}
		if (_cleanupCountdown > 0) {
			--_cleanupCountdown;
			return;
		}
		// 重设计数
		_cleanupCountdown = 5;
		FlushEntityChanges();
	}

	public void SyncUpdate(float deltaTime) {
		if (!MPCore.CanSync || !IsEnabled) {
			ResetSweepState();
			return;
		}

		if (_pendingKills.Count > 0) {
			foreach (var (entity, type) in _pendingKills)
				if (entity != null && !entity.dead) entity.Kill(type);
			_pendingKills.Clear();
		}
		// 1. 空闲阶段: 累加定时器, 等待下一个同步周期到来
		if (!_isScanning && !_isSweeping) {
			_timer += deltaTime;
			if (_timer >= _syncInterval) {
				_timer = Mathf.Max(0f, _timer - _syncInterval);
				StartNewScanCycle();
			}
		}
		// 2. 分帧扫描阶段: 每帧最多检查 _maxScanPerFrame 个敌人
		if (_isScanning) StepScan();
		// 进行可能的残留对象清理
		FlushAbandonBuffer();
		// 3. 分帧发送阶段: 扫描完成后, 分帧将数据冲刷给客户端
		if (_isSweeping) FlushNextBatch();
		// 4. 心跳保活阶段: 按周期分帧向订阅者发送静止/无脏更新实体的心跳
		TickHeartbeat(deltaTime);
	}

	private void StartNewScanCycle() {
		_scanIndex = 0;
		_localKeysCache.Clear();
		_groupManager.Clear();

		foreach (var kvp in _entitySubscribers)
			if (kvp.Value != null && kvp.Value.Count > 0) _localKeysCache.Add(kvp.Key);
		if (_localKeysCache.Count > 0) _isScanning = true;
	}

	/// <summary>
	/// 开启新一轮同步, 扫描并收集所有需要同步的敌人
	/// </summary>
	private void StepScan() {
		int scannedThisFrame = 0;

		while (_scanIndex < _localKeysCache.Count && scannedThisFrame < _maxScanPerFrame) {
			int sceneId = _localKeysCache[_scanIndex];
			_scanIndex++;
			scannedThisFrame++;

			if (!enemies.TryGetValue(sceneId, out var identity)) continue;
			if (identity == null) {
				enemies.Remove(sceneId);
				continue;
			}

			if (identity.IsRemoved()) {
				RemoveEnemyRecord(identity);
				_pendingAbandonList.Add(identity);
			} else if (identity.HasMeaningfulChange && _entitySubscribers.TryGetValue(sceneId, out var subs)) {
				_groupManager.Record(identity, subs);
			}
		}

		if (_scanIndex >= _localKeysCache.Count) {
			_isScanning = false;
			_localKeysCache.Clear();

			_activeGroupKeys.Clear();
			foreach (var kvp in _groupManager)
				if (kvp.Value != null && kvp.Value.Count > 0) _activeGroupKeys.Add(kvp.Key);

			if (_activeGroupKeys.Count > 0) {
				_isSweeping = true;
				_groupIndex = 0;
				_entityIndexWithinGroup = 0;
			}
		}
	}

	/// <summary>
	/// 失效对象清理
	/// </summary>
	private void FlushAbandonBuffer() {
		if (_pendingAbandonList.Count > 0) {
			AbandonOwnerOrUnsubscribe(_pendingAbandonList);
		}
		_pendingAbandonList.Clear();
	}

	/// <summary>
	/// 通过请求已启用实体的所有权或订阅并放弃来处理待处理的实体更改
	/// </summary>
	private void FlushEntityChanges() {
		if (_pendingEntityChanges.Count == 0) return;
		var enabledList = new List<NetworkedGameEntity>();
		var disabledList = new List<NetworkedGameEntity>();
		foreach (var (identity, isEnable) in _pendingEntityChanges) {
			if (identity == null) continue;
			if (isEnable) enabledList.Add(identity);
			else disabledList.Add(identity);
		}
		_pendingEntityChanges.Clear();
		if (enabledList.Count > 0) RequestOwnerOrSubscription(enabledList);
		if (disabledList.Count > 0) AbandonOwnerOrUnsubscribe(disabledList);
	}

	/// <summary>
	/// 连续分帧打包 单帧最多打包并发送 _maxSyncPerFrame 个敌人
	/// </summary>
	private void FlushNextBatch() {
		_batchBuffer.Clear();
		int remainingQuota = _maxSyncPerFrame;
		bool hasSentDataThisFrame = false;

		while (_groupIndex < _activeGroupKeys.Count) {
			var currentGroupKey = _activeGroupKeys[_groupIndex];
			if (!_groupManager.TryGetValue(currentGroupKey, out var entityList) || entityList == null || entityList.Count == 0) {
				_groupIndex++;
				_entityIndexWithinGroup = 0;
				continue;
			}
			// 计算当前组中还剩下多少个未发送的实体
			int remainingInGroup = entityList.Count - _entityIndexWithinGroup;
			// 剩余配额足够装下当前组的所有剩余实体 -> 整组发送
			if (remainingQuota >= remainingInGroup) {
				// 收集组内未发送的实体到 _batchBuffer
				for (int i = _entityIndexWithinGroup; i < entityList.Count; i++) {
					var identity = entityList[i];
					if (identity != null && identity.gameObject != null && identity.gameObject.activeInHierarchy)
						_batchBuffer.Add(identity);
				}
				// 发送当前整组数据
				if (_batchBuffer.Count > 0) {
					BroadcastStateBatch(currentGroupKey, _batchBuffer);
					hasSentDataThisFrame = true;
				}
				// 扣减当前帧剩余配额, 并推进到下一个组
				remainingQuota -= remainingInGroup;
				_groupIndex++;
				_entityIndexWithinGroup = 0;
				_batchBuffer.Clear();
			} else if (hasSentDataThisFrame) {
				// 配额不够, 且本帧已经发送过数据 -> 放弃凑包, 剩余数据留到下一帧发送
				break;
				// 配额不够, 且本帧尚未发送过数据 -> 单组自身超出了 _maxSyncPerFrame, 强行分帧截取
			} else {
				int targetIndex = _entityIndexWithinGroup + remainingQuota;
				for (int i = _entityIndexWithinGroup; i < targetIndex; i++) {
					var identity = entityList[i];
					if (identity != null && identity.gameObject != null && identity.gameObject.activeInHierarchy)
						_batchBuffer.Add(identity);
				}
				if (_batchBuffer.Count > 0) BroadcastStateBatch(currentGroupKey, _batchBuffer);
				// 游标停留在当前组的未发送位置, 下一帧继续发送当前组
				_entityIndexWithinGroup = targetIndex;
				_batchBuffer.Clear();
				// 本帧配额用尽, 直接退出循环
				break;
			}
		}

		if (_groupIndex >= _activeGroupKeys.Count) {
			_isSweeping = false;
			_activeGroupKeys.Clear();
			_groupManager.Clear();
			_groupIndex = 0;
			_entityIndexWithinGroup = 0;
		}
	}

	/// <summary>
	/// 轮询心跳计时器并触发心跳发送
	/// </summary>
	private void TickHeartbeat(float deltaTime) {
		if (_entitySubscribers.Count == 0) return;

		_heartbeatTimer += deltaTime;
		if (_heartbeatTimer < _heartbeatInterval) return;
		_heartbeatTimer = 0f;

		using var groupManager = new CollectionGroupingManager<IDType, int>();
		foreach (var (sceneId, subs) in _entitySubscribers) {
			if (subs == null || subs.Count == 0) continue;
			if (!enemies.TryGetValue(sceneId, out var identity)
				|| identity == null || !identity.IsOwnedByMe || identity.IsRemoved()) continue;

			groupManager.Record(sceneId, subs);
		}

		foreach (var kvp in groupManager) 
			if (kvp.Value != null && kvp.Value.Count > 0) 
				BroadcastHeartbeatBatch(kvp.Key.Span, kvp.Value);
	}
	/// <summary>
	/// 分帧向客户端补发快照 (生物死亡表 生物所有者表)
	/// 接收函数: <see cref="HandleSnapshotChunk"/>
	/// </summary>
	private IEnumerator SendSnapshotRoutine(IDType clientId) {
		var ownerList = new List<KeyValuePair<int, IDType>>(_entityOwners);
		int ownerTotal = ownerList.Count;
		int ownerIndex = 0;

		while (ownerIndex < ownerTotal) {
			int countToSend = Mathf.Min(ChunkItemsPerFrame, ownerTotal - ownerIndex);
			var writer = GetWriter(MPSteamworks.UserSteamId, clientId, PacketType.EnemySync);

			writer.Put((byte)EnemySyncAction.SnapshotChunk);
			writer.Put((byte)0); // 标记类型: 0 = 发送生效所有者映射 (sceneId -> ownerId)
			writer.Put(countToSend);

			for (int i = 0; i < countToSend; i++) {
				var item = ownerList[ownerIndex + i];
				writer.Put(item.Key);
				writer.Put(item.Value);
			}

			MPSteamworks.Instance.SendToPeer(clientId, writer, SendType.Reliable);
			ownerIndex += countToSend;
			yield return null;
		}

		var diedList = new List<KeyValuePair<int, string>>(_diedEntities);
		int diedTotal = diedList.Count;
		int diedIndex = 0;

		while (diedIndex < diedTotal) {
			int countToSend = Mathf.Min(ChunkItemsPerFrame, diedTotal - diedIndex);
			var writer = GetWriter(MPSteamworks.UserSteamId, clientId, PacketType.EnemySync);

			writer.Put((byte)EnemySyncAction.SnapshotChunk);
			writer.Put((byte)1); // 标记类型: 1 = 发送死亡记录 (sceneId -> diedType)
			writer.Put(countToSend);

			for (int i = 0; i < countToSend; i++) {
				var item = diedList[diedIndex + i];
				writer.Put(item.Key);
				writer.Put(item.Value ?? string.Empty);
			}

			MPSteamworks.Instance.SendToPeer(clientId, writer, SendType.Reliable);
			diedIndex += countToSend;
			yield return null;
		}

		_snapshotSyncRoutines.Remove(clientId);
	}

	#endregion

	#region[扫描与生物网络身份]

	private NetworkedGameEntity EnsureIdentity(GameEntity entity) {
		var syncRoot = entity.transform;
		if (syncRoot == null) return null;

		int unityInstanceId = entity.gameObject.GetInstanceID();
		if (_byInstanceId.TryGetValue(unityInstanceId, out var existing) && existing != null) {
			existing.InitializeFeatures();
			return existing;
		}

		var identity = syncRoot.GetComponent<NetworkedGameEntity>() ?? syncRoot.AddComponent<NetworkedGameEntity>();
		identity.InitializeFeatures();

		int sceneId = BuildSceneId(syncRoot);
		// 存在重复ID生物 线性偏移hash
		while (enemies.ContainsKey(sceneId)) sceneId++;
		// 设置当前所有者
		IDType ownerId = _entityOwners.GetValueOrDefault(sceneId, (IDType)0);
		identity.SetNetworkId(new NetworkObjectId(ownerId, sceneId));

		if (_diedEntities.TryGetValue(sceneId, out var diedType)) {
			entity.health = 0f;
			// 这里在 OnEnable 中, 生物的 Start 还没执行 (clipHandler 等未初始化), 立即 Kill 会在
			// 重写的 Kill 中抛 NullReferenceException (如 DEN_Gasbag / DEN_Barnacle), 死亡没有执行完, 生物留在场上.
			// 推迟到下一帧 (Start 之后) 再杀.
			// TODO: 也许以后可以用postfix Start后击杀.
			_pendingKills.Add((entity, string.IsNullOrEmpty(diedType) ? "diedSync" : diedType));
			return identity;
		}

		enemies[sceneId] = identity;
		_byInstanceId[unityInstanceId] = identity;
		return identity;
	}

	/// <summary>
	/// 从本地所有字典中注销并移除敌人记录.
	/// </summary>
	private void RemoveEnemyRecord(NetworkedGameEntity identity) {
		if (identity == null) return;
		int sceneId = identity.NetworkId.InstanceId;
		if (sceneId != 0) enemies.Remove(sceneId);
		if (identity.gameObject != null)
			_byInstanceId.Remove(identity.gameObject.GetInstanceID());
	}

	/// <summary>
	/// 构建稳定的 Hash NetworkId: "{层级路径}".
	/// 战役模式使用 BuildNamePath(不会出现重复关卡,不需要排序)
	/// 其他模式使用 BuildFullPath(可能出现重复关卡,需要对象间排序)
	/// </summary>
	private int BuildSceneId(Transform transform) {
		string path = MPGameModeManager.IsCampaignMode
			? MPUtil.BuildNamePath(transform)
			: MPUtil.BuildFullPath(transform);
		int hash = unchecked((int)MPUtil.Hash32(path));
		return hash == 0 ? 1 : hash;
	}

	#endregion

	#region[所有权管理]

	/// <summary>
	/// 设置实体新所有权
	/// </summary>
	/// <returns>
	/// 所有者 ID 无效 || 实体网络 ID 无效 || 本机成为所有者但实体 ID 无效,则返回 false<br/>
	/// 其他情况下返回 true
	/// </returns>
	private bool SetEntityOwner(int sceneId, IDType newOwnerId) {
		if (sceneId == 0 || newOwnerId == 0) return false;
		// 是否为所有者
		bool isLocalOwner = newOwnerId == MPSteamworks.UserSteamId;
		_entityOwners[sceneId] = newOwnerId;
		// 没有对应实体 是所有者 返回错误并要求调用函数放弃所有权
		if (!enemies.TryGetValue(sceneId, out var identity) || identity == null) {
			return !isLocalOwner;
		}

		identity.SetOwner(newOwnerId);

		if (isLocalOwner) {
			// 本机成为所有者, 确保订阅者列表存在
			if (!_entitySubscribers.TryGetValue(sceneId, out var subscribers)) {
				subscribers = new HashSet<IDType>();
				_entitySubscribers[sceneId] = subscribers;
			}
			if (_pendingSubscriptions.TryGetValue(sceneId, out var pendingSet)) {
				subscribers.AddRange(pendingSet);
				_pendingSubscriptions.Remove(sceneId);
				BroadcastInitialStateBatch(pendingSet, new List<NetworkedGameEntity> { identity });
			}
		} else {
			// 本机不再是所有者, 清除本机维护的订阅者列表
			_entitySubscribers.Remove(sceneId);
		}
		return true;
	}

	/// <summary>
	/// 其他客机接收实体所有者放弃所有权信息
	/// </summary>
	public void ClearEntityOwner(IReadOnlyList<int> sceneIds) {
		if (sceneIds == null || sceneIds.Count == 0) return;
		// 重新申请/订阅实体
		var identities = RentList<NetworkedGameEntity>(sceneIds.Count);
		foreach (int sceneId in sceneIds) {
			_entityOwners.Remove(sceneId);
			if (enemies.TryGetValue(sceneId, out var identity) && identity != null) {
				identity.SetOwner(0);
				identities.Add(identity);
			}
		}

		if (identities.Count > 0) RequestOwnerOrSubscription(identities);
		ReturnList(identities);
	}

	/// <summary>
	/// 所有者放弃实体所有权
	/// </summary>
	public void AbandonOwnership(IReadOnlyList<NetworkedGameEntity> identities) {
		if (identities == null) return;

		var abandonedIds = RentList<int>();
		foreach (var identity in identities) {
			if (identity != null && identity.IsOwnedByMe) {
				int sceneId = identity.NetworkId.InstanceId;
				if (sceneId == 0) continue;
				abandonedIds.Add(sceneId);
				_entityOwners.Remove(sceneId);
				_entitySubscribers.Remove(sceneId);
				_pendingSubscriptions.Remove(sceneId);
				identity.SetOwner(0);
			}
		}

		if (abandonedIds.Count > 0) BroadcastOwnerAbandon(abandonedIds);
		ReturnList(abandonedIds);
	}

	/// <summary>
	/// 请求所有权或向所有者请求订阅
	/// </summary>
	public void RequestOwnerOrSubscription(NetworkedGameEntity identity) {
		if (!IsEnabled || identity == null || identity.NetworkId.InstanceId == 0 || identity.IsOwnedByMe) return;
		// 有所有者 && 所有者在成员列表中, 客机向所有者请求订阅状态
		int sceneId = identity.NetworkId.InstanceId;
		if (_entityOwners.TryGetValue(sceneId, out var ownerId) && ownerId != 0 && MPSteamworks.ContainsMemberID(ownerId)) {
			identity.SetOwner(ownerId);
			SendSubscriptionRequest(new[] { sceneId }, ownerId);
			return;
		}
		_entityOwners.Remove(sceneId);
		identity.SetOwner(0);
		// 没有所有者 || 所有者不在成员列表中 分配所有权
		if (MPSteamworks.IsHost) {
			SetEntityOwner(sceneId, MPSteamworks.UserSteamId);
			BroadcastOwnerResponse(new[] { sceneId }, MPSteamworks.UserSteamId);
		} else {
			SendOwnerRequest(new[] { sceneId });
		}
	}

	public void RequestOwnerOrSubscription(IReadOnlyList<NetworkedGameEntity> identities) {
		if (!IsEnabled || identities == null || identities.Count == 0) return;

		var ownerRequests = RentList<int>();        // 所有权请求列表
		var localClaims = RentList<int>();          // 主机自行分配所有权
		var subscriptionsByOwner = RentDictionary<IDType, List<int>>();     // 订阅请求列表

		foreach (var identity in identities) {
			if (identity == null || identity.NetworkId.InstanceId == 0 || identity.IsOwnedByMe) continue;

			int sceneId = identity.NetworkId.InstanceId;
			if (_entityOwners.TryGetValue(sceneId, out var ownerId) && ownerId != 0 && MPSteamworks.ContainsMemberID(ownerId)) {
				// 有所有者 && 所有者在成员列表中, 客机向所有者请求订阅状态
				identity.SetOwner(ownerId);
				if (!subscriptionsByOwner.TryGetValue(ownerId, out var ids))
					subscriptionsByOwner[ownerId] = ids = RentList<int>();
				ids.Add(sceneId);
			} else {
				_entityOwners.Remove(sceneId);
				identity.SetOwner(0);
				if (MPSteamworks.IsHost) {
					// 没有所有者 || 所有者不在成员列表中 && 是主机 -> 主机优先自行分配所有权给自己
					if (SetEntityOwner(sceneId, MPSteamworks.UserSteamId)) localClaims.Add(sceneId);
				} else {
					// 没有所有者 || 所有者不在成员列表中 && 是客机 -> 客机向主机请求分配所有权
					ownerRequests.Add(sceneId);
				}
			}
		}

		if (ownerRequests.Count > 0) SendOwnerRequest(ownerRequests);
		foreach (var pair in subscriptionsByOwner) SendSubscriptionRequest(pair.Value, pair.Key);
		if (localClaims.Count > 0) BroadcastOwnerResponse(localClaims, MPSteamworks.UserSteamId);

		foreach (var pair in subscriptionsByOwner) ReturnList(pair.Value);
		ReturnDictionary(subscriptionsByOwner);
		ReturnList(localClaims);
		ReturnList(ownerRequests);
	}

	/// <summary>
	/// 放弃实体所有权或取消订阅
	/// </summary>
	public void AbandonOwnerOrUnsubscribe(NetworkedGameEntity identity) {
		if (identity == null || identity.NetworkId.InstanceId == 0) return;
		if (identity.IsOwnedByMe) {
			// 如果是所有者, 放弃所有权
			AbandonOwnership(new[] { identity });
		} else if (identity.HasOwner) {
			// 如果是订阅者, 向所有者发送取消订阅请求
			SendUnsubscriptionRequest(new[] { identity.NetworkId.InstanceId }, identity.OwnerId);
		}
	}

	public void AbandonOwnerOrUnsubscribe(IReadOnlyList<NetworkedGameEntity> identities) {
		if (identities == null || identities.Count == 0) return;

		var owned = RentList<NetworkedGameEntity>();// 所有者放弃所有权列表
		var unsubscriptions = RentDictionary<IDType, List<int>>();// 客机退订阅列表

		foreach (var identity in identities) {
			if (identity == null || identity.NetworkId.InstanceId == 0) continue;
			// 如果是所有者, 放弃所有权
			if (identity.IsOwnedByMe) owned.Add(identity);
			// 如果是订阅者, 向所有者发送取消订阅请求
			else if (identity.HasOwner) {
				if (!unsubscriptions.TryGetValue(identity.OwnerId, out var ids))
					unsubscriptions[identity.OwnerId] = ids = RentList<int>();
				ids.Add(identity.NetworkId.InstanceId);
			}
		}

		if (owned.Count > 0) AbandonOwnership(owned);
		foreach (var pair in unsubscriptions) SendUnsubscriptionRequest(pair.Value, pair.Key);

		foreach (var pair in unsubscriptions) ReturnList(pair.Value);
		ReturnDictionary(unsubscriptions);
		ReturnList(owned);
	}

	/// <summary>
	/// 作为所有者接受其他玩家对实体的订阅
	/// </summary>
	private void AddSubscriber(IReadOnlyList<int> sceneIds, IDType subscriberId) {
		var identityList = RentList<NetworkedGameEntity>();
		foreach (int sceneId in sceneIds) {
			if (!_entitySubscribers.TryGetValue(sceneId, out var subscribers)) {
				subscribers = new HashSet<IDType>();
				_entitySubscribers[sceneId] = subscribers;
			}
			if (subscribers.Add(subscriberId)) {
				if (enemies.TryGetValue(sceneId, out var identity) && identity != null)
					identityList.Add(identity);
				// TODO 实体不存在时放弃
			}
		}
		if (identityList.Count > 0)
			BroadcastInitialStateBatch(new List<IDType> { subscriberId }, identityList);
		ReturnList(identityList);
	}

	/// <summary>
	/// 玩家离线 对其所有实体进行清除
	/// </summary>
	private void HandleOwnerLeave(Friend friend) {
		if (!MPCore.CanSync || !IsEnabled) return;
		// 清除该玩家拥有的实体
		var abandonedIds = _entityOwners
			.Where(pair => pair.Value == friend.Id)
			.Select(pair => pair.Key).ToList();
		ClearEntityOwner(abandonedIds);
		// 移除该玩家在所有实体上的订阅关系
		var emptySubscriberIds = new List<int>();
		foreach (var (sceneId, subscribers) in _entitySubscribers) {
			subscribers.Remove(friend.Id);
			if (subscribers.Count == 0)
				emptySubscriberIds.Add(sceneId);
		}
		// 移除已经没有订阅者的集合
		foreach (int sceneId in emptySubscriberIds)
			_entitySubscribers.Remove(sceneId);
		// 清理该玩家尚未确认的待处理订阅
		foreach (var pending in _pendingSubscriptions.Values)
			pending.RemoveAll(id => id == friend.Id);
	}

	/// <summary>
	/// 外部调用 API: 转移单个实体的所有权, 更新本地状态, 通知订阅者与新所有者, 并按参数决定旧所有者是否转为订阅者
	/// </summary>
	/// <param name="sceneId">实体场景共识 ID</param>
	/// <param name="newOwnerId">新所有者 ID</param>
	/// <param name="subscribeAfterTransfer">旧所有者在转移后是否向新所有者发起订阅</param>
	public void TransferOwnership(int sceneId, IDType newOwnerId, bool subscribeAfterTransfer) {
		if (!MPCore.CanSync || !IsEnabled || sceneId == 0 || newOwnerId == 0) return;
		// 非所有者 || 无订阅者 || 所有权自我转移 -> 不网络发送
		if (!_entitySubscribers.TryGetValue(sceneId, out var currentSubs)
			|| currentSubs == null || currentSubs.Count == 0
			|| newOwnerId == MPSteamworks.UserSteamId)
			return;
		// 本地重设所有者
		_entityOwners[sceneId] = newOwnerId;
		if (enemies.TryGetValue(sceneId, out var identity) && identity != null) 
			identity.SetOwner(newOwnerId);
		_entitySubscribers.Remove(sceneId);
		// 构建订阅者列表 (排除无效 ID 与新所有者, 按需包含本机旧所有者)
		var subList = RentList<IDType>();
		foreach (var subId in currentSubs) if (subId != 0 && subId != newOwnerId) 
			subList.Add(subId);
		if (subscribeAfterTransfer) 
			subList.Add(MPSteamworks.UserSteamId);
		// 通知原订阅者 (不含订阅者列表) 并向新所有者发送所有权转移包 (附带订阅者列表)
		SendOwnerTransfer(sceneId, newOwnerId, subList);
		// 旧所有者按参数决定是否向新所有者订阅该实体
		if (subscribeAfterTransfer) SendSubscriptionRequest(new[] { sceneId }, newOwnerId);
		ReturnList(subList);
	}

	#endregion

	#region[网络数据发送]

	/// <summary>
	/// 广播本地敌人受伤通知
	/// 接收函数: <see cref="HandleDamage"/>
	/// </summary>
	public void SendEnemyDamage(GameEntity entity, Damageable.DamageInfo info) {
		if (!MPCore.CanSync || !IsEnabled || ApplyingRemoteState || info == null || entity == null) return;
		int unityInstanceId = entity.gameObject.GetInstanceID();
		if (!_byInstanceId.TryGetValue(unityInstanceId, out var identity) || identity == null
			|| identity.NetworkId.InstanceId == 0 || !identity.HasOwner || identity.IsOwnedByMe) return;

		bool isSourcePlayer = info.sourceEntity != null && info.sourceEntity is ENT_Player;
		var writer = GetWriter(MPSteamworks.UserSteamId, identity.OwnerId, PacketType.EnemySync);
		writer.Put((byte)EnemySyncAction.Damage);
		writer.Put(identity.NetworkId.InstanceId);
		writer.Put(info.amount);
		writer.Put(info.type);
		writer.Write<List<string>>(info.tags);
		writer.Put(info.position);
		writer.Put(info.force);
		writer.Put(isSourcePlayer);
		MPSteamworks.Instance.SendToPeer(identity.OwnerId, writer, SendType.Reliable);
	}

	/// <summary>
	/// 所有者广播敌人状态包
	/// 接收函数: <see cref="HandleState"/>
	/// </summary>
	private void BroadcastStateBatch(GroupKey<IDType> subGroup, List<NetworkedGameEntity> batch) {
		if (!IsEnabled || batch == null || batch.Count == 0) return;
		var writer = GetWriter(MPSteamworks.UserSteamId, MPProtocol.BroadcastId, PacketType.EnemySync);
		writer.Put((byte)EnemySyncAction.StateBatch);
		writer.Put((byte)batch.Count);

		for (int i = 0; i < batch.Count; i++) {
			var identity = batch[i];
			writer.Put(identity.NetworkId.InstanceId);
			// 记录长度前缀保存的偏移位置
			int lengthOffset = writer.Position;
			writer.Put((ushort)0);
			// 记录数据段起始位置并写入 Entity 变动状态
			int startDataPos = writer.Position;
			identity.WriteSyncState(writer);
			int endDataPos = writer.Position;
			// 计算实际 Payload 长度并原地回填到 lengthOffset
			ushort payloadSize = (ushort)(endDataPos - startDataPos);
			if (payloadSize > ushort.MaxValue) {
				MPMain.LogError($"InitialState payload too large: {identity}, {payloadSize}");
				return;
			}
			writer.PutAt(lengthOffset, payloadSize);
		}

		ReadOnlySpan<IDType> span = subGroup.Span;
		for (int i = 0; i < span.Length; i++)
			MPSteamworks.Instance.SendToPeer(span[i], writer, SendType.Unreliable | SendType.NoNagle);
	}

	/// <summary>
	/// 广播实体死亡
	/// 接收函数: <see cref="HandleKill"/>
	/// </summary>
	private void BroadcastKill(NetworkedGameEntity identity, string type) {
		if (!MPCore.CanSync || !IsEnabled) return;
		var writer = GetWriter(MPSteamworks.UserSteamId, MPProtocol.BroadcastId, PacketType.EnemySync);
		writer.Put((byte)EnemySyncAction.Kill);
		writer.Put(identity.NetworkId.InstanceId);
		writer.Put(type);
		MPSteamworks.Instance.Broadcast(writer, SendType.Reliable);
	}

	/// <summary>
	/// 客机向主机请求生物快照 (生物死亡表 生物所有者表)
	/// 接收函数: <see cref="HandleSnapshotRequest"/>
	/// </summary>
	public void SendSnapshotRequest() {
		if (MPSteamworks.IsHost || !IsEnabled) return;
		var writer = GetWriter(MPSteamworks.UserSteamId, MPSteamworks.Instance.HostSteamId, PacketType.EnemySync);
		writer.Put((byte)EnemySyncAction.SnapshotRequest);
		MPSteamworks.Instance.SendToHost(writer, SendType.Reliable);
	}

	/// <summary>
	/// 客机向主机请求成为实体的新所有者
	/// 接收函数: <see cref="HandleOwnerRequest"/>
	/// </summary>
	public void SendOwnerRequest(IReadOnlyList<int> sceneIds) {
		if (!MPCore.CanSync || !IsEnabled || MPSteamworks.IsHost || sceneIds == null) return;
		var ids = sceneIds.Where(id => id != 0).Distinct().ToList();
		if (ids.Count == 0) return;
		var writer = GetWriter(MPSteamworks.UserSteamId, MPSteamworks.Instance.HostSteamId, PacketType.EnemySync);
		writer.Put((byte)EnemySyncAction.OwnerRequest);
		writer.Put(ids.Count);
		foreach (int id in ids) writer.Put(id);
		MPSteamworks.Instance.SendToHost(writer, SendType.Reliable);
	}

	/// <summary>
	/// 主机广播实体的新所有者
	/// 接收函数: <see cref="HandleOwnerResponse"/>
	/// </summary>
	public void BroadcastOwnerResponse(IReadOnlyList<int> sceneIds, IDType ownerId) {
		if (!MPCore.CanSync || !IsEnabled || !MPSteamworks.IsHost || ownerId == 0 || sceneIds == null) return;
		var ids = sceneIds.Where(id => id != 0).Distinct().ToList();
		if (ids.Count == 0) return;
		var writer = GetWriter(MPSteamworks.UserSteamId, MPProtocol.BroadcastId, PacketType.EnemySync);
		writer.Put((byte)EnemySyncAction.OwnerResponse);
		writer.Put(ids.Count);
		foreach (int id in ids) { writer.Put(id); writer.Put(ownerId); }
		MPSteamworks.Instance.Broadcast(writer, SendType.Reliable);
	}

	/// <summary>
	/// 主机向目标单发实体的新所有者
	/// 接收函数: <see cref="HandleOwnerResponse"/>
	/// </summary>
	public void SendOwnerResponse(IReadOnlyList<int> sceneIds, IDType ownerId, IDType targetId) {
		if (!MPCore.CanSync || !IsEnabled || !MPSteamworks.IsHost || ownerId == 0 || targetId == 0 || sceneIds == null) return;
		var ids = sceneIds.Where(id => id != 0).Distinct().ToList();
		if (ids.Count == 0) return;
		var writer = GetWriter(MPSteamworks.UserSteamId, targetId, PacketType.EnemySync);
		writer.Put((byte)EnemySyncAction.OwnerResponse);
		writer.Put(ids.Count);
		foreach (int id in ids) { writer.Put(id); writer.Put(ownerId); }
		MPSteamworks.Instance.SendToPeer(targetId, writer, SendType.Reliable);
	}

	/// <summary>
	/// 所有者广播 所有权放弃事件
	/// 接收函数: <see cref="HandleOwnerAbandon"/>
	/// </summary>
	public void BroadcastOwnerAbandon(IReadOnlyList<int> sceneIds, bool abandonAll = false) {
		if (!MPCore.CanSync || !IsEnabled) return;
		var ids = (sceneIds ?? Array.Empty<int>()).Where(id => id != 0).Distinct().ToList();
		var writer = GetWriter(MPSteamworks.UserSteamId, MPProtocol.BroadcastId, PacketType.EnemySync);
		writer.Put((byte)EnemySyncAction.OwnerAbandon);
		writer.Put(abandonAll);
		writer.Put(ids.Count);
		foreach (int id in ids) writer.Put(id);
		MPSteamworks.Instance.Broadcast(writer, SendType.Reliable);
	}

	/// <summary>
	/// 客机向所有者申请订阅
	/// 接收函数: <see cref="HandleSubscriptionRequest"/>
	/// </summary>
	public void SendSubscriptionRequest(IReadOnlyList<int> sceneIds, IDType ownerId) {
		if (ownerId == 0 || sceneIds == null) return;
		var ids = sceneIds.Where(id => id != 0).Distinct().ToList();
		if (ids.Count == 0) return;
		var writer = GetWriter(MPSteamworks.UserSteamId, ownerId, PacketType.EnemySync);
		writer.Put((byte)EnemySyncAction.SubscriptionRequest);
		writer.Put(ids.Count);
		foreach (int id in ids) writer.Put(id);
		MPSteamworks.Instance.SendToPeer(ownerId, writer, SendType.Reliable);
	}

	/// <summary>
	/// 客机向所有者申请退订阅
	/// 接收函数: <see cref="HandleUnsubscriptionRequest"/>
	/// </summary>
	public void SendUnsubscriptionRequest(IReadOnlyList<int> sceneIds, IDType ownerId) {
		if (ownerId == 0 || sceneIds == null) return;
		var ids = sceneIds.Where(id => id != 0).Distinct().ToList();
		if (ids.Count == 0) return;
		var writer = GetWriter(MPSteamworks.UserSteamId, ownerId, PacketType.EnemySync);
		writer.Put((byte)EnemySyncAction.UnsubscriptionRequest);
		writer.Put(ids.Count);
		foreach (int id in ids) writer.Put(id);
		MPSteamworks.Instance.SendToPeer(ownerId, writer, SendType.Reliable);
	}

	/// <summary>
	/// 单发自定义模块数据
	/// 接收函数: <see cref="HandleCustomFeature"/>
	/// </summary>
	public void SendCustomFeature(IDType targetId, int sceneId, byte customIndex, Action<DataWriter> action, bool needReply = false) {
		if (sceneId == 0 || action == null) return;
		var writer = GetWriter(MPSteamworks.UserSteamId, targetId, PacketType.EnemySync);
		writer.Put((byte)EnemySyncAction.CustomFeature);
		writer.Put(sceneId);
		writer.Put(customIndex);
		writer.Put(needReply);
		action(writer);
		MPSteamworks.Instance.SendToPeer(targetId, writer, SendType.Reliable);
	}

	/// <summary>
	/// 广播自定义模块数据
	/// 接收函数: <see cref="HandleCustomFeature"/>
	/// </summary>
	public void BroadcastCustomFeature(int sceneId, byte customIndex, Action<DataWriter> action, bool needReply = false) {
		if (sceneId == 0 || action == null) return;
		if (!_entitySubscribers.TryGetValue(sceneId, out var subscribers) || subscribers.Count == 0)
			return;

		var writer = GetWriter(MPSteamworks.UserSteamId, MPProtocol.BroadcastId, PacketType.EnemySync);
		writer.Put((byte)EnemySyncAction.CustomFeature);
		writer.Put(sceneId);
		writer.Put(customIndex);
		writer.Put(needReply);
		action(writer);

		foreach (var targetId in subscribers)
			MPSteamworks.Instance.SendToPeer(targetId, writer, SendType.Reliable);
	}

	/// <summary>
	/// 回复 自定义模块数据失败 (对象不存在/模块不存在)
	/// 接收函数: <see cref="HandleCustomFeatureReply"/>
	/// </summary>
	private void SendCustomFeatureReply(IDType targetId, int sceneId, byte customIndex) {
		var writer = GetWriter(MPSteamworks.UserSteamId, targetId, PacketType.EnemySync);
		writer.Put((byte)EnemySyncAction.CustomFeatureReply);
		writer.Put(sceneId);
		writer.Put(customIndex);
		MPSteamworks.Instance.SendToPeer(targetId, writer, SendType.Reliable);
	}

	/// <summary>
	/// 所有者向新订阅者广播敌人的初始完整状态
	/// 接收函数: <see cref="HandleInitialStateBatch"/>
	/// </summary>
	private void BroadcastInitialStateBatch(List<IDType> subGroup, List<NetworkedGameEntity> batch) {
		if (!IsEnabled || subGroup == null || subGroup.Count == 0 || batch == null || batch.Count == 0) return;
		var writer = GetWriter(MPSteamworks.UserSteamId, MPProtocol.BroadcastId, PacketType.EnemySync);
		writer.Put((byte)EnemySyncAction.InitialStateBatch);
		writer.Put((byte)batch.Count);

		for (int i = 0; i < batch.Count; i++) {
			var identity = batch[i];
			if (identity == null) continue;
			writer.Put(identity.NetworkId.InstanceId);
			// 记录长度前缀保存的偏移位置
			int lengthOffset = writer.Position;
			writer.Put((ushort)0);
			int startDataPos = writer.Position;
			identity.WriteInitialSync(writer);
			int endDataPos = writer.Position;
			int payloadSize = endDataPos - startDataPos;
			if (payloadSize > ushort.MaxValue) {
				MPMain.LogError($"InitialState payload too large: {identity}, {payloadSize}");
				return;
			}
			// 计算实际 Payload 长度并原地回填到 lengthOffset
			writer.PutAt(lengthOffset, (ushort)payloadSize);
		}

		foreach (var subscriberId in subGroup)
			MPSteamworks.Instance.SendToPeer(subscriberId, writer, SendType.Reliable | SendType.NoNagle);
	}

	/// <summary>
	/// 向指定订阅者组发送心跳包<br/>
	/// 接收函数: <see cref="HandleHeartbeat"/>
	/// </summary>
	private void BroadcastHeartbeatBatch(ReadOnlySpan<IDType> subscribers, IReadOnlyList<int> sceneIds) {
		if (!MPCore.CanSync || !IsEnabled || subscribers.Length == 0 || sceneIds == null || sceneIds.Count == 0) return;

		var writer = GetWriter(MPSteamworks.UserSteamId, MPProtocol.BroadcastId, PacketType.EnemySync);
		writer.Put((byte)EnemySyncAction.Heartbeat);
		writer.Put(sceneIds.Count);
		for (int i = 0; i < sceneIds.Count; i++) writer.Put(sceneIds[i]);

		for (int i = 0; i < subscribers.Length; i++) {
			IDType targetId = subscribers[i];
			if (targetId == 0 || targetId == MPSteamworks.UserSteamId) continue;
			MPSteamworks.Instance.SendToPeer(targetId, writer, SendType.Unreliable | SendType.NoNagle);
		}
	}

	/// <summary>
	/// 网络发送函数: 向订阅者发送所有权转移通知, 并仅向新所有者附带订阅者列表<br/>
	/// 接收函数: <see cref="HandleOwnerTransfer"/>
	/// </summary>
	private void SendOwnerTransfer(int sceneId, IDType newOwnerId, IReadOnlyList<IDType> subscribers) {
		if (!MPCore.CanSync || !IsEnabled || sceneId == 0 || newOwnerId == 0) return;
		// 订阅者数据包
		var subWriter = GetWriter(MPSteamworks.UserSteamId, MPProtocol.BroadcastId, PacketType.EnemySync);
		subWriter.Put((byte)EnemySyncAction.OwnerTransfer);
		subWriter.Put(sceneId);
		subWriter.Put(newOwnerId);
		for (int i = 0; i < subscribers.Count; i++) {
			IDType subId = subscribers[i];
			if (subId == 0 || subId == MPSteamworks.UserSteamId || subId == newOwnerId) continue;
			MPSteamworks.Instance.SendToPeer(subId, subWriter, SendType.Reliable);
		}
		// 发送者数据包
		var ownerWriter = GetWriter(MPSteamworks.UserSteamId, newOwnerId, PacketType.EnemySync);
		ownerWriter.Put((byte)EnemySyncAction.OwnerTransfer);
		ownerWriter.Put(sceneId);
		ownerWriter.Put(newOwnerId);
		ownerWriter.Put(subscribers.Count);
		for (int i = 0; i < subscribers.Count; i++) ownerWriter.Put(subscribers[i]);
		MPSteamworks.Instance.SendToPeer(newOwnerId, ownerWriter, SendType.Reliable);
	}

	#endregion

	#region[网络数据处理]

	/// <summary>
	/// 收到伤害请求: 对指定敌人施加伤害, 更新状态并广播.
	/// 发送函数: <see cref="SendEnemyDamage"/>
	/// </summary>
	private void HandleDamage(IDType senderId, DataReader reader) {
		int instanceId = reader.Get<int>();
		float amount = reader.Get<float>();
		string type = reader.GetString();
		List<string> tags = reader.Read<List<string>>();
		Vector3 position = reader.Get<Vector3>();
		Vector3 force = reader.Get<Vector3>();
		bool isSourcePlayer = reader.GetBool();

		if (!enemies.TryGetValue(instanceId, out var identity) || identity == null) return;
		var entity = identity.Entity;
		if (entity == null) return;
		// 构建伤害信息并应用
		GameEntity? sourceEntity = isSourcePlayer
			&& RPManager.Instance.Players.TryGetValue(senderId, out var player)
			&& player.remotePlayer != null
			? player.remotePlayer : null;

		var info = Damageable.DamageInfo.CreateDamageInfo(amount, type, tags, sourceEntity);
		info.position = position;
		info.force = force;

		ApplyingRemoteState = true;
		try {
			entity.Damage(info);
		} finally {
			ApplyingRemoteState = false;
		}
	}

	/// <summary>
	/// 客机接收生物同步数据包
	/// 发送函数: <see cref="BroadcastStateBatch"/>
	/// </summary>
	private void HandleState(IDType senderId, DataReader reader) {
		byte count = reader.Get<byte>();
		var unsubList = RentList<int>();
		ApplyingRemoteState = true;
		try {
			for (int i = 0; i < count; i++) {
				int sceneId = reader.Get<int>();
				ushort payloadSize = reader.Get<ushort>();
				if (enemies.TryGetValue(sceneId, out var identity) && identity != null) {
					int startPos = reader.Position;
					identity.ReadSyncState(reader);
					// 若 Feature 读写不一致,强制将游标修正到正确位置
					int readBytes = reader.Position - startPos;
					if (readBytes != payloadSize) reader.Position = startPos + payloadSize;
				} else {
					// 客机未找到实体时,跳过该实体的字节数,记录退订阅请求
					reader.Skip(payloadSize);
					unsubList.Add(sceneId);
				}
			}
		} finally {
			ApplyingRemoteState = false;
			// 发送退订阅请求
			if (unsubList.Count > 0) SendUnsubscriptionRequest(unsubList, senderId);
			ReturnList(unsubList);
		}
	}

	/// <summary>
	/// 客户端收到实体死亡消息: 
	/// 发送函数: <see cref="BroadcastKill"/>
	/// </summary>
	private void HandleKill(DataReader reader) {
		if (MPSteamworks.IsHost) return;
		int sceneId = reader.Get<int>();
		string killType = reader.GetString();
		if (string.IsNullOrEmpty(killType)) killType = "diedSync";

		if (!enemies.TryGetValue(sceneId, out var identity) || identity == null) return;
		identity.Entity?.Kill(killType);
	}

	/// <summary>
	/// 主机收到客机快照请求
	/// 发送函数: <see cref="SendSnapshotRequest"/>
	/// </summary>
	public void HandleSnapshotRequest(IDType senderId) {
		if (!MPCore.CanSync || !IsEnabled || !MPSteamworks.IsHost || WorldSyncManager.Instance == null) return;
		if (senderId == 0 || senderId == MPSteamworks.UserSteamId) return;

		if (_snapshotSyncRoutines.TryGetValue(senderId, out var existing) && existing != null)
			WorldSyncManager.Instance.StopCoroutine(existing);
		_snapshotSyncRoutines[senderId] = WorldSyncManager.Instance.StartCoroutine(SendSnapshotRoutine(senderId));
	}

	/// <summary>
	/// 客机获取快照 (生物死亡表 生物所有者表)
	/// 发送函数: <see cref="SendSnapshotRoutine"/>
	/// </summary>
	private void HandleSnapshotChunk(DataReader reader) {
		if (MPSteamworks.IsHost) return;

		byte snapshotType = reader.Get<byte>();
		int count = reader.Get<int>();

		if (snapshotType == 0) {
			for (int i = 0; i < count; i++) {
				int sceneId = reader.Get<int>();
				IDType ownerId = reader.Get<ulong>();
				if (sceneId == 0) continue;

				if (ownerId != 0) _entityOwners[sceneId] = ownerId;
				else _entityOwners.Remove(sceneId);

				if (enemies.TryGetValue(sceneId, out var identity) && identity != null) {
					identity.SetOwner(ownerId);
					RequestOwnerOrSubscription(identity);
				}
			}
		} else if (snapshotType == 1) {
			for (int i = 0; i < count; i++) {
				int sceneId = reader.Get<int>();
				string diedType = reader.GetString();
				_diedEntities[sceneId] = diedType;

				if (enemies.TryGetValue(sceneId, out var identity) && identity?.Entity != null) {
					identity.Entity.Kill(string.IsNullOrEmpty(diedType) ? "diedSync" : diedType);
				}
			}
		}
	}

	/// <summary>
	/// 主机接受客机请求成为实体的新所有者
	/// 发送函数: <see cref="SendOwnerRequest"/>
	/// </summary>
	private void HandleOwnerRequest(IDType senderId, DataReader reader) {
		if (!MPCore.CanSync || !IsEnabled || !MPSteamworks.IsHost) return;
		int count = reader.Get<int>();
		if (count <= 0 || count > 4096) return;

		var claimedIds = RentList<int>();       // 确定归该玩家所有 需要广播的队列
		var responses = RentDictionary<IDType, List<int>>();        // 不归该玩家所有 需要回信矫正的字典

		for (int i = 0; i < count; i++) {
			int sceneId = reader.Get<int>();
			if (sceneId == 0) continue;

			if (!_entityOwners.TryGetValue(sceneId, out var currentOwnerId)
				|| (currentOwnerId != MPSteamworks.UserSteamId && !MPSteamworks.ContainsMemberID(currentOwnerId))) {
				// 没有所有者 || 所有者不在成员列表中, 主机直接分配给请求者
				if (SetEntityOwner(sceneId, senderId)) {
					claimedIds.Add(sceneId);
				} else if (_entityOwners.TryGetValue(sceneId, out currentOwnerId)) {
					// 所有者更新设置失败 加入矫正回信
					if (!responses.TryGetValue(currentOwnerId, out var ids))
						responses[currentOwnerId] = ids = RentList<int>();
					ids.Add(sceneId);
				}
			} else {
				// 已有所有者 加入矫正回信
				if (!responses.TryGetValue(currentOwnerId, out var ids))
					responses[currentOwnerId] = ids = RentList<int>();
				ids.Add(sceneId);
			}
		}
		// 广播新所有者
		if (claimedIds.Count > 0) BroadcastOwnerResponse(claimedIds, senderId);
		// 纠正错误所有者
		foreach (var pair in responses) SendOwnerResponse(pair.Value, pair.Key, senderId);

		foreach (var pair in responses) ReturnList(pair.Value);
		ReturnDictionary(responses);
		ReturnList(claimedIds);
	}

	/// <summary>
	/// 客机接受主机广播实体的新所有者
	/// 发送函数: <see cref="BroadcastOwnerResponse"/>
	/// 发送函数: <see cref="SendOwnerResponse"/>
	/// </summary>
	private void HandleOwnerResponse(DataReader reader) {
		if (!MPCore.CanSync || !IsEnabled) return;
		int count = reader.Get<int>();
		if (count <= 0 || count > 4096) return;

		var abandonGroups = RentList<int>();// 成为所有者失败列表
		var subscriptionGroups = RentDictionary<IDType, List<int>>();       // 订阅队列

		for (int i = 0; i < count; i++) {
			int sceneId = reader.Get<int>();
			IDType ownerId = reader.Get<ulong>();
			if (sceneId == 0 || ownerId == 0) continue;
			if (!SetEntityOwner(sceneId, ownerId)) {
				// 成为所有者失败 进行放弃记录
				MPMain.LogWarning($"[MP EnemySync] Failed to apply owner {ownerId} for entity {sceneId}.");
				abandonGroups.Add(sceneId);
				continue;
			}
			if (ownerId != MPSteamworks.UserSteamId && enemies.ContainsKey(sceneId)) {
				// 不是所有者 && 存在实体 向所有者请求订阅
				if (!subscriptionGroups.TryGetValue(ownerId, out var ids))
					subscriptionGroups[ownerId] = ids = RentList<int>();
				ids.Add(sceneId);
			}
		}
		// 广播所有者失败 进行放弃的id集合
		BroadcastOwnerAbandon(abandonGroups);
		// 进行批量订阅
		foreach (var pair in subscriptionGroups) SendSubscriptionRequest(pair.Value, pair.Key);

		foreach (var pair in subscriptionGroups) ReturnList(pair.Value);
		ReturnDictionary(subscriptionGroups);
		ReturnList(abandonGroups);
	}

	/// <summary>
	/// 客机接收实体所有者广播放弃所有权事件
	/// 发送函数: <see cref="BroadcastOwnerAbandon"/>
	/// </summary>
	private void HandleOwnerAbandon(IDType senderId, DataReader reader) {
		if (!MPCore.CanSync || !IsEnabled) return;
		bool abandonAll = reader.GetBool();
		int count = reader.Get<int>();
		if (count < 0 || count > 4096) return;
		var abandonedIds = RentList<int>();// 放弃所有权的对象列表
		for (int i = 0; i < count; i++) {
			int id = reader.Get<int>();
			if (id != 0) abandonedIds.Add(id);
		}
		if (abandonAll) {
			// 放弃订阅发送者当前拥有的全部实体
			foreach (var (sceneId, ownerId) in _entityOwners)
				if (ownerId == senderId) abandonedIds.Add(sceneId);
		} else {
			for (int i = abandonedIds.Count - 1; i >= 0; i--) {
				int sceneId = abandonedIds[i];
				if (!_entityOwners.TryGetValue(sceneId, out var ownerId) || ownerId != senderId)
					abandonedIds.RemoveAt(i);
			}
		}
		// 批量放弃
		ClearEntityOwner(abandonedIds);
		ReturnList(abandonedIds);
	}

	/// <summary>
	/// 客机向实体所有者请求订阅实体更新数据
	/// 发送函数: <see cref="SendSubscriptionRequest"/>
	/// </summary>
	private void HandleSubscriptionRequest(IDType senderId, DataReader reader) {
		if (!MPCore.CanSync || !IsEnabled || senderId == 0) return;
		int count = reader.Get<int>();
		if (count <= 0 || count > 4096) return;

		var subscriberList = RentList<int>();// 订阅处理收集列表
		for (int i = 0; i < count; i++) {
			int sceneId = reader.Get<int>();
			if (sceneId == 0) continue;
			if (_entityOwners.TryGetValue(sceneId, out var ownerId)) {
				// 确认是所有者, 直接处理订阅
				if (ownerId == MPSteamworks.UserSteamId) subscriberList.Add(sceneId);
				// 存在其他所有者 忽略
				else continue;
			} else {
				// 还不是所有者, 放入暂存缓冲区
				if (!_pendingSubscriptions.TryGetValue(sceneId, out var pending)) {
					pending = new List<IDType>();
					_pendingSubscriptions[sceneId] = pending;
				}
				if (!pending.Contains(senderId)) pending.Add(senderId);
			}
		}

		AddSubscriber(subscriberList, senderId);
		ReturnList(subscriberList);
	}

	/// <summary>
	/// 客机向实体所有者请求退订阅实体更新数据
	/// 发送函数: <see cref="SendUnsubscriptionRequest"/>
	/// </summary>
	private void HandleUnsubscriptionRequest(IDType senderId, DataReader reader) {
		if (!MPCore.CanSync || !IsEnabled || senderId == 0) return;
		int count = reader.Get<int>();
		if (count <= 0 || count > 4096) return;

		for (int i = 0; i < count; i++) {
			int sceneId = reader.Get<int>();
			if (_entitySubscribers.TryGetValue(sceneId, out var subscribers))
				subscribers.Remove(senderId);
			if (_pendingSubscriptions.TryGetValue(sceneId, out var pending)) {
				pending.Remove(senderId);
				if (pending.Count == 0) _pendingSubscriptions.Remove(sceneId);
			}
		}
	}

	/// <summary>
	/// 接收自定义模块的数据
	/// 发送函数: <see cref="SendCustomFeature"/>
	/// 发送函数: <see cref="BroadcastCustomFeature"/>
	/// </summary>
	private void HandleCustomFeature(IDType senderId, DataReader reader) {
		int sceneId = reader.Get<int>();
		byte customIndex = reader.Get<byte>();
		bool needReply = reader.GetBool();
		// 对象不存在 || 组件不存在 || 模块不存在
		if (!enemies.TryGetValue(sceneId, out var identity) || identity == null
			|| !identity.TryGetCustomFeature(customIndex, out var feature)) {
			// 需要回复 -> 回复失败
			if (needReply) SendCustomFeatureReply(senderId, sceneId, customIndex);
			return;
		}

		ApplyingRemoteState = true;
		try {
			feature.HandleCustomMessage(senderId, reader, needReply);
		} finally {
			ApplyingRemoteState = false;
		}
	}

	/// <summary>
	/// 接收自定义模块拒绝数据 (对象不存在/模块不存在)
	/// 发送函数: <see cref="SendCustomFeatureReply"/>
	/// </summary>
	private void HandleCustomFeatureReply(IDType senderId, DataReader reader) {
		int sceneId = reader.Get<int>();
		byte customIndex = reader.Get<byte>();

		if (!enemies.TryGetValue(sceneId, out var identity) || identity == null) return;
		if (identity.TryGetCustomFeature(customIndex, out var feature))
			feature.HandleCustomReply(senderId);
	}

	/// <summary>
	/// 客机接收实体初始完整状态包
	/// 发送函数: <see cref="BroadcastInitialStateBatch"/>
	/// </summary>
	private void HandleInitialStateBatch(IDType senderId, DataReader reader) {
		byte count = reader.Get<byte>();
		var unsubList = RentList<int>();
		ApplyingRemoteState = true;
		try {
			for (int i = 0; i < count; i++) {
				int sceneId = reader.Get<int>();
				ushort payloadSize = reader.Get<ushort>();
				if (enemies.TryGetValue(sceneId, out var identity) && identity != null) {
					int startPos = reader.Position;
					identity.ReadInitialSync(reader);
					int readBytes = reader.Position - startPos;
					if (readBytes != payloadSize) reader.Position = startPos + payloadSize;
				} else {
					// 实体不存在, 跳过其 Payload 并请求取消订阅
					reader.Skip(payloadSize);
					unsubList.Add(sceneId);
				}
			}
		} finally {
			ApplyingRemoteState = false;
			if (unsubList.Count > 0)
				SendUnsubscriptionRequest(unsubList, senderId);
			ReturnList(unsubList);
		}
	}

	/// <summary>
	/// 接收实体心跳包: 刷新对应远程实体的接收时间戳<br/>
	/// 发送函数: <see cref="SendHeartbeat"/>
	/// </summary>
	private void HandleHeartbeat(DataReader reader) {
		if (!MPCore.CanSync || !IsEnabled) return;

		int count = reader.Get<int>();
		if (count < 0 || count > 4096) return;

		for (int i = 0; i < count; i++) {
			int sceneId = reader.Get<int>();
			if (sceneId == 0) continue;
			if (enemies.TryGetValue(sceneId, out var identity) && identity != null && !identity.IsOwnedByMe) {
				identity.RefreshNetworkRecvTime();
			}
		}
	}

	/// <summary>
	/// 接收单个实体的所有权转移包: 仅新所有者读取并建立订阅者列表且接管实体, 非新所有者更新归属与订阅状态<br/>
	/// 发送函数: <see cref="SendOwnerTransfer"/>
	/// </summary>
	private void HandleOwnerTransfer(IDType senderId, DataReader reader) {
		if (!MPCore.CanSync || !IsEnabled) return;

		int sceneId = reader.Get<int>();
		IDType newOwnerId = reader.Get<IDType>();
		if (sceneId == 0 || newOwnerId == 0) return;
		// 是否是新所有者
		bool isNewOwner = newOwnerId == MPSteamworks.UserSteamId;
		List<IDType>? incomingSubscribers = null;
		// 是新所有者 构建订阅者
		if (isNewOwner) {
			int subCount = reader.Get<int>();
			if (subCount < 0 || subCount > 4096) return;
			incomingSubscribers = new List<IDType>(subCount);
			for (int i = 0; i < subCount; i++) {
				IDType subId = reader.Get<IDType>();
				if (subId != 0 && subId != MPSteamworks.UserSteamId) 
					incomingSubscribers.Add(subId);
			}
		}
		// 设置所有者
		_entityOwners[sceneId] = newOwnerId;
		if (enemies.TryGetValue(sceneId, out var identity) && identity != null) {
			identity.SetOwner(newOwnerId);
			if (isNewOwner) identity.SetNetworkControl(false);
		}
		// 构建订阅者列表
		if (isNewOwner) {
			if (!_entitySubscribers.TryGetValue(sceneId, out var subs)) {
				subs = new HashSet<IDType>();
				_entitySubscribers[sceneId] = subs;
			} else subs.Clear();
			if (incomingSubscribers != null) subs.AddRange(incomingSubscribers);
			if (_pendingSubscriptions.TryGetValue(sceneId, out var pending)) {
				subs.AddRange(pending);
				_pendingSubscriptions.Remove(sceneId);
			}
			// 广播状态
			if (subs.Count > 0 && enemies.TryGetValue(sceneId, out var ownedEntity) && ownedEntity != null) 
				BroadcastInitialStateBatch(subs.ToList(), new List<NetworkedGameEntity> { ownedEntity });
		} else _entitySubscribers.Remove(sceneId);
	}

	#endregion

	#region[黑名单]

	/// <summary>
	/// 检查 GameEntity 是否为可同步的敌人.
	/// 排除: 玩家, 远程实体, RP容器, 物品物体.
	/// 包含: 带有 "Creature" 标签的物体, 或名称以 "Denizen_"/"DEN_" 开头.
	/// </summary>
	private bool IsSyncableEnemy(GameEntity entity) {
		if (entity == null || entity.gameObject == null) return false;
		// 排除玩家 远程实体(远程玩家) MASS 蟑螂 可拖拽物品
		if (entity is ENT_Player or RemotePlayer or DEN_DeathFloor or DEN_Roach or CL_Prop) return false;
		// 已经有网络标签
		if (entity.GetComponent<NetworkedGameEntity>() != null) return true;
		// 排除物品
		if (entity.GetComponent<Item_Object>() != null) return false;
		// 排除 RP 容器
		if (entity.GetComponent<RPContainerRef>() != null) return false;
		// 居民生物进行同步
		if (entity is Denizen or AIGameEntity) return true;
		// 检查 "Creature" 标签
		var tagger = entity.GetComponent<ObjectTagger>();
		if (tagger != null && tagger.tags.Contains(MPKeys.CREATURE_TAGGER)) return true; // CREATURE_TAGGER (生物标签)
																						 // 检查命名约定
		var rootName = entity.name;
		return rootName.StartsWith("Denizen_", StringComparison.OrdinalIgnoreCase)
			|| rootName.StartsWith("DEN_", StringComparison.OrdinalIgnoreCase);
	}

	#endregion
}