using HarmonyLib;
using Steamworks.Data;
using System;
using System.Collections;
using System.Collections.Generic;
using UnityEngine;
using WKMPMod.Asset;
using WKMPMod.Components;
using WKMPMod.Core;
using WKMPMod.Data;
using WKMPMod.NetWork;
using WKMPMod.Patch;
using WKMPMod.Util;
using static WKMPMod.Data.MPWriterPool;
using Object = UnityEngine.Object;

namespace WKMPMod.World;

#region[枚举]

/// <summary>
/// Piton同步操作类型
/// </summary>
public enum PitonSyncAction : byte {
	Create = 0,             // 创建
	Update = 1,             // 更新
	Remove = 2,             // 移除
	HammerIn = 3,           // 锤入
	Weaken = 4,             // 拔松
	BreakRequest = 5,       // 拔出请求: 非创建者通知创建者岩钉被拔出
	Break = 6,              // 拔出
	CreateChunkRequest = 7, // 已生成攀爬物请求: 客机向主机请求所有的已生成攀爬物
	CreateChunk = 8,        // 已生成攀爬物: 主机发送的已生成攀爬物包
}

#endregion

/// <summary>
/// Piton / 可攀爬物体同步管理器
/// - 负责本地攀爬物创建、状态更新与拔出/销毁同步
/// - 负责接收并应用远程玩家的攀爬物状态
/// - 使用 <see cref="NetworkedClimable"/> 组件保存网络身份与上次同步状态
/// </summary>
public class ClimbableSyncModule : Singleton<ClimbableSyncModule>, ISyncModule {
	#region[静态反射工具]

	private static readonly AccessTools.FieldRef<Projectile, GameEntity> _sourceEntityField =
		AccessTools.FieldRefAccess<Projectile, GameEntity>("sourceEntity");
	private static readonly Action<M_Level, GameObject> _addPlacedObjectMethod =
		AccessTools.MethodDelegate<Action<M_Level, GameObject>>(AccessTools.Method(typeof(M_Level), "AddPlacedObject"));
	private static readonly AccessTools.FieldRef<CL_Handhold, List<ENT_Player.Hand>> _handsField =
		AccessTools.FieldRefAccess<CL_Handhold, List<ENT_Player.Hand>>("hands");
	private static readonly AccessTools.FieldRef<CL_Handhold, UT_SoftParent> _softParentField =
		AccessTools.FieldRefAccess<CL_Handhold, UT_SoftParent>("softParent");
	private static readonly AccessTools.FieldRef<CL_Handhold, float> _offsetAmountField =
		AccessTools.FieldRefAccess<CL_Handhold, float>("offsetAmount");

	#endregion

	#region[ISyncModule接口实现]

	public string ModuleName => "ClimbableSync";

	/// <summary>
	/// 是否开启了攀爬道具同步
	/// </summary>
	public bool IsEnabled { get; set; } = true;

	public void OnResetMap() {
		ResetState();
		if (WorldSyncManager.Instance != null)
			_rebuildClimbable = WorldSyncManager.Instance.StartCoroutine(RebuildClimbable());
	}

	public void OnChangeMap() {
		ResetState();
	}

	public void OnLeave() {
		_globalPersistentTable.Clear();
		if (WorldSyncManager.Instance != null) {
			foreach (var coroutine in _sendRoutines.Values) {
				if (coroutine != null) WorldSyncManager.Instance.StopCoroutine(coroutine);
			}
		}
		_sendRoutines.Clear();
		ResetState();
	}

	public void OnEnd() => OnLeave();

	#endregion

	#region[字段和属性]

	#region[	新玩家记录同步]

	// 全局持久化数据表 (解决关卡卸载数据丢失问题)
	private readonly Dictionary<NetworkObjectId, ClimbableData> _globalPersistentTable = new();

	/// <summary>
	/// 每个客户端对应的快照发送协程. Key=客户端SteamId, Value=协程引用.
	/// </summary>
	private readonly Dictionary<IDType, Coroutine> _sendRoutines = new();
	// 每帧补发死亡记录数量上限
	private const int ChunkItemsPerFrame = 10;

	#endregion

	#region[	同步时数据]
	// 用来接收本地函数调用捕获到的对象
	private static readonly List<GameObject> _capturedPitons = new();
	private readonly Dictionary<NetworkObjectId, NetworkedClimable> _remoteHandhold = new();
	private readonly Dictionary<NetworkObjectId, NetworkedClimable> _localHandhold = new();
	// 玩家正在抓握的 攀爬物 和 攀爬时间记录
	private readonly List<(NetworkedClimable Identity, float LastTime)> _holdingList = new();
	// 建立 CL_Handhold 到 NetworkedClimable 的映射表, 避免大量TryGetComponent
	private static readonly Dictionary<CL_Handhold, NetworkedClimable> _handholdLookup = new();

	/// <summary>
	/// 是否正在应用远程状态
	/// 用于防止应用远程数据时再次触发本地广播, 造成循环同步
	/// </summary>
	public bool ApplyingRemoteState { get; private set; }

	// 非创建者拔出岩钉时创建的临时掉落物
	private static readonly List<(NetworkObjectId id, GameObject obj)> _breakItemObject = new();

	// 场景重启后重建攀爬物协程
	private Coroutine _rebuildClimbable;

	#endregion

	#region[	分帧更新控制]

	private const float PeriodicUpdateInterval = 0.10f;
	private int _maxScanPerFrame = 50;// 扫描上限
	private int _maxSyncPerFrame = 10;// 发送上限
	private float _timer = 0f;

	private bool _isScanning = false;
	private int _scanIndex = 0;

	private bool _isSweeping = false;
	private int _sweepIndex = 0;

	private readonly List<NetworkedClimable> _sweepQueue = new();
	private readonly List<NetworkedClimable> _batchBuffer = new();
	private readonly List<NetworkObjectId> _localKeysCache = new();

	private void ResetSweepState() {
		_timer = 0f;
		_isScanning = false;
		_scanIndex = 0;
		_isSweeping = false;
		_sweepIndex = 0;
		_sweepQueue.Clear();
		_batchBuffer.Clear();
		_localKeysCache.Clear();
	}

	#endregion

	#endregion

	#region[生命周期函数]

	// 激活ClimbableData静态构造
	static ClimbableSyncModule() {
		DataReader.Register<ClimbableData>(ClimbableData.Deserialize);
		DataWriter.Register<ClimbableData>(ClimbableData.Serialize);
	}

	/// <summary>
	/// 完全重置攀爬物同步状态: 停止重建协程, 清空字典与缓存, 重置标志.
	/// </summary>
	public void ResetState() {
		ResetSweepState();
		_capturedPitons.Clear();
		_remoteHandhold.Clear();
		_localHandhold.Clear();
		_holdingList.Clear();
		_handholdLookup.Clear();
		_breakItemObject.Clear();
		ApplyingRemoteState = false;
		// 停止重建协程
		if (_rebuildClimbable != null && WorldSyncManager.Instance != null) {
			WorldSyncManager.Instance.StopCoroutine(_rebuildClimbable);
			_rebuildClimbable = null;
		}
	}

	#endregion

	#region[Hook 事件接入 API]

	/// <summary>
	/// 保存捕获到的 Piton 对象 (仅当包含 CL_Handhold 组件时).
	/// </summary>
	public static void SaveCapturedPiton(GameObject go) {
		if (go?.GetComponentInChildren<CL_Handhold>(true) != null) _capturedPitons.Add(go);
	}

	/// <summary>
	/// 注册本地新放置的 Piton (基于 IL 捕获列表).
	/// </summary>
	public void RegisterNewLocalPiton() {
		if (_capturedPitons.Count == 0) return;
		if (!MPCore.IsReady || ApplyingRemoteState) {
			_capturedPitons.Clear();
			return;
		}

		for (int i = 0; i < _capturedPitons.Count; i++)
			RegisterLocalClimbable(_capturedPitons[i]);

		_capturedPitons.Clear();
	}

	/// <summary>
	/// 添加玩家正在抓握的攀爬物到抓握列表
	/// </summary>
	public void OnLocalHandholdGrabbed(NetworkedClimable identity) {
		if (identity == null || _localHandhold.ContainsKey(identity.NetworkId)) return;
		// 若已存在则不重复添加
		for (int i = 0; i < _holdingList.Count; i++)
			if (_holdingList[i].Identity == identity) return;
		_holdingList.Add((identity, Time.time));
	}

	/// <summary>
	/// 放开抓握并通知所有者松动
	/// </summary>
	public void OnLocalHandholdReleased(NetworkedClimable identity) {
		if (identity == null || _localHandhold.ContainsKey(identity.NetworkId)) return;

		for (int i = _holdingList.Count - 1; i >= 0; i--) {
			if (_holdingList[i].Identity == identity) {
				// 当最后一只手放开时, 结算并发送最后的时间差, 然后移除
				if (_handsField(identity.Handhold)?.Count == 0) {
					float deltaTime = Time.time - _holdingList[i].LastTime;
					SendWeaken(identity, deltaTime);
					_holdingList.RemoveAt(i);
				}
				break;
			}
		}
	}

	/// <summary>
	/// 创建拔出物并触发拔出请求/广播
	/// </summary>
	public static void CreateBreakObject(GameObject gameObject, CL_Handhold handhold) {
		if (TryGetNetworkIdentity(handhold, out var identity))
			Instance?._globalPersistentTable.Remove(identity.NetworkId);
		Instance?.SendBreakRequest(gameObject, handhold);
	}

	#endregion

	#region[API]

	/// <summary>
	/// 处理收到的攀爬物同步数据包
	/// </summary>
	[MPPacketHandler(PacketType.ClimbableSync)]
	public static void HandlePitonState(IDType senderId, DataReader reader) {
		var module = Instance;
		if (module == null || !module.IsEnabled) return;

		var action = (PitonSyncAction)reader.Get<byte>();
		if (action != PitonSyncAction.Update) MPMain.LogDebug(action.ToString());
		try {
			switch (action) {
				case PitonSyncAction.Create:
					module.HandleCreate(senderId, reader);
					break;
				case PitonSyncAction.Update:
					module.HandleUpdate(reader);
					break;
				case PitonSyncAction.Remove:
					module.HandleRemove(reader);
					break;
				case PitonSyncAction.HammerIn:
					module.HandleHammerIn(reader);
					break;
				case PitonSyncAction.Weaken:
					module.HandleWeaken(reader);
					break;
				case PitonSyncAction.BreakRequest:
					module.HandlePitonBreakRequest(reader);
					break;
				case PitonSyncAction.Break:
					module.HandlePitonBreak(reader);
					break;
				case PitonSyncAction.CreateChunkRequest:
					module.HandleChunkRequest(senderId);
					break;
				case PitonSyncAction.CreateChunk:
					module.HandleCreateChunk(reader);
					break;
			}
		} catch (Exception ex) {
			MPMain.LogError($"Failed to apply {action}: {ex}");
		}
	}

	/// <summary>
	/// 以存在投射物注册接口
	/// </summary>
	public bool RegisterExistingObject(GameObject root, NetworkObjectId networkId, bool isRemote, bool broadcast) {
		if (!MPCore.IsReady || !IsEnabled || ApplyingRemoteState || root == null) return false;
		var handhold = root.GetComponent<CL_Handhold>() ?? root.GetComponentInChildren<CL_Handhold>(true);
		if (handhold == null) return false;
		if (root.TryGetComponent<NetworkedClimable>(out var existing)) {
			// 防止重复注册
			if (existing.HasOwner) return true;
		} else existing = root.AddComponent<NetworkedClimable>();
		// 重设数据
		existing.data.NetworkId = networkId;
		existing.data.prefabKey = MPUtil.CleanCloneName(root.name);
		existing.RememberState();
		if (!isRemote) _localHandhold[networkId] = existing;
		else _remoteHandhold[networkId] = existing;
		_globalPersistentTable[networkId] = existing.data;
		// 普通本地创建才需要单独广播 Climbable Create
		// Grapple 转换由 GrappleLatched 事件负责通知远端
		if (!isRemote && broadcast) BroadcastCreate(existing);
		return true;
	}

	/// <summary>
	/// 明确的非场景卸载导致销毁的调用
	/// </summary>
	public void OnNetworkedClimableDestroyed(NetworkedClimable identity) {
		// OnDestroy 阶段避免使用 UnityEngine.Object 的重载 null 判断
		if (ReferenceEquals(identity, null) || ApplyingRemoteState) return;
		var networkId = identity.NetworkId;
		BroadcastRemove(networkId);
	}

	#endregion

	#region[协程与分帧同步]

	/// <summary>
	/// 由 WorldSyncManager 每帧调用
	/// </summary>
	public void SyncUpdate(float deltaTime) {
		if (!IsEnabled) {
			ResetSweepState();
			return;
		}
		bool canSync = MPCore.CanSync;
		// 空闲阶段: 累加定时器, 等待下一个同步周期到来
		if (!_isScanning && !_isSweeping) {
			_timer += deltaTime;
			if (_timer >= PeriodicUpdateInterval) {
				_timer = Mathf.Max(0f, _timer - PeriodicUpdateInterval);
				// 开启新一轮的全局扫描
				StartNewScanCycle();
				// 手持攀爬物拔出状态更新
				HoldWeaken();
			}
		}
		// 分帧扫描阶段: 每帧最多检查 _maxScanPerFrame 个攀爬物
		if (_isScanning) StepScan(canSync);
		// 发送阶段: 仅联机执行
		if (canSync && _isSweeping) FlushNextBatch();
		else if (!canSync && _isSweeping) {
			// 单机不需要保留待发送队列
			_isSweeping = false;
			_sweepIndex = 0;
			_sweepQueue.Clear();
		}
	}

	/// <summary>
	/// 开启新一轮同步, 拍照缓存当前所有本地攀爬物的 Key
	/// </summary>
	private void StartNewScanCycle() {
		_sweepQueue.Clear();
		_scanIndex = 0;
		_localKeysCache.Clear();

		_localKeysCache.AddRange(_localHandhold.Keys);
		if (_localKeysCache.Count > 0) _isScanning = true;
	}

	/// <summary>
	/// 开启新一轮同步, 扫描并收集所有需要同步的攀爬物
	/// </summary>
	private void StepScan(bool canSync) {
		int scannedThisFrame = 0;
		while (_scanIndex < _localKeysCache.Count && scannedThisFrame < _maxScanPerFrame) {
			NetworkObjectId networkId = _localKeysCache[_scanIndex];
			_scanIndex++;
			scannedThisFrame++;

			if (!_localHandhold.TryGetValue(networkId, out var identity) || identity == null) continue;
			if (identity.gameObject == null ||!identity.gameObject.activeInHierarchy) continue;
			if (!identity.HasMeaningfulChange )continue;
			// 单机和联机都更新状态基准及全局记录
			identity.RememberState();
			_globalPersistentTable[networkId] = identity.data;
			// 只有联机才需要进入发送队列
			if (canSync) _sweepQueue.Add(identity);
		}

		if (_scanIndex >= _localKeysCache.Count) {
			_isScanning = false;
			_localKeysCache.Clear();
			if (_sweepQueue.Count > 0) {
				_isSweeping = true;
				_sweepIndex = 0;
			}
		}
	}

	/// <summary>
	/// 连续分帧打包 单帧最多打包并发送 _maxSyncPerFrame 个攀爬物
	/// </summary>
	private void FlushNextBatch() {
		_batchBuffer.Clear();
		while (_sweepIndex < _sweepQueue.Count && _batchBuffer.Count < _maxSyncPerFrame) {
			var identity = _sweepQueue[_sweepIndex];
			_sweepIndex++;
			if (identity != null && identity.gameObject != null && identity.gameObject.activeInHierarchy)
				_batchBuffer.Add(identity);
		}

		if (_batchBuffer.Count > 0) BroadcastUpdate(_batchBuffer);

		if (_sweepIndex >= _sweepQueue.Count) {
			_isSweeping = false;
			_sweepQueue.Clear();
		}
	}

	/// <summary>
	/// 手持攀爬物拔出状态更新
	/// </summary>
	private void HoldWeaken() {
		float currentTime = Time.time;
		// 倒序 for 循环: 允许直接原地修改元素以及安全执行 RemoveAt
		for (int i = _holdingList.Count - 1; i >= 0; i--) {
			var (identity, lastTime) = _holdingList[i];
			if (identity == null || identity.Handhold == null || _handsField(identity.Handhold)?.Count == 0) {
				_holdingList.RemoveAt(i);
				continue;
			}

			float deltaTime = currentTime - lastTime;
			_holdingList[i] = (identity, currentTime);
			SendWeaken(identity, deltaTime);
		}
	}

	/// <summary>
	/// 分帧向客户端补发攀爬物表
	/// </summary>
	private IEnumerator SendCreateChunksRoutine(IDType clientId) {
		List<ClimbableData> itemsToSend = new(_globalPersistentTable.Values);
		int index = 0;
		while (index < itemsToSend.Count) {
			int count = Mathf.Min(ChunkItemsPerFrame, itemsToSend.Count - index);
			var writer = GetWriter(MPSteamworks.UserSteamId, clientId, PacketType.ClimbableSync);
			writer.Put((byte)PitonSyncAction.CreateChunk);
			writer.Put((ushort)count);
			for (int i = 0; i < count; i++) writer.Write(itemsToSend[index + i]);
			MPSteamworks.Instance.SendToPeer(clientId, writer, SendType.Reliable);
			index += count;
			yield return null;
		}
		_sendRoutines.Remove(clientId);
	}

	#endregion

	#region[对象生成]

	/// <summary>
	/// 注册本地可攀爬对象并广播 Create
	/// </summary>
	private void RegisterLocalClimbable(GameObject piton) {
		var root = GetClimbableRoot(piton);
		if (root == null) return;

		var identity = GetOrCreateIdentity(root);
		if (!identity.HasOwner) {
			identity.data.NetworkId = new NetworkObjectId(root.gameObject.GetInstanceID());
			identity.data.prefabKey = MPUtil.CleanCloneName(root.name);
			identity.RememberState();
		}

		_localHandhold[identity.NetworkId] = identity;
		_globalPersistentTable[identity.NetworkId] = identity.data;

		BroadcastCreate(identity);
	}

	/// <summary>
	/// 获取可攀爬对象的根节点
	/// </summary>
	private GameObject GetClimbableRoot(GameObject obj) {
		if (obj == null) return null;

		var levelRoot = WorldLoader.initialized ? WorldLoader.GetCurrentLevelParentRoot() : null;
		var current = obj.transform;
		while (current.parent != null && current.parent != levelRoot) {
			current = current.parent;
		}

		return current.gameObject;
	}

	/// <summary>
	/// 重建投射物
	/// </summary>
	private NetworkedClimable InstantiateClimbable(ref ClimbableData data) {
		// 已存在则更新状态
		if (_remoteHandhold.TryGetValue(data.NetworkId, out var existing) && existing != null) {
			existing.BindData(data);
			return existing;
		}
		var prefab = MPAssetManager.GetHandholdPrefab(data.prefabKey);
		if (prefab == null) {
			MPMain.LogError($"[MP ClimbableSync] Could not resolve prefab '{data.prefabKey}' for {data.NetworkId}.");
			return null;
		}
		var climbableObject = Object.Instantiate(prefab, data.position, data.rotation);
		TryAddPlacedObjectToLevel(climbableObject);
		// 无主投射物不创建组件
		if (data.NetworkId.Ownership == NetworkOwnership.None) return null;
		// 创建并绑定数据
		var identity = GetOrCreateIdentity(climbableObject);
		identity.BindData(data);
		_remoteHandhold[data.NetworkId] = identity;
		return identity;
	}

	/// <summary>
	/// 通过数据创建或更新远程攀爬物
	/// </summary>
	private void CreateNetworkClimbable(ref ClimbableData data) {
		var identity = InstantiateClimbable(ref data);
		if (identity != null) _globalPersistentTable[data.NetworkId] = identity.data;
	}

	/// <summary>
	/// 地图重置后重新构建所有攀爬物
	/// </summary>
	private IEnumerator RebuildClimbable() {
		yield return null;
		yield return new WaitUntil(() => WorldLoader.isLoaded || WorldLoader.instance == null);
		yield return null;

		var snapshot = new List<ClimbableData>(_globalPersistentTable.Values);
		for (int i = 0; i < snapshot.Count; i++) {
			var item = snapshot[i];
			InstantiateClimbable(ref item);
		}
	}

	#endregion

	#region[组件双向映射注册]

	public static void RegisterLookup(CL_Handhold handhold, NetworkedClimable identity) {
		if (handhold != null && identity != null) _handholdLookup[handhold] = identity;
	}

	public static void UnregisterLookup(CL_Handhold handhold) {
		if (handhold != null) _handholdLookup.Remove(handhold);
	}

	public static bool TryGetNetworkIdentity(CL_Handhold handhold, out NetworkedClimable identity) {
		return _handholdLookup.TryGetValue(handhold, out identity);
	}

	#endregion

	#region[网络数据发送]

	/// <summary>
	/// 广播可攀爬物被创建
	/// 接收函数: <see cref="HandleCreate"/>
	/// </summary>
	public void BroadcastCreate(NetworkedClimable identity) {
		if (!MPCore.CanSync || identity == null || !identity.IsOwnedByMe) return;
		identity.RememberState();
		_globalPersistentTable[identity.NetworkId] = identity.data;

		var writer = GetWriter(MPSteamworks.UserSteamId, MPProtocol.BroadcastId, PacketType.ClimbableSync);
		writer.Put((byte)PitonSyncAction.Create);
		writer.Write(identity.data);
		MPSteamworks.Instance.Broadcast(writer, SendType.Reliable);
	}

	/// <summary>
	/// 周期性广播攀爬物状态变化
	/// 接收函数: <see cref="HandleUpdate"/>
	/// </summary>
	public void BroadcastUpdate(List<NetworkedClimable> batch) {
		if (!IsEnabled || batch == null || batch.Count == 0) return;

		var writer = GetWriter(MPSteamworks.UserSteamId, MPProtocol.BroadcastId, PacketType.ClimbableSync);
		writer.Put((byte)PitonSyncAction.Update);
		writer.Put((byte)batch.Count);

		for (int i = 0; i < batch.Count; i++) {
			var identity = batch[i];
			identity.RememberState();
			_globalPersistentTable[identity.NetworkId] = identity.data;

			writer.Put(identity.OwnerId);
			writer.Put(identity.InstanceId);
			writer.Put(identity.data.position);
			writer.Put(identity.data.rotation);
			writer.Put(identity.data.secureAmount);
			writer.Put(identity.data.secure);
		}

		MPSteamworks.Instance.Broadcast(writer, SendType.Unreliable | SendType.NoNagle);
	}

	/// <summary>
	/// 广播本地攀爬物失效/移除
	/// 接收函数: <see cref="HandleRemove"/>
	/// </summary>
	public void BroadcastRemove(NetworkObjectId networkId) {
		// 先清理本地记录, 避免重复销毁回调或后续 Chunk 补发重新生成该对象
		_localHandhold.Remove(networkId);
		_globalPersistentTable.Remove(networkId);
		_remoteHandhold.Remove(networkId);
		// 地图切换, 断开连接或应用远程状态时只清理本地记录, 不发送网络包
		if (!MPCore.CanSync || !IsEnabled || ApplyingRemoteState) return;

		var writer = GetWriter(MPSteamworks.UserSteamId, MPProtocol.BroadcastId, PacketType.ClimbableSync);
		writer.Put((byte)PitonSyncAction.Remove);
		writer.Put(networkId.OwnerId);
		writer.Put(networkId.InstanceId);

		MPSteamworks.Instance.Broadcast(writer, SendType.Reliable);
	}

	/// <summary>
	/// 岩钉被拔出后: 非创建者发送拔出请求; 创建者生成掉落物并广播拔出
	/// 接收函数: <see cref="HandlePitonBreakRequest"/>
	/// </summary>
	public void SendBreakRequest(GameObject gameObject, CL_Handhold handhold) {
		if (!MPCore.CanSync || ApplyingRemoteState || handhold == null || gameObject == null) return;
		if (!TryGetNetworkIdentity(handhold, out var identity)) return;
		// 非创建者
		if (!_localHandhold.ContainsKey(identity.NetworkId) || identity.OwnerId != MPSteamworks.UserSteamId) {
			if (gameObject.TryGetComponent<Item_Object>(out _))
				_breakItemObject.Add((identity.NetworkId, gameObject));

			var writer = GetWriter(MPSteamworks.UserSteamId, identity.OwnerId, PacketType.ClimbableSync);
			writer.Put((byte)PitonSyncAction.BreakRequest);
			writer.Put(identity.OwnerId);
			writer.Put(identity.InstanceId);
			MPSteamworks.Instance.SendToPeer(identity.OwnerId, writer, SendType.Reliable);
		} else {
			// 生成同步掉落物
			if (gameObject.TryGetComponent<Item_Object>(out var itemObject))
				DroppedItemModule.Instance.SyncAndBroadcast(itemObject);
			BroadcastBreak(identity);
		}
	}

	/// <summary>
	/// 创建者广播拔出并清理记录
	/// 接收函数: <see cref="HandlePitonBreak"/>
	/// </summary>
	public void BroadcastBreak(NetworkedClimable identity) {
		if (identity == null) return;
		var id = identity.NetworkId;

		var writer = GetWriter(MPSteamworks.UserSteamId, MPProtocol.BroadcastId, PacketType.ClimbableSync);
		writer.Put((byte)PitonSyncAction.Break);
		writer.Put(id.OwnerId);
		writer.Put(id.InstanceId);
		MPSteamworks.Instance.Broadcast(writer, SendType.Reliable);

		_localHandhold.Remove(id);
		_globalPersistentTable.Remove(id);
	}

	/// <summary>
	/// 向创建者发送锤击/加固后的攀爬物状态
	/// 接收函数: <see cref="HandleHammerIn"/>
	/// </summary>
	public void SendHammerIn(CL_Handhold handhold, float amount) {
		if (!TryGetNetworkIdentity(handhold, out var identity) || identity == null || !identity.HasOwner) return;
		// 无论归属谁, 本地锤击后都先刷新结构体快照与全局持久化表
		identity.RememberState();
		_globalPersistentTable[identity.NetworkId] = identity.data;
		if (!MPCore.CanSync || ApplyingRemoteState || _localHandhold.ContainsKey(identity.NetworkId)) return;
		var writer = GetWriter(MPSteamworks.UserSteamId, identity.OwnerId, PacketType.ClimbableSync);
		writer.Put((byte)PitonSyncAction.HammerIn);
		writer.Put(identity.NetworkId.OwnerId);
		writer.Put(identity.NetworkId.InstanceId);
		writer.Put(amount);
		MPSteamworks.Instance.SendToPeer(identity.OwnerId, writer, SendType.Reliable);
	}

	/// <summary>
	/// 客机向主机请求攀爬物表
	/// 接收函数: <see cref="HandleChunkRequest"/>
	/// </summary>
	public void SendChunkRequest() {
		if (MPSteamworks.IsHost || !IsEnabled) return;
		var writer = GetWriter(MPSteamworks.UserSteamId, MPSteamworks.Instance.HostSteamId, PacketType.ClimbableSync);
		writer.Put((byte)PitonSyncAction.CreateChunkRequest);
		MPSteamworks.Instance.SendToHost(writer, SendType.Reliable);
	}

	/// <summary>
	/// 客机告知创建者攀爬物松动
	/// 接收函数: <see cref="HandleWeaken"/>
	/// </summary>
	public void SendWeaken(NetworkedClimable identity, float weakenTime) {
		if (identity == null) return;
		// 刷新结构体快照与全局持久化表
		identity.RememberState();
		_globalPersistentTable[identity.NetworkId] = identity.data;
		if (identity.IsOwnedByMe) return;
		var writer = GetWriter(MPSteamworks.UserSteamId, identity.OwnerId, PacketType.ClimbableSync);
		writer.Put((byte)PitonSyncAction.Weaken);
		writer.Put(identity.NetworkId.OwnerId);
		writer.Put(identity.NetworkId.InstanceId);
		writer.Put(weakenTime);
		MPSteamworks.Instance.SendToPeer(identity.OwnerId, writer, SendType.Reliable);
	}

	#endregion

	#region[网络数据处理]

	/// <summary>
	/// 生成可攀爬物并应用状态
	/// 发送函数: <see cref="BroadcastCreate"/>
	/// </summary>
	public void HandleCreate(IDType senderId, DataReader reader) {
		var data = reader.Read<ClimbableData>();
		CreateNetworkClimbable(ref data);
	}

	/// <summary>
	/// 物品在生成端的更新数据
	/// 发送函数: <see cref="BroadcastUpdate"/>
	/// </summary>
	public void HandleUpdate(DataReader reader) {
		byte count = reader.Get<byte>();
		ApplyingRemoteState = true;
		try {
			for (int i = 0; i < count; i++) {
				IDType ownerId = reader.Get<IDType>();
				int instanceId = reader.Get<int>();
				Vector3 position = reader.Get<Vector3>();
				Quaternion rotation = reader.Get<Quaternion>();
				float secureAmount = reader.Get<float>();
				bool secure = reader.GetBool();

				var networkId = new NetworkObjectId(ownerId, instanceId);

				if (_remoteHandhold.TryGetValue(networkId, out var identity) && identity != null) {
					ApplyState(identity, position, rotation, secureAmount, secure);
					_globalPersistentTable[networkId] = identity.data;
				} else if (_globalPersistentTable.TryGetValue(networkId, out var record)) {
					record.BindData(position, rotation, secureAmount, secure);
					_globalPersistentTable[networkId] = record;
				}
			}
		} finally {
			ApplyingRemoteState = false;
		}
	}

	/// <summary>
	/// 物品在生成端被关闭 接收端 删除记录 并 停止更新
	/// 发送函数: <see cref="BroadcastRemove"/>
	/// </summary>
	public void HandleRemove(DataReader reader) {
		IDType ownerId = reader.Get<IDType>();
		int instanceId = reader.Get<int>();
		var networkId = new NetworkObjectId(ownerId, instanceId);

		// 先移除映射,再销毁远程副本,其 OnDestroy 会因 IsOwnedByMe == false 而跳过广播.
		NetworkedClimable? identity = null;
		if (_remoteHandhold.Remove(networkId, out var remote)) identity = remote;
		else if (_localHandhold.Remove(networkId, out var local)) identity = local;

		_globalPersistentTable.Remove(networkId);

		ApplyingRemoteState = true;
		try {
			if (identity != null && identity.gameObject != null) {
				// 对象可能仍被玩家抓握, 销毁前先释放所有手部引用
				if (identity.Handhold != null) {
					var hands = _handsField(identity.Handhold);
					while (hands?.Count > 0) hands[0].DropHand();
				}
				Object.Destroy(identity.gameObject);
			}
		} finally {
			ApplyingRemoteState = false;
		}
	}

	/// <summary>
	/// 应用锤入
	/// 发送函数: <see cref="SendHammerIn"/>
	/// </summary>
	public void HandleHammerIn(DataReader reader) {
		IDType ownerId = reader.Get<IDType>();
		int instanceId = reader.Get<int>();
		var networkId = new NetworkObjectId(ownerId, instanceId);
		float amount = reader.Get<float>();

		if (!_localHandhold.TryGetValue(networkId, out var identity) || identity == null || identity.Handhold == null) return;

		ApplyingRemoteState = true;
		try {
			// 应用加固状态
			identity.Handhold.HammerIn(amount);
			identity.RememberState();
			_globalPersistentTable[networkId] = identity.data;
		} finally {
			ApplyingRemoteState = false;
		}
	}

	/// <summary>
	/// 非所有者 销毁对应岩钉 回收掉落物
	/// 发送函数: <see cref="BroadcastBreak"/>
	/// </summary>
	public void HandlePitonBreak(DataReader reader) {
		IDType ownerId = reader.Get<IDType>();
		int instanceId = reader.Get<int>();
		var networkId = new NetworkObjectId(ownerId, instanceId);
		// 回收非同步掉落物
		for (int i = _breakItemObject.Count - 1; i >= 0; i--) {
			if (_breakItemObject[i].id == networkId) {
				if (_breakItemObject[i].obj != null) Object.Destroy(_breakItemObject[i].obj);
				_breakItemObject.RemoveAt(i);
			}
		}
		// 销毁并松手
		if (_remoteHandhold.TryGetValue(networkId, out var identity) && identity != null) {
			if (identity.gameObject != null) {
				if (identity.Handhold != null) {
					var hands = _handsField(identity.Handhold);
					while (hands?.Count > 0) hands[0].DropHand();
				}
				Object.Destroy(identity.gameObject);
			}
		}

		_remoteHandhold.Remove(networkId);
		_globalPersistentTable.Remove(networkId);
	}

	/// <summary>
	/// 所有者销毁对应攀爬物 回收掉落物 广播销毁
	/// 发送函数: <see cref="SendBreakRequest"/>
	/// </summary>
	public void HandlePitonBreakRequest(DataReader reader) {
		IDType ownerId = reader.Get<IDType>();
		int instanceId = reader.Get<int>();
		var networkId = new NetworkObjectId(ownerId, instanceId);

		if (!_localHandhold.TryGetValue(networkId, out var identity) || identity == null) {
			_globalPersistentTable.Remove(networkId);
			return;
		}

		if (identity.gameObject != null && identity.Handhold != null) {
			var handhold = identity.Handhold;
			// 松手
			var hands = _handsField(handhold);
			while (hands?.Count > 0) hands[0].DropHand();
			// 生成同步掉落物
			if (handhold.breakObject != null) {
				var breakObj = Object.Instantiate(handhold.breakObject, handhold.transform.position, handhold.transform.rotation);
				if (breakObj.TryGetComponent<Item_Object>(out var itemObject))
					DroppedItemModule.Instance.SyncAndBroadcast(itemObject);
			}
			// 广播销毁
			BroadcastBreak(identity);
			Object.Destroy(identity.gameObject);
		} else {
			_localHandhold.Remove(networkId);
			_globalPersistentTable.Remove(networkId);
		}
	}

	/// <summary>
	/// 客机接收并批量实例化主机补发的攀爬物 Chunk 包
	/// 发送函数: <see cref="SendCreateChunksRoutine"/>
	/// </summary>
	public void HandleCreateChunk(DataReader reader) {
		ushort count = reader.Get<ushort>();
		for (int i = 0; i < count; i++) {
			var data = reader.Read<ClimbableData>();
			CreateNetworkClimbable(ref data);
		}
	}

	/// <summary>
	/// 处理客机的已生成攀爬物请求 (仅主机执行)
	/// 发送函数: <see cref="SendChunkRequest"/>
	/// </summary>
	public void HandleChunkRequest(IDType senderId) {
		if (!MPCore.CanSync || !MPSteamworks.IsHost || WorldSyncManager.Instance == null) return;
		if (senderId == 0 || senderId == MPSteamworks.UserSteamId) return;

		if (_sendRoutines.TryGetValue(senderId, out var existing) && existing != null)
			WorldSyncManager.Instance.StopCoroutine(existing);
		_sendRoutines[senderId] = WorldSyncManager.Instance.StartCoroutine(SendCreateChunksRoutine(senderId));
	}

	/// <summary>
	/// 接收客机拔松/拉拽通知, 同步降低加固值与产生前向偏移位移
	/// 发送函数: <see cref="SendWeaken"/>
	/// </summary>
	public void HandleWeaken(DataReader reader) {
		IDType ownerId = reader.Get<IDType>();
		int instanceId = reader.Get<int>();
		var networkId = new NetworkObjectId(ownerId, instanceId);
		float weakenTime = reader.Get<float>();

		if (!_localHandhold.TryGetValue(networkId, out var identity) || identity == null) return;
		var handhold = identity.Handhold;
		// 已经彻底加固的不可拔松
		if (handhold == null || handhold.secure) return;
		// 应用拔松状态
		ApplyingRemoteState = true;
		try {
			handhold.secureAmount -= weakenTime * 0.115f;
			float moveDistance = weakenTime * 0.05f;
			Vector3 moveVector = handhold.transform.forward * moveDistance;

			var softParent = _softParentField(handhold);
			if (softParent != null) softParent.SoftMove(moveVector);
			else handhold.transform.position += moveVector;
			_offsetAmountField(handhold) += moveDistance;

			identity.RememberState();
			_globalPersistentTable[networkId] = identity.data;
			// 若加固值归零/小于0, 触发断裂与拔出广播
			if (handhold.secureAmount < 0f) {
				var hands = _handsField(handhold);
				while (hands?.Count > 0) hands[0].DropHand();
				// 生成同步掉落物
				if (handhold.breakObject != null) {
					var breakObj = Object.Instantiate(handhold.breakObject, handhold.transform.position, handhold.transform.rotation);
					if (breakObj.TryGetComponent<Item_Object>(out var itemObject))
						DroppedItemModule.Instance.SyncAndBroadcast(itemObject);
				}
				BroadcastBreak(identity);
				Object.Destroy(handhold.gameObject);
			}
		} finally {
			ApplyingRemoteState = false;
		}
	}

	private void ApplyState(NetworkedClimable identity, Vector3 position, Quaternion rotation,
		float secureAmount, bool secure) {
		identity.transform.SetPositionAndRotation(position, rotation);

		var handhold = identity.Handhold;
		if (handhold != null) {
			handhold.Initialize();
			handhold.secureAmount = secureAmount;
			handhold.secure = secure;
		}

		identity.data.BindData(position, rotation, secureAmount, secure);
	}

	#endregion

	#region[工具函数]

	/// <summary>
	/// 判断投射物是否由本地玩家发射
	/// </summary>
	private bool IsLocalProjectile(Projectile projectile) {
		var localPlayer = ENT_Player.GetPlayer();
		if (projectile == null || localPlayer == null) return false;
		return _sourceEntityField(projectile) == localPlayer;
	}

	/// <summary>
	/// 将远程生成的可攀爬对象注册到当前关卡的PlacedObject列表
	/// 这样游戏内部系统可以正常识别它 在关卡关闭时关闭攀爬对象
	/// </summary>
	private void TryAddPlacedObjectToLevel(GameObject climbableObject) {
		if (!WorldLoader.initialized || climbableObject == null) return;
		try {
			var level = WorldLoader.GetClosestLevelToPosition(climbableObject.transform.position).GetLevel();
			if (level != null) {
				climbableObject.transform.SetParent(level.GetParentRoot());
				_addPlacedObjectMethod(level, climbableObject);
			}
		} catch (Exception e) {
			MPMain.LogWarning($"[MP ClimbableSync] Could not register remote climbable as placed object: {e.Message}");
		}
	}

	/// <summary>
	/// 获取或创建NetworkedPiton组件
	/// </summary>
	private NetworkedClimable GetOrCreateIdentity(GameObject obj) {
		return obj.GetComponent<NetworkedClimable>() ?? obj.AddComponent<NetworkedClimable>();
	}

	#endregion
}