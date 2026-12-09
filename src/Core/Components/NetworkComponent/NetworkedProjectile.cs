using HarmonyLib;
using UnityEngine;
using WKMPMod.Core;
using WKMPMod.Data;
using WKMPMod.RemotePlayers;
using WKMPMod.World;
using static Patch_Projectile;

namespace WKMPMod.Components;

public enum ProjectileType {
	Grapple,// 钩子
	Rebar,  // 矛
	Homing, // 自追踪
	Boomerang,  // 回旋镖
	Base,   // 基类
	Unknown,// 未知子类
}

/// <summary>
/// 普通投射物 状态机(实际不存在):
/// <list type="bullet">
///   <item>Fly: 飞行, 本地进行物理模拟, 通过信号矫正关键坐标; 每帧通过 ProjectilePhysics 物理更新, 关闭 CollisionCheck 碰撞检测</item>
///   <item>Hit: 命中后停止, 并在一定时间后销毁</item>
/// </list>
/// 钻头 状态机:
/// <list type="bullet">
///   <item>Flying: 钻头飞行, 行为类似一般投射物, 手柄留在所有者手部; 每帧通过 ProjectilePhysics 物理更新, NetPro.ScaleTetherTo 将手柄留在手部; 关闭 CollisionCheck 碰撞检测</item>
///   <item>HasHit: 钻头命中后停止, 手柄留在所有者手部, 所有者在其本地被拉向钻头</item>
///   <item>Recalling: 钻头距离到极限, NetPro.GrappleUpdate 进行回收钻头, 手柄留在所有者手部</item>
///   <item>DropHand: 钻头命中后松手, 组件本身更新让手柄向钻头合并, 合并后 latched == true, 切换为 Attached</item>
///   <item>Attached: 钻头和手柄合并结束</item>
/// </list>
/// 矛 状态机:
/// <list type="bullet">
///   <item>Flying: 飞行, 本地进行物理模拟, 通过信号矫正关键坐标; 每帧通过 ProjectilePhysics 物理更新, 关闭 CollisionCheck 碰撞检测, 关闭 ReturnUpdate</item>
///   <item>HasHit: 命中后停止, 设置 hasHitSurface, 所有者进行低频坐标更新</item>
///   <item>Recalling: 回收, 所有者进行坐标更新</item>
/// </list>
/// 剪刀 状态机:
/// <list type="bullet">
///   <item>Flying: 飞行, 本地进行物理模拟, 通过信号矫正关键坐标; 每帧通过 ProjectilePhysics 物理更新, 关闭 CollisionCheck 碰撞检测, 关闭 ReturnUpdate</item>
///   <item>Recalling: 回收, 所有者进行坐标更新</item>
/// </list>
/// </summary>
public enum ProjectileSyncState : byte {
	Flying,     // 其他: 常规飞行		Grapple: 钻头飞行,手柄停留在手部
	HasHit,     // Rebar: 命中停止	Grapple: 钻头停留,手柄握在手部
	Recalling,  // Rebar|Boomerang: 召回飞行		Grapple: 钻头飞回,手柄停留在手部
	Attached,   // Grapple: 手柄与钻头合并
	DropHand,   // Grapple: 松开手柄,钻头停留,手柄向钻头移动
}

public struct ProjectileData  {
	public int uniqueId;
	public string prefabName;

	public Vector3 position;
	public Quaternion rotation;
	public Vector3 velocity;

	public float gravity;
	public float airResistance;
	public float velocityMultiplier;
	public float lifetime;

	internal static void Serialize(DataWriter writer, ProjectileData data) {
		writer.Put(data.uniqueId);
		writer.Put(data.prefabName);

		writer.Put(data.position);
		writer.Put(data.rotation);
		writer.Put(data.velocity);

		writer.Put(data.gravity);
		writer.Put(data.airResistance);
		writer.Put(data.velocityMultiplier);
		writer.Put(data.lifetime);
	}

	internal static ProjectileData Deserialize(DataReader reader) {
		var data = new ProjectileData {
			uniqueId = reader.Get<int>(),
			prefabName = reader.GetString()??"",

			position = reader.Get<Vector3>(),
			rotation = reader.Get<Quaternion>(),
			velocity = reader.Get<Vector3>(),

			gravity = reader.Get<float>(),
			airResistance = reader.Get<float>(),
			velocityMultiplier = reader.Get<float>(),
			lifetime = reader.Get<float>()
		};
		return data;
	}

	/// <summary>
	/// 获取投射物初始化数据
	/// </summary>
	public static ProjectileData CaptureProjectileData(Projectile projectile) {
		return new ProjectileData {
			uniqueId = projectile.gameObject.GetInstanceID(),
			prefabName = projectile.gameObject.name.Replace("(Clone)", string.Empty).Trim(),

			position = projectile.transform.position,
			rotation = projectile.transform.rotation,
			velocity = velocityField(projectile),

			gravity = projectile.gravity,
			airResistance = projectile.airResistance,
			velocityMultiplier = velocityMultiplierField(projectile),
			lifetime = projectile.lifetime
		};
	}
}

public class NetworkedProjectile : MonoBehaviour, INetworkedObject {

	#region[网络状态属性]

	public NetworkObjectId NetworkId { get; private set; }
	public IDType OwnerId => NetworkId.OwnerId;
	public int InstanceId => NetworkId.InstanceId;
	public NetworkOwnership Ownership => NetworkId.Ownership;
	public bool HasOwner => Ownership != NetworkOwnership.None;
	public bool IsOwnedByMe => Ownership == NetworkOwnership.Local;
	public bool IsOwnedByOther => Ownership == NetworkOwnership.Remote;

	public bool IsStateAuthority => IsOwnedByMe;
	public bool IsStateReplica => IsOwnedByOther;

	#endregion

	#region[静态反射工具]
	public static readonly AccessTools.FieldRef<Projectile_Grapple, bool> latchedField =
		AccessTools.FieldRefAccess<Projectile_Grapple, bool>("latched");

	#endregion

	#region[字段和属性]

	// 引用
	public Projectile projectile { get; private set; }
	private ProjectileType projectileType;
	private RPContainer _container;

	public ProjectileSyncState CurrentState { get; private set; } = ProjectileSyncState.Flying;

	private uint _sequence;
	internal uint NextSequence() {
		return ++_sequence;
	}
	private bool IsNewerSequence(uint sequence) {
		return unchecked((int)(sequence - _sequence)) > 0;
	}

	#region[Grapple特化]

	private Transform _handleObject;

	#endregion

	#endregion

	#region[快照变化检测]

	private Vector3 _lastSyncPosition;
	private Quaternion _lastSyncRotation;
	private Vector3 _lastSyncVelocity;

	private const float SNAPSHOT_POS_EPSILON_SQR = 0.0025f;   // 约 0.05m 位置变化阈值平方
	private const float SNAPSHOT_ROT_EPSILON = 1.0f;           // 1 度旋转变化阈值
	private const float SNAPSHOT_VEL_EPSILON_SQR = 0.01f;      // 约 0.1 m/s 速度变化阈值平方

	public bool ShouldBroadcastSnapshot {
		get {
			if (!IsStateAuthority || projectile == null) return false;
			return projectileType switch {
				ProjectileType.Rebar => CurrentState != ProjectileSyncState.Flying,
				ProjectileType.Boomerang => CurrentState == ProjectileSyncState.Recalling,
				ProjectileType.Homing => true,
				_ => false
			};
		}
	}

	public bool HasMeaningfulChange {
		get {
			if (projectile == null) return false;
			if ((projectile.transform.position - _lastSyncPosition).sqrMagnitude > SNAPSHOT_POS_EPSILON_SQR) return true;
			if (Quaternion.Angle(projectile.transform.rotation, _lastSyncRotation) > SNAPSHOT_ROT_EPSILON) return true;
			if ((velocityField(projectile) - _lastSyncVelocity).sqrMagnitude > SNAPSHOT_VEL_EPSILON_SQR) return true;
			return false;
		}
	}

	public void RememberSyncState() {
		if (projectile == null) return;
		_lastSyncPosition = projectile.transform.position;
		_lastSyncRotation = projectile.transform.rotation;
		_lastSyncVelocity = velocityField(projectile);
	}

	#endregion

	#region[Unity生命周期]

	private void Awake() {
		projectile = GetComponent<Projectile>();
		if (projectile == null) {
			MPMain.LogError("Projectile is null");
			return;
		}
		projectileType = projectile.GetType().Name switch {
			nameof(Projectile_ReturnRebar) => ProjectileType.Rebar,
			nameof(Projectile_Homing_Rocket) => ProjectileType.Homing,
			nameof(Projectile_Homing) => ProjectileType.Homing,
			nameof(Projectile_Grapple) => ProjectileType.Grapple,
			nameof(Projectile_Boomerang) => ProjectileType.Boomerang,
			nameof(Projectile) => ProjectileType.Base,
			_ => ProjectileType.Unknown,
		};
	}

	/// <summary>
	/// 远程Grapple类型对hookHandleObject进行隐藏 仿照HandItem_Shoot_Grapple进行更新 
	/// TODO: 变轨投射物类型进行使用加速度进行 位置 角度 速度插值
	/// </summary>
	private void Update() {
		if (IsStateAuthority) return;
		if (projectileType == ProjectileType.Grapple) GrappleUpdate();
	}

	private void OnDestroy() {
		ProjectileSyncModule.Instance.OnDestroy(this);
	}

	#endregion

	#region[初始化行为]

	public void InitializeLocal() {
		int instanceId = projectile != null ? projectile.gameObject.GetInstanceID() : gameObject.GetInstanceID();
		NetworkId = new NetworkObjectId(instanceId);
	}

	public bool InitializeRemote(IDType ownerId, int uniqueId) {
		return InitializeRemote(new NetworkObjectId(ownerId, uniqueId));
	}

	public bool InitializeRemote(NetworkObjectId objectId) {
		NetworkId = objectId;
		RPManager.Instance.Players.TryGetValue(objectId.OwnerId, out _container);
		switch (projectileType) {
			case ProjectileType.Rebar: return InitializeRebar();
			case ProjectileType.Boomerang: return InitializeBoomerang();
			// Grapple 由 GrappleInitialize 处理
			case ProjectileType.Grapple: return true;
			default: return true;
		}
	}

	private bool InitializeRebar() {
		if (projectile is not Projectile_ReturnRebar rebar) return false;
		rebar.recoveryRootObject?.gameObject.SetActive(false);
		rebar.recoveryPrimeRootObject?.gameObject.SetActive(false);
		if (rebar.transform.Find("Rebar Handhold")?.TryGetComponent<CL_Handhold>(out var handhold) ?? false) 
			handhold.active = true;
		return true;
	}

	private bool InitializeBoomerang() {
		if (projectile is not Projectile_Boomerang) return false;
		return true;
	}
	#endregion

	/// <summary>
	/// 本地 Owner 切换 投射物 状态
	/// </summary>
	public void SetState(ProjectileSyncState state) {
		if (!IsStateAuthority || !IsValidState(state) || CurrentState == state) return;
		CurrentState = state;

		if (projectileType == ProjectileType.Grapple)
			ProjectileSyncModule.Instance?.BroadcastGrappleState(this, state);
		else ProjectileSyncModule.Instance?.BroadcastMotionSync(this, true);
	}

	private bool IsValidState(ProjectileSyncState state) {
		return projectileType switch {
			ProjectileType.Grapple =>
				state == ProjectileSyncState.Flying
				|| state == ProjectileSyncState.HasHit
				|| state == ProjectileSyncState.Recalling
				|| state == ProjectileSyncState.Attached
				|| state == ProjectileSyncState.DropHand,

			ProjectileType.Rebar =>
				state == ProjectileSyncState.Flying
				|| state == ProjectileSyncState.HasHit
				|| state == ProjectileSyncState.Recalling,

			ProjectileType.Boomerang =>
				state == ProjectileSyncState.Flying
				|| state == ProjectileSyncState.Recalling,
			ProjectileType.Homing =>
				state == ProjectileSyncState.Flying,
			_ => false
		};
	}

	public void ApplyMotionSync(ProjectileSyncState state, uint sequence,
		Vector3 position, Quaternion rotation, Vector3 velocity
	) {
		if (!IsStateReplica || !IsNewerSequence(sequence)) return;
		if (projectile == null) return;
		// 验证状态
		if (!IsValidState(state)) return;
		_sequence = sequence;
		CurrentState = state;
		// 通用位置同步
		projectile.transform.SetPositionAndRotation(position, rotation);
		projectile.lastPos = position;
		velocityField(projectile) = velocity;
		// 类型特化
		switch (projectileType) {
			case ProjectileType.Rebar:
				var rebar = (Projectile_ReturnRebar)projectile;
				bool hasHit = state == ProjectileSyncState.HasHit;
				Patch_Projectile_ReturnRebar.hasHitSurfaceField(rebar) = hasHit;
				if (hasHit) velocityField(projectile) = Vector3.zero;
				break;

			case ProjectileType.Boomerang:
				var boomerang = (Projectile_Boomerang)projectile;
				boomerang.returning = state == ProjectileSyncState.Recalling;
				if (state == ProjectileSyncState.Recalling)
					Patch_Projectile_Boomerang.hasHitSurfaceField(boomerang) = false;
				break;
			case ProjectileType.Homing:
				if (projectile is Projectile_Homing homing && homing.bankingRootTransform != null) {
					Vector3 velDir = velocity.sqrMagnitude > 0.0001f ? velocity.normalized : homing.transform.forward;
					float bankAngle = Mathf.Clamp(
						Vector3.SignedAngle(homing.transform.forward, velDir, Vector3.up) * homing.bankAngleMult,
						-homing.maxBankAngle,
						homing.maxBankAngle
					);
					Quaternion targetRot = Quaternion.Euler(0f, 0f, -bankAngle);
					homing.bankingRootTransform.localRotation = Quaternion.Lerp(
						homing.bankingRootTransform.localRotation,
						targetRot,
						Time.deltaTime * 5f
					);
				}
				break;
		}
	}

	#region[Grapple特化]

	/// <summary>
	/// 状态机行为 
	///		Flying: Projectile.ScaleTetherTo(手部坐标) 手部Transform靠发送者额外发送手部id 
	///		Recalling: 仿照HandItem_Shoot_Grapple拉回逻辑
	///		HasHit: 停止运动, 矫正位置, hookHandleObject在 LateUpdate下自动归位交给ClimbableSyncModule处理
	/// </summary>
	private void GrappleUpdate() {
		if (projectile is not Projectile_Grapple grapple) return;
		if (_handleObject == null) {
			Destroy(gameObject);
			return;
		}
		Vector3 toHand = _handleObject.position - grapple.transform.position;
		switch (CurrentState) {
			case ProjectileSyncState.Flying:
				// 飞行 绳索始终连接到远程玩家的手部
				grapple.ScaleTetherTo(_handleObject.position);
				break;
			case ProjectileSyncState.Recalling:
				hasHitSurfaceField(grapple) = false;
				grapple.hitMask = default;
				// 回拉 朝手部方向移动
				if (toHand.sqrMagnitude < 1f) {
					velocityField(grapple) = Vector3.zero;
					// 已经接近手部, 停止运动, 等待所有者的销毁信号
					break;
				}
				var target = velocityField(grapple);
				velocityField(grapple) = toHand.normalized * target.magnitude;
				// 回拉过程中绳索仍然连接手部
				grapple.ScaleTetherTo(_handleObject.position);
				break;
			case ProjectileSyncState.HasHit:
				velocityField(grapple) = Vector3.zero;
				hasHitSurfaceField(grapple) = true;
				grapple.ScaleTetherTo(_handleObject.position);
				break;
			case ProjectileSyncState.DropHand:
				velocityField(grapple) = Vector3.zero;
				hasHitSurfaceField(grapple) = true;
				if (latchedField(grapple)) {
					transform.localScale = Vector3.one;
					CurrentState = ProjectileSyncState.Attached;
				}
				break;
			case ProjectileSyncState.Attached:
				break;
		}
	}

	public bool GrappleInitialize(byte handIndex) {
		if (projectile is not Projectile_Grapple grapple) return false;
		if (_container == null) return false;
		projectile.destroyOnHit = false;
		projectile.SetLifetime(float.PositiveInfinity);
		_handleObject = _container.GetHand(handIndex)?.transform;
		return _handleObject != null;
	}

	public void ApplyGrappleState(ProjectileSyncState state) {
		if (!IsStateReplica) return;
		if (projectile is not Projectile_Grapple grapple) return;
		CurrentState = state;
		switch (CurrentState) {
			// 合并,所有投射物行为结束
			case ProjectileSyncState.Attached:
				transform.localScale = Vector3.one;
				grapple.hookHandleObject.transform.localPosition = Vector3.zero;
				grapple.hookHandleObject.transform.localRotation = Quaternion.identity;
				latchedField(grapple) = true;
				grapple.hookMesh.gameObject.SetActive(value: false);
				break;
		}
	}

	#endregion

}
