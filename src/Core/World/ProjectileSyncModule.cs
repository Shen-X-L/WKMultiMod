using HarmonyLib;
using Steamworks.Data;
using System;
using System.Collections.Generic;
using UnityEngine;
using WKMPMod.Asset;
using WKMPMod.Components;
using WKMPMod.Core;
using WKMPMod.Data;
using WKMPMod.NetWork;
using static Patch_Projectile;
using static Projectile;
using static WKMPMod.Data.MPWriterPool;

namespace WKMPMod.World;

/// <summary>
/// 投射物同步操作类型
/// </summary>
public enum ProjectileSyncAction : byte {
	Initialize,         // 投射物创建: 仅普通投射物被HOOK
	Ricochet,           // 投射物弹射
	CreateHitEffect,    // 投射物命中: 创建效果
	ParentHitItem,      // 投射物命中: 创建物品
	OnDestroy,          // 投射物销毁: 仅非普通投射物有销毁信号
	GrappleCreate,      // 抓钩创建: 仅抓钩被HOOK
	GrappleState,       // 抓钩状态转移
	GrappleLatched,     // 抓钩锁定: 抓钩钻头和手柄合并, 并转为Climbable接管
	MotionState,        // 矛|回旋镖 状态转移
	MotionSnapshot,     // 矛|回旋镖|追踪投射物 位置状态: 每帧更新的位置数据
}

/// <summary>
/// <para>
/// 普通投射物 状态机(实际不存在)信号:
/// <list type="bullet">
///   <item>Initialize: 初始化创建投射物</item>
///   <item>Richochet: 投射物弹射, 矫正坐标</item>
///   <item>CreateHitEffect: 投射物命中, 触发效果, 矫正坐标, 速度设0, 切换为Hit</item>
/// </list>
/// </para>
/// <para>
/// 钻头 状态机信号:
/// <list type="bullet">
///   <item>GrappleCreate: 通过额外数据初始化创建投射物</item>
///   <item>Richochet: 投射物弹射, 矫正坐标</item>
///   <item>CreateHitEffect: 投射物命中, 触发效果, 矫正坐标, 速度设0</item>
///   <item>GrappleRecalling: 状态切换为 Recalling</item>
///   <item>GrappleHasHit: 状态切换为 HasHit</item>
///   <item>GrappleDropHand: 状态切换为 DropHand</item>
///   <item>GrappleLatched: 状态切换为 Attached, 通知 ClimbableSyncModule 将其移交控制</item>
///   <item>OnDestroy: 钻头回收, 进行销毁</item>
/// </list>
/// </para>
/// <para>
/// 矛|剪刀 状态机信号:
/// <list type="bullet">
///   <item>Initialize: 初始化创建</item>
///   <item>Richochet: 弹射, 矫正坐标</item>
///   <item>CreateHitEffect: (仅矛可用)命中, 触发效果, 矫正坐标, 速度设0, 切换为 HasHit</item>
///   <item>StartReturn: 开始返回, 切换为 Recalling, 位置由 NetPro 组件坐标更新</item>
///   <item>OnDestroy: 回收, 进行销毁</item>
/// </list>
/// </para>
/// </summary>
public class ProjectileSyncModule : Singleton<ProjectileSyncModule>, ISyncModule {

	#region[ISyncModule接口实现]

	public string ModuleName => "ProjectileSync";

	public bool IsEnabled { get; set; } = true;

	public void OnResetMap() {
		// 远程投射物由本模块创建 需要主动销毁
		var remoteProjectiles = new List<Projectile>(_remoteProjectileDic.Values);

		_remoteProjectileDic.Clear();
		_remoteProjectile.Clear();
		_snapshotProjectile.Clear();
		_cleanupKeys.Clear();

		_cleanupCountdown = 0;

		foreach (var projectile in remoteProjectiles) 
			if (projectile != null) UnityEngine.Object.Destroy(projectile.gameObject);
	}

	public void OnChangeMap() {
		OnResetMap();
	}

	public void OnLeave() {
		OnResetMap();
	}

	public void OnEnd() {
		OnResetMap();
	}

	#endregion

	#region[字段和属性]

	/// <summary>
	/// 正在应用远程投射物状态
	/// 用于避免远程实例初始化时触发本地广播
	/// </summary>
	public bool ApplyingRemoteState { get; private set; }

	/// <summary>
	/// 远程投射物.
	/// Key = (OwnerId, Owner 进程内的 InstanceID)
	/// </summary>
	private readonly Dictionary<NetworkObjectId, Projectile> _remoteProjectileDic = new();

	/// <summary>
	/// 远程投射物集合:
	/// - 存在: 远程投射物, 不执行本地碰撞检测
	/// - 不存在: 本地投射物, 允许碰撞检测及广播事件
	/// </summary>
	private readonly HashSet<Projectile> _remoteProjectile = new();

	/// <summary>
	/// 本地无法靠简单路径模拟同步的投射物, 需要进行帧快照广播
	/// </summary>
	private readonly HashSet<NetworkedProjectile> _snapshotProjectile = new();

	/// <summary>
	/// 定期清理时复用的 Key 列表.
	/// </summary>
	private readonly List<NetworkObjectId> _cleanupKeys = new();

	/// <summary>
	/// 清理计数, 为0时触发清理, 清理后重置为10, 以避免频繁清理
	/// </summary>
	private byte _cleanupCountdown;

	// 在命中效果创建期间记录当前触发的远程投射物
	private (NetworkObjectId identity, Projectile projectile) _createHitEffectProjectile;

	#endregion

	#region[分帧快照控制]

	private const float SNAPSHOT_INTERVAL = 0.05f;
	private int _maxScanPerFrame = 50;
	private int _maxSyncPerFrame = 10;
	private float _snapshotTimer = 0f;

	private bool _isScanning = false;
	private int _scanIndex = 0;

	private bool _isSweeping = false;
	private int _sweepIndex = 0;

	private readonly List<NetworkedProjectile> _sweepQueue = new();
	private readonly List<NetworkedProjectile> _batchBuffer = new();
	private readonly List<NetworkedProjectile> _localSnapshotCache = new();
	private readonly List<NetworkedProjectile> _pendingRemoveSnapshots = new();

	private void ResetSweepState() {
		_snapshotTimer = 0f;
		_isScanning = false;
		_scanIndex = 0;
		_isSweeping = false;
		_sweepIndex = 0;
		_sweepQueue.Clear();
		_batchBuffer.Clear();
		_localSnapshotCache.Clear();
		_pendingRemoveSnapshots.Clear();
	}

	#endregion

	#region[分帧更新]

	public void SyncUpdate(float deltaTime) {
		if (!MPCore.CanSync || !IsEnabled) {
			ResetSweepState();
		} else {
			// 空闲阶段: 累加定时器, 等待下一个同步周期到来
			if (!_isScanning && !_isSweeping) {
				_snapshotTimer += deltaTime;
				if (_snapshotTimer >= SNAPSHOT_INTERVAL) {
					_snapshotTimer = Mathf.Max(0f, _snapshotTimer - SNAPSHOT_INTERVAL);
					StartNewScanCycle();// 触发新一轮扫描
				}
			}
			if (_isScanning) StepScan();// 分帧扫描阶段
			if (_isSweeping) FlushNextBatch();// 分帧发送阶段
		}
		if (_remoteProjectileDic.Count == 0 && _remoteProjectile.Count == 0) return;
		if (_cleanupCountdown > 0) {
			_cleanupCountdown--;
			return;
		}
		// 清理已销毁的远程投射物
		_cleanupKeys.Clear();
		foreach (var pair in _remoteProjectileDic) if (pair.Value == null) _cleanupKeys.Add(pair.Key);
		foreach (var key in _cleanupKeys) _remoteProjectileDic.Remove(key);
		_remoteProjectile.RemoveWhere(p => p == null);
		_cleanupCountdown = 10;
	}

	/// <summary>
	/// 开启新一轮同步, 拍照缓存当前所有需要更新的投射物
	/// </summary>
	private void StartNewScanCycle() {
		_sweepQueue.Clear();
		_scanIndex = 0;
		_localSnapshotCache.Clear();
		// 添加需更新投射物ID快照
		foreach (var identity in _snapshotProjectile) 
			if (identity != null) _localSnapshotCache.Add(identity);
		
		if (_localSnapshotCache.Count > 0) _isScanning = true;
	}

	/// <summary>
	/// 扫描并收集所有需要更新位置的本地投射物
	/// </summary>
	private void StepScan() {
		int scannedThisFrame = 0;
		// 逐个检查, 检查数量达到上限 _maxScanPerFrame 或 遍历完列表 时停下
		while (_scanIndex < _localSnapshotCache.Count && scannedThisFrame < _maxScanPerFrame) {
			var identity = _localSnapshotCache[_scanIndex];
			_scanIndex++;
			scannedThisFrame++;
			// 引用失效 || 其他情况的投射物不可用 收集到删除快照
			if (identity == null || identity.projectile == null || identity.gameObject == null
				|| !identity.gameObject.activeInHierarchy || identity.IsStateReplica) {
				_pendingRemoveSnapshots.Add(identity);
				continue;
			}
			// 变化检测 更新收集
			if (identity.ShouldBroadcastSnapshot && identity.HasMeaningfulChange) _sweepQueue.Add(identity);
		}
		// 统一清理本轮检查到的失效对象
		if (_pendingRemoveSnapshots.Count > 0) {
			for (int i = 0; i < _pendingRemoveSnapshots.Count; i++) {
				var invalid = _pendingRemoveSnapshots[i];
				if (invalid != null) _snapshotProjectile.Remove(invalid);
			}
			_pendingRemoveSnapshots.Clear();
		}
		// 检查是否已扫描完全部投射物
		if (_scanIndex >= _localSnapshotCache.Count) {
			_isScanning = false;
			_localSnapshotCache.Clear();
			// 状态机切换为发送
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
			if (identity != null && identity.projectile != null && identity.gameObject != null 
				&& identity.gameObject.activeInHierarchy) _batchBuffer.Add(identity);
		}
		// 广播更新包
		for (int i = 0; i < _batchBuffer.Count; i++) {
			var identity = _batchBuffer[i];
			identity.RememberSyncState();
			BroadcastMotionSync(identity, isStateTransition: false);
		}
		// 状态机切换
		if (_sweepIndex >= _sweepQueue.Count) {
			_isSweeping = false;
			_sweepQueue.Clear();
		}
	}

	#endregion

	#region[生命周期函数]

	static ProjectileSyncModule() {
		DataReader.Register<ProjectileData>(ProjectileData.Deserialize);
		DataWriter.Register<ProjectileData>(ProjectileData.Serialize);
	}

	#endregion

	#region[API]

	/// <summary>
	/// 接收投射物同步数据包
	/// </summary>
	[MPPacketHandler(PacketType.ProjectileSync)]
	public static void HandleProjectileState(IDType senderId, DataReader reader) {
		var module = Instance;
		if (module == null || !module.IsEnabled) return;

		var action = (ProjectileSyncAction)reader.Get<byte>();
		if (action != ProjectileSyncAction.MotionSnapshot) MPMain.LogDebug(action.ToString());
		try {
			switch (action) {
				case ProjectileSyncAction.Initialize:
					module.HandleInitialize(senderId, reader);
					break;
				case ProjectileSyncAction.Ricochet:
					module.HandleRicochet(senderId, reader);
					break;
				case ProjectileSyncAction.CreateHitEffect:
					module.HandleCreateHitEffect(senderId, reader);
					break;
				case ProjectileSyncAction.ParentHitItem:
					module.HandleParentHitItem(senderId, reader);
					break;
				case ProjectileSyncAction.OnDestroy:
					module.HandleOnDestroy(senderId, reader);
					break;
				case ProjectileSyncAction.GrappleCreate:
					module.HandleGrappleCreate(senderId, reader);
					break;
				case ProjectileSyncAction.GrappleState:
					module.HandleGrappleState(senderId, reader);
					break;
				case ProjectileSyncAction.GrappleLatched:
					module.HandleGrappleLatched(senderId, reader);
					break;
				case ProjectileSyncAction.MotionState:
				case ProjectileSyncAction.MotionSnapshot:
					module.HandleMotionSync(senderId, reader);
					break;
				default:
					MPMain.LogWarning($"[MP ProjectileSync] Unknown action: {action}");
					break;
			}
		} catch (Exception ex) {
			MPMain.LogError($"Failed to apply {action}: {ex}");
		}
	}

	#endregion

	#region[Projectile 一般投射物]

	#region[Hook 事件接入 接口]

	/// <summary>
	/// 本地投射物 Initialize 完成后调用
	/// </summary>
	public void OnInitialize(Projectile projectile) {
		if (projectile == null || ApplyingRemoteState || !IsEnabled
			|| !MPCore.CanSync || _remoteProjectile.Contains(projectile)) return;
		switch (projectile.GetType().Name) {
			// 变轨投射物
			case nameof(Projectile_Homing_Rocket):
			case nameof(Projectile_Homing):
			case nameof(Projectile_Boomerang):
			case nameof(Projectile_ReturnRebar):
				if (!projectile.TryGetComponent<NetworkedProjectile>(out var identity))
					identity = projectile.gameObject.AddComponent<NetworkedProjectile>();
				identity.InitializeLocal();
				_snapshotProjectile.Add(identity);
				BroadcastInitialize(projectile);
				break;
			// 抓钩由 OnGrappleCreate 处理
			case nameof(Projectile_Grapple): break;
			// 普通投射物
			case nameof(Projectile):
			default:
				BroadcastInitialize(projectile);
				break;
		}
	}

	/// <summary>
	/// 判断是否应该执行原版 CollisionCheck
	/// </summary>
	public bool CollisionCheck(Projectile projectile) => !_remoteProjectile.Contains(projectile);

	/// <summary>
	/// 反弹回调 本地反弹成功后进行通知
	/// </summary>
	public void OnRichochet(Projectile projectile) {
		if (projectile == null || ApplyingRemoteState || !IsEnabled
			|| !MPCore.CanSync || _remoteProjectile.Contains(projectile)) return;
		BroadcastRicochet(projectile);
	}

	/// <summary>
	/// 碰撞命中回调 本地命中成功后进行通知
	/// </summary>
	public void OnCreateHitEffect(Projectile projectile, ref RaycastHit hit, HitEffect effect) {
		if (projectile == null || ApplyingRemoteState || !IsEnabled
			|| !MPCore.CanSync || _remoteProjectile.Contains(projectile)) return;
		BroadcastCreateHitEffect(projectile, ref hit, projectile.customHitEffects.IndexOf(effect));
		if (projectile is Projectile_ReturnRebar rebar
			&& rebar.TryGetComponent<NetworkedProjectile>(out var identity)) {
			identity.SetState(ProjectileSyncState.HasHit);
		}
	}

	/// <summary>
	/// 捕获 投射物效果创建对象
	/// </summary>
	public void SaveHitEffect(Projectile pro, GameObject go) {
		if (pro == null || go == null) return;
		if (go.TryGetComponent<CL_Handhold>(out _)) {
			if (_remoteProjectile.Contains(pro)) {
				if (_createHitEffectProjectile.projectile == pro) {
					ClimbableSyncModule.Instance.RegisterExistingObject(
						go, _createHitEffectProjectile.identity, isRemote: true, broadcast: false);
				}
			} else {
				ClimbableSyncModule.Instance.RegisterExistingObject(
					go, new NetworkObjectId(pro.gameObject.GetInstanceID()), isRemote: false, broadcast: false);
			}
		}
	}

	/// <summary>
	/// 投射物销毁回调
	/// </summary>
	public void OnDestroy(NetworkedProjectile identity) {
		if (identity == null) return;
		_snapshotProjectile.Remove(identity);
		// 远程投射物销毁
		if (identity.IsStateReplica) {
			_remoteProjectileDic.Remove(identity.NetworkId);
			if (identity.projectile != null) _remoteProjectile.Remove(identity.projectile);
			return;
		}
		// 非同步情况
		if (ApplyingRemoteState || !IsEnabled || !MPCore.CanSync
			|| (identity.projectile != null && _remoteProjectile.Contains(identity.projectile))) return;
		// 本地投射物销毁广播
		BroadcastOnDestroy(identity);
	}

	/// <summary>
	/// 投射物命中物品创建
	/// </summary>
	public void OnParentHitItem(Projectile projectile, Item clone) {
		if (projectile == null || clone == null || ApplyingRemoteState
			|| !MPCore.CanSync || _remoteProjectile.Contains(projectile)) return;

		var dropObj = clone.GetDropObject(true);
		if (dropObj == null) return;

		DroppedItemModule.Instance?.NotifyLocalDrop(dropObj);
		BroadcastParentHitItem(projectile);
	}

	#endregion

	#region[网络数据发送]

	/// <summary>
	/// 广播投射物初始化
	/// 接收函数: <see cref="HandleInitialize"/>
	/// </summary>
	private void BroadcastInitialize(Projectile projectile) {
		var data = ProjectileData.CaptureProjectileData(projectile);
		var writer = GetWriter(MPSteamworks.UserSteamId, MPProtocol.BroadcastId, PacketType.ProjectileSync);
		writer.Put((byte)ProjectileSyncAction.Initialize);
		writer.Write(data);
		MPSteamworks.Instance.Broadcast(writer, SendType.Reliable);
	}

	/// <summary>
	/// 广播反弹后的状态
	/// 接收函数: <see cref="HandleRicochet"/>
	/// </summary>
	private void BroadcastRicochet(Projectile projectile) {
		var writer = GetWriter(MPSteamworks.UserSteamId, MPProtocol.BroadcastId, PacketType.ProjectileSync);
		writer.Put((byte)ProjectileSyncAction.Ricochet);
		writer.Put(projectile.gameObject.GetInstanceID());
		writer.Put(projectile.transform.position);
		writer.Put(projectile.transform.rotation);
		writer.Put(velocityField(projectile));
		writer.Put(bouncesField(projectile));
		MPSteamworks.Instance.Broadcast(writer, SendType.Reliable);
	}

	/// <summary>
	/// 广播创建效果终止碰撞
	/// 接收函数: <see cref="HandleCreateHitEffect"/>
	/// </summary>
	private void BroadcastCreateHitEffect(Projectile projectile, ref RaycastHit hit, int effectIndex) {
		var writer = GetWriter(MPSteamworks.UserSteamId, MPProtocol.BroadcastId, PacketType.ProjectileSync);
		writer.Put((byte)ProjectileSyncAction.CreateHitEffect);
		writer.Put(projectile.gameObject.GetInstanceID());
		writer.Put(projectile.transform.position);
		writer.Put(projectile.transform.rotation);
		writer.Put(projectile.destroyOnHit);
		writer.Put(hit.point);
		writer.Put(hit.normal);
		writer.Put(effectIndex);
		MPSteamworks.Instance.Broadcast(writer, SendType.Reliable);
	}

	/// <summary>
	/// 广播创建物品终止碰撞
	/// 接收函数: <see cref="HandleParentHitItem"/>
	/// </summary>
	private void BroadcastParentHitItem(Projectile projectile) {
		var writer = GetWriter(
			MPSteamworks.UserSteamId,
			MPProtocol.BroadcastId,
			PacketType.ProjectileSync);

		writer.Put((byte)ProjectileSyncAction.ParentHitItem);
		writer.Put(projectile.gameObject.GetInstanceID());

		MPSteamworks.Instance.Broadcast(writer, SendType.Reliable);
	}

	/// <summary>
	/// 广播物品销毁
	/// 接收函数: <see cref="HandleOnDestroy"/>
	/// </summary>
	private void BroadcastOnDestroy(NetworkedProjectile identity) {
		var writer = GetWriter(MPSteamworks.UserSteamId, MPProtocol.BroadcastId, PacketType.ProjectileSync);
		writer.Put((byte)ProjectileSyncAction.OnDestroy);
		writer.Put(identity.InstanceId);
		MPSteamworks.Instance.Broadcast(writer, SendType.Reliable);
	}

	#endregion

	#region[网络数据处理]

	/// <summary>
	/// 接收初始化远程投射物
	/// 发送函数: <see cref="BroadcastInitialize"/>
	/// </summary>
	private void HandleInitialize(IDType senderId, DataReader reader) {
		var data = reader.Read<ProjectileData>();
		var key = new NetworkObjectId(senderId, data.uniqueId);
		// 防止重复初始化
		if (_remoteProjectileDic.TryGetValue(key, out var existing)) {
			if (existing != null) return;
			_remoteProjectileDic.Remove(key);
		}
		// 获取预制体
		var prefab = MPAssetManager.GetProjectilePrefab(data.prefabName);
		if (prefab == null || !prefab.TryGetComponent<Projectile>(out var template)) {
			MPMain.LogError($"[MP ProjectileSync] Projectile prefab not found: {data.prefabName}");
			return;
		}
		// 设置标志位
		bool previousApplyingState = ApplyingRemoteState;
		ApplyingRemoteState = true;
		try {
			// 状态更新
			var projectile = UnityEngine.Object.Instantiate(template, data.position, data.rotation);
			projectile.gravity = data.gravity;
			projectile.airResistance = data.airResistance;
			projectile.SetVelocityMultiplier(data.velocityMultiplier);
			projectile.lifetime = data.lifetime;
			projectile.Initialize(Vector3.zero);
			velocityField(projectile) = data.velocity;
			projectile.lastPos = data.position;
			// 字典记录
			_remoteProjectile.Add(projectile);
			_remoteProjectileDic[key] = projectile;
			// 特化处理
			if (projectile is Projectile_ReturnRebar or Projectile_Boomerang or Projectile_Homing) {
				var identity = projectile.gameObject.AddComponent<NetworkedProjectile>();
				if (!identity.InitializeRemote(senderId, data.uniqueId)) {
					_remoteProjectile.Remove(projectile);
					_remoteProjectileDic.Remove(key);
					UnityEngine.Object.Destroy(projectile.gameObject);
				}
			}
		} finally {
			ApplyingRemoteState = previousApplyingState;
		}
	}

	/// <summary>
	/// 接收投射物方向变换, 状态更新 位置 角度 速度
	/// 发送函数: <see cref="BroadcastRicochet"/>
	/// </summary>
	private void HandleRicochet(IDType senderId, DataReader reader) {
		int uniqueId = reader.Get<int>();
		Vector3 position = reader.Get<Vector3>();
		Quaternion rotation = reader.Get<Quaternion>();
		Vector3 velocity = reader.Get<Vector3>();
		int bounces = reader.Get<int>();
		// 查找对应投射物
		var key = new NetworkObjectId(senderId, uniqueId);
		if (!_remoteProjectileDic.TryGetValue(key, out var projectile) || projectile == null) return;
		// 状态更新
		projectile.transform.SetPositionAndRotation(position, rotation);
		velocityField(projectile) = velocity;
		bouncesField(projectile) = bounces;
		projectile.lastPos = position;
	}

	/// <summary>
	/// 接收投射物命中 按照类型来生成命中效果
	/// 发送函数: <see cref="BroadcastCreateHitEffect"/>
	/// </summary>
	private void HandleCreateHitEffect(IDType senderId, DataReader reader) {
		int uniqueId = reader.Get<int>();
		Vector3 position = reader.Get<Vector3>();
		Quaternion rotation = reader.Get<Quaternion>();
		bool destroyOnHit = reader.GetBool();
		Vector3 hitPosition = reader.Get<Vector3>();
		Vector3 hitNormal = reader.Get<Vector3>();
		int effectIndex = reader.Get<int>();
		// 查找对应投射物
		var key = new NetworkObjectId(senderId, uniqueId);
		if (!_remoteProjectileDic.TryGetValue(key, out var projectile) || projectile == null) return;
		// 重设数据
		projectile.transform.SetPositionAndRotation(position, rotation);
		projectile.lastPos = position;
		velocityField(projectile) = Vector3.zero;
		// 获取命中效果
		HitEffect effect;
		if (effectIndex == -1) {
			effect = new HitEffect {
				hitEffect = projectile.hitEffect,
				hitType = projectile.hitType,
				decal = projectile.defaultDecal,
			};
		} else effect = projectile.customHitEffects[effectIndex];
		// RPC调用
		_createHitEffectProjectile = (key, projectile);
		try {
			RaycastHit hit = default;
			if (Physics.Raycast(hitPosition + hitNormal * 0.1f, -hitNormal, out var rayHit, 0.5f)) {
				hit = rayHit;
			} else {
				hit.point = hitPosition;
				hit.normal = hitNormal;
			}
			// 特性贴花置空 避免异常导致投射物析构失败
			if (effect.decal != null && hit.collider == null) effect.decal = null;
			// 反射调用
			var del = (Action<RaycastHit, HitEffect>)Delegate.CreateDelegate(
				typeof(Action<RaycastHit, HitEffect>),
				projectile,
				AccessTools.Method(typeof(Projectile), "CreateHitEffect"));
			del(hit, effect);
		} finally {
			_createHitEffectProjectile = default;
		}
	}

	/// <summary>
	/// 接收投射物命中创建物品
	/// 发送函数: <see cref="BroadcastParentHitItem"/>
	/// </summary>
	private void HandleParentHitItem(IDType senderId, DataReader reader) {
		int uniqueId = reader.Get<int>();
		var key = new NetworkObjectId(senderId, uniqueId);
		DestroyRemoteProjectile(key);
	}

	/// <summary>
	/// 投射物销毁
	/// 发送函数: <see cref="BroadcastOnDestroy"/>
	/// </summary>
	private void HandleOnDestroy(IDType senderId, DataReader reader) {
		int uniqueId = reader.Get<int>();
		var key = new NetworkObjectId(senderId, uniqueId);
		DestroyRemoteProjectile(key);
	}

	#endregion

	#endregion

	#region[Grapple 抓钩]

	#region[Hook 事件接入 接口]

	/// <summary>
	/// 替代 OnInitialize 确定抓钩投射物创建
	/// </summary>
	public void OnGrappleCreate(Projectile_Grapple grapple, HandItem_Shoot_Grapple handItem) {
		if (grapple == null || ApplyingRemoteState || !IsEnabled
			|| !MPCore.CanSync || _remoteProjectile.Contains(grapple)) return;
		if (!grapple.TryGetComponent<NetworkedProjectile>(out var identity))
			identity = grapple.gameObject.AddComponent<NetworkedProjectile>();
		identity.InitializeLocal();
		BroadcastGrappleCreate(grapple, (byte)handItem.hand.id);
	}

	/// <summary>
	/// 拉回 广播通知 NetworkedProjectile 进行拉回到手中
	/// </summary>
	public void OnGrappleRecalling(Projectile_Grapple grapple, HandItem_Shoot_Grapple handItem) {
		if (grapple == null || !IsEnabled || !MPCore.CanSync
			|| !grapple.TryGetComponent<NetworkedProjectile>(out var identity)) return;
		identity.SetState(ProjectileSyncState.Recalling);
	}

	/// <summary>
	/// 命中 广播通知 NetworkedProjectile 进行命中手柄拖拽钻头停滞
	/// </summary>
	public void OnGrappleHasHit(Projectile_Grapple grapple, HandItem_Shoot_Grapple handItem) {
		if (grapple == null || !IsEnabled || !MPCore.CanSync
			|| !grapple.TryGetComponent<NetworkedProjectile>(out var identity)) return;
		identity.SetState(ProjectileSyncState.HasHit);
	}

	/// <summary>
	/// 命中后松手 广播通知 NetworkedProjectile 进行命中后松手手柄拖拽
	/// </summary>
	public void OnGrappleDropHand(Projectile_Grapple grapple, HandItem_Shoot_Grapple handItem) {
		if (grapple == null || !IsEnabled || !MPCore.CanSync
			|| !grapple.TryGetComponent<NetworkedProjectile>(out var identity)) return;
		identity.SetState(ProjectileSyncState.DropHand);
	}

	/// <summary>
	/// 钻头和手柄合并完成 广播通知 NetworkedProjectile 强制合并并移交 Climbable 模块
	/// </summary>
	public void OnGrappleLatched(Projectile_Grapple grapple) {
		if (grapple == null || !IsEnabled || !MPCore.CanSync || _remoteProjectile.Contains(grapple)
			|| !grapple.TryGetComponent<NetworkedProjectile>(out var identity) || identity.IsStateReplica)
			return;
		// 本地更新 Projectile 状态
		identity.SetState(ProjectileSyncState.Attached);
		BroadcastGrappleLatched(identity);
		// 本地将已有对象注册为 Climbable
		ClimbableSyncModule.Instance.RegisterExistingObject(
			grapple.gameObject, identity.NetworkId, isRemote: false, broadcast: false);
	}

	#endregion

	#region[网络数据发送]

	/// <summary>
	/// 广播 Grapple 特殊创建
	/// 接收函数: <see cref="HandleGrappleCreate"/>
	/// </summary>
	private void BroadcastGrappleCreate(Projectile_Grapple grapple, byte handIndex) {
		var data = ProjectileData.CaptureProjectileData(grapple);

		var writer = GetWriter(MPSteamworks.UserSteamId, MPProtocol.BroadcastId, PacketType.ProjectileSync);
		writer.Put((byte)ProjectileSyncAction.GrappleCreate);
		writer.Write(data);
		writer.Put(handIndex);

		MPSteamworks.Instance.Broadcast(writer, SendType.Reliable);
	}

	/// <summary>
	/// 广播 Grapple 状态转移
	/// 接收函数: <see cref="HandleGrappleState"/>
	/// </summary>
	public void BroadcastGrappleState(NetworkedProjectile identity, ProjectileSyncState state) {
		var projectile = identity?.projectile;
		if (projectile == null) return;

		var writer = GetWriter(MPSteamworks.UserSteamId, MPProtocol.BroadcastId, PacketType.ProjectileSync);
		writer.Put((byte)ProjectileSyncAction.GrappleState);
		writer.Put(identity.InstanceId);
		writer.Put((byte)state);
		writer.Put(projectile.transform.position);
		writer.Put(projectile.transform.rotation);
		writer.Put(velocityField(projectile));

		MPSteamworks.Instance.Broadcast(writer, SendType.Reliable);
	}

	/// <summary>
	/// 广播 Grapple 合并完成
	/// 接收函数: <see cref="HandleGrappleLatched"/>
	/// </summary>
	public void BroadcastGrappleLatched(NetworkedProjectile identity) {
		var projectile = identity?.projectile;
		if (projectile == null) return;

		var writer = GetWriter(MPSteamworks.UserSteamId, MPProtocol.BroadcastId, PacketType.ProjectileSync);
		writer.Put((byte)ProjectileSyncAction.GrappleLatched);
		writer.Put(identity.InstanceId);
		writer.Put(projectile.transform.position);
		writer.Put(projectile.transform.rotation);

		MPSteamworks.Instance.Broadcast(writer, SendType.Reliable);
	}

	#endregion

	#region[网络数据处理]

	/// <summary>
	/// Grapple 创建
	/// 发送函数: <see cref="BroadcastGrappleCreate"/>
	/// </summary>
	private void HandleGrappleCreate(IDType senderId, DataReader reader) {
		var data = reader.Read<ProjectileData>();
		byte handIndex = reader.Get<byte>();
		var key = new NetworkObjectId(senderId, data.uniqueId);
		if (_remoteProjectileDic.TryGetValue(key, out var existing)) {
			if (existing != null) return;
			_remoteProjectileDic.Remove(key);
		}
		var prefab = MPAssetManager.GetProjectilePrefab(data.prefabName);
		if (prefab == null || !prefab.TryGetComponent<Projectile_Grapple>(out _)) {
			MPMain.LogError($"[MP ProjectileSync] Projectile prefab not found: {data.prefabName}");
			return;
		}
		// 创建Projectile_Grapple
		bool previousApplyingState = ApplyingRemoteState;
		ApplyingRemoteState = true;
		try {
			var go = UnityEngine.Object.Instantiate(prefab, data.position, data.rotation);
			var grapple = go.GetComponent<Projectile_Grapple>();
			grapple.gravity = data.gravity;
			grapple.airResistance = data.airResistance;
			grapple.SetVelocityMultiplier(data.velocityMultiplier);
			grapple.lifetime = data.lifetime;
			grapple.Initialize(Vector3.zero);
			velocityField(grapple) = data.velocity;
			grapple.lastPos = data.position;

			_remoteProjectile.Add(grapple);
			_remoteProjectileDic[key] = grapple;

			var identity = grapple.gameObject.AddComponent<NetworkedProjectile>();
			if (!identity.InitializeRemote(senderId, data.uniqueId) || !identity.GrappleInitialize(handIndex)) {
				_remoteProjectile.Remove(grapple);
				_remoteProjectileDic.Remove(key);
				UnityEngine.Object.Destroy(grapple.gameObject);
			}
		} finally {
			ApplyingRemoteState = previousApplyingState;
		}
	}

	/// <summary>
	/// 接收抓钩状态同步包, 重设位置/旋转/速度并应用状态机切换
	/// 发送函数: <see cref="BroadcastGrappleState"/>
	/// </summary>
	private void HandleGrappleState(IDType senderId, DataReader reader) {
		int uniqueId = reader.Get<int>();
		var state = (ProjectileSyncState)reader.Get<byte>();

		Vector3 position = reader.Get<Vector3>();
		Quaternion rotation = reader.Get<Quaternion>();
		Vector3 velocity = reader.Get<Vector3>();

		var key = new NetworkObjectId(senderId, uniqueId);
		if (!_remoteProjectileDic.TryGetValue(key, out var projectile) || projectile == null) return;
		if (!projectile.TryGetComponent<NetworkedProjectile>(out var identity)) return;

		projectile.transform.SetPositionAndRotation(position, rotation);
		projectile.lastPos = position;
		velocityField(projectile) = velocity;

		identity.ApplyGrappleState(state);
	}

	/// <summary>
	/// 接收抓钩锁定同步包, 将已有投射物校正位置并移交给 ClimbableSyncModule 接管
	/// 发送函数: <see cref="BroadcastGrappleLatched"/>
	/// </summary>
	private void HandleGrappleLatched(IDType senderId, DataReader reader) {
		int uniqueId = reader.Get<int>();
		Vector3 position = reader.Get<Vector3>();
		Quaternion rotation = reader.Get<Quaternion>();

		var key = new NetworkObjectId(senderId, uniqueId);
		if (!_remoteProjectileDic.TryGetValue(key, out var projectile) || projectile == null
			|| !projectile.TryGetComponent<NetworkedProjectile>(out var identity)) return;

		projectile.transform.SetPositionAndRotation(position, rotation);
		projectile.lastPos = position;
		identity.ApplyGrappleState(ProjectileSyncState.Attached);
		// 将已有 GameObject 注册为 Climbable
		ClimbableSyncModule.Instance.RegisterExistingObject(
			projectile.gameObject, identity.NetworkId, isRemote: true, broadcast: false);
	}

	#endregion

	#endregion

	#region[Rebar 矛]

	#region[Hook 事件接入 接口]

	public bool RebarReturnUpdate(Projectile_ReturnRebar rebar) => !_remoteProjectile.Contains(rebar);
	
	public void OnRebarStartReturn(Projectile_ReturnRebar rebar) {
		if (rebar == null || ApplyingRemoteState || !IsEnabled || !MPCore.CanSync
			|| _remoteProjectile.Contains(rebar)
			|| !rebar.TryGetComponent<NetworkedProjectile>(out var identity)) return;
		identity.SetState(ProjectileSyncState.Recalling);
	}

	#endregion

	#endregion

	#region[Boomerang 回旋镖]

	#region[Hook 事件接入 接口]

	public bool BoomerangReturnUpdate(Projectile_Boomerang boomerang) => !_remoteProjectile.Contains(boomerang);

	public void OnBoomerangStartReturn(Projectile_Boomerang boomerang) {
		if (boomerang == null || ApplyingRemoteState || !IsEnabled || !MPCore.CanSync
			|| _remoteProjectile.Contains(boomerang)
			|| !boomerang.TryGetComponent<NetworkedProjectile>(out var identity)) return;
		identity.SetState(ProjectileSyncState.Recalling);
	}

	#endregion

	#endregion

	#region[特殊投射物通用]

	#region[网络数据发送]

	/// <summary>
	/// 广播状态切换或位置快照 (状态转移走 Reliable, 快照走 Unreliable)
	/// 接收函数: <see cref="HandleMotionSync"/>
	/// </summary>
	public void BroadcastMotionSync(NetworkedProjectile identity, bool isStateTransition) {
		if (identity == null || !identity.IsStateAuthority) return;

		var projectile = identity.projectile;
		if (projectile == null) return;

		uint sequence = identity.NextSequence();

		var action = isStateTransition ? ProjectileSyncAction.MotionState : ProjectileSyncAction.MotionSnapshot;
		var sendType = isStateTransition ? SendType.Reliable : SendType.Unreliable;

		var writer = GetWriter(MPSteamworks.UserSteamId, MPProtocol.BroadcastId, PacketType.ProjectileSync);
		writer.Put((byte)action);
		writer.Put(identity.InstanceId);
		writer.Put(sequence);
		writer.Put((byte)identity.CurrentState);

		writer.Put(projectile.transform.position);
		writer.Put(projectile.transform.rotation);
		writer.Put(velocityField(projectile));

		MPSteamworks.Instance.Broadcast(writer, sendType);
	}

	#endregion

	#region[网络数据接收]

	/// <summary>
	/// 接收同步包, 应用状态切换和坐标校正
	/// 发送函数: <see cref="BroadcastMotionSync"/>
	/// </summary>
	private void HandleMotionSync(IDType senderId, DataReader reader) {
		int uniqueId = reader.Get<int>();
		uint sequence = reader.Get<uint>();
		var state = (ProjectileSyncState)reader.Get<byte>();

		Vector3 position = reader.Get<Vector3>();
		Quaternion rotation = reader.Get<Quaternion>();
		Vector3 velocity = reader.Get<Vector3>();

		var key = new NetworkObjectId(senderId, uniqueId);
		if (!_remoteProjectileDic.TryGetValue(key, out var projectile)
			|| projectile == null
			|| !projectile.TryGetComponent<NetworkedProjectile>(out var identity))
			return;

		identity.ApplyMotionSync(state, sequence, position, rotation, velocity);
	}

	#endregion

	#endregion

	#region[工具函数]

	private void DestroyRemoteProjectile(NetworkObjectId key) {
		if (!_remoteProjectileDic.TryGetValue(key, out var projectile)) return;
		_remoteProjectileDic.Remove(key);
		if (projectile == null) return;
		_remoteProjectile.Remove(projectile);
		UnityEngine.Object.Destroy(projectile.gameObject);
	}

	#endregion
}