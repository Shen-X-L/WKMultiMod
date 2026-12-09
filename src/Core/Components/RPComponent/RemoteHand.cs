using System.Collections;
using System.Collections.Generic;
using UnityEngine;
using WKMPMod.Core;
using WKMPMod.Data;
using WKMPMod.Util;
using WKMPModa.Shared.Data;
using Vector3 = UnityEngine.Vector3;

namespace WKMPMod.Components;

// 管理玩家手部的网络同步位置、交互状态与手持物品显示
public class RemoteHand : MonoBehaviour {
	#region[字段和属性]

	#region[映射后配置字段]

	public byte handType; // 手部索引: 0 = 左手, 1 = 右手
	public float teleportThreshold = 50f; // 瞬移阈值: 超过此距离直接传送
	public float fastSmoothDistance = 10f; // 最大平滑距离: 超过此距离使用快速平滑
	public float baseGrabStrength = 0.2f; // 基础拖拽力度
	public Vector3 grabAttachOffset = Vector3.up * -0.5f; // 拖拽吸附点偏移
	public float maxGrabDistance = 10f; // 拖拽最大有效距离
	private const float GRAB_TIMEOUT_SECONDS = 1.0f; // 拖拽超时时间 (秒)

	#endregion

	#region[运行时数据]

	public IDType playerId; // 所属远程玩家 ID
	private bool _isTeleporting; // 是否正在传送
	private float _lastGrabTimestamp; // 上次拖拽时间戳
	private bool _isBeingGrabbed; // 是否正在被拖拽
	private bool _isBeingHanged; // 是否被抓住
	private bool _wasBeingGrabbed; // 上一帧是否被拖拽
	private bool _wasBeingHanged; // 上一帧是否被抓住

	private Vector3 _targetWorldPosition; // 目标世界坐标
	private Vector3 _smoothVelocity; // 平滑移动速度
	private float _currentGrabStrength; // 动态力度

	#endregion

	#region[手部物品显示相关]

	public const string NONE_ITEM_NAME = "None"; // 空物品
	public const string ITEM_GLOVE_NAME = "Item_Artifact_EVAGlove"; // 手套物品
	public const string ITEM_TEMP = "Item_Temp"; // 临时物品

	private readonly Dictionary<string, GameObject> _itemCache = new(); // 手持物品实例缓存
	private string _currentItemPrefabName; // 当前激活的手持物品预制体名
	private GameObject _currentItemObject; // 当前激活的手持物品实例
	public Dictionary<string, ItemPoseData> itemTransform; // 物品握持姿态配置 (由 RPContainer 初始化) 
	private MeshRenderer _renderer; // 手部模型渲染器

	#endregion

	#region[姿态变换]

	public Transform shoulderTransform; // 肩膀 Transform
	public Transform bodyTransform; // 身体 Transform (备用参照) 

	#endregion

	#endregion

	#region[Unity生命周期函数]

	private void Start() {
		EnsureRenderer();
	}

	private void LateUpdate() {
		if (_isTeleporting) return;
		#region[位置变换]
		float distanceToTarget = Vector3.Distance(transform.position, _targetWorldPosition);
		// 如果距离超过阈值,直接瞬移
		if (distanceToTarget > teleportThreshold) {
			TeleportToPosition(_targetWorldPosition);
			return;
		}
		// 平滑移动到目标位置
		if (transform.position != _targetWorldPosition) {
			float smoothTime = distanceToTarget > fastSmoothDistance
				? Mathf.Clamp(0.1f + 0.2f * Mathf.Log10(distanceToTarget / fastSmoothDistance), 0.05f, 0.3f)
				: Mathf.Clamp(0.1f * distanceToTarget / fastSmoothDistance, 0.05f, 0.1f);

			transform.position = Vector3.SmoothDamp(
				transform.position,     // 当前位置
				_targetWorldPosition,   // 目标位置
				ref _smoothVelocity,    // 速度引用
				smoothTime,             // 平滑时间
				float.MaxValue,         // 最大速度
				Time.deltaTime          // 时间增量
			);
			// 低速强制移动
			if (_smoothVelocity.magnitude < 0.5f && distanceToTarget > 0.05f) {
				Vector3 direction = (_targetWorldPosition - transform.position).normalized;
				_smoothVelocity = direction * 1f;
			}
		}

		#endregion

		#region[旋转变换]

		Quaternion baseRotation;
		if (shoulderTransform != null && (transform.position - shoulderTransform.position).sqrMagnitude > 0.001f) {
			// 有胳膊 肩膀 -> 手
			baseRotation = Quaternion.LookRotation(transform.position - shoulderTransform.position, Vector3.up);
		} else if (bodyTransform != null && (transform.position - bodyTransform.position).sqrMagnitude > 0.001f) {
			// 无胳膊 身体中心 -> 手
			baseRotation = Quaternion.LookRotation(transform.position - bodyTransform.position, Vector3.up);
		} else {
			// 无指向/重合兜底 直接继承父级世界朝向
			baseRotation = transform.parent != null ? transform.parent.rotation : Quaternion.identity;
		}
		// 读取物品握持偏置并统一应用
		Quaternion currentHandOffset = Quaternion.identity;
		if (!string.IsNullOrEmpty(_currentItemPrefabName)
			&& itemTransform != null
			&& itemTransform.TryGetValue(_currentItemPrefabName, out var poseData)) {
			var rot = poseData.handRotationOffset;
			if (handType == 0) {
				var euler = rot.eulerAngles;
				currentHandOffset = Quaternion.Euler(euler.x, -euler.y, -euler.z);
			} else currentHandOffset = rot;
		}
		transform.rotation = baseRotation * currentHandOffset;

		#endregion
	}

	// 稳定帧施加力
	private void FixedUpdate() {
		// 拖拽超时检测
		if (_isBeingGrabbed && Time.time - _lastGrabTimestamp > GRAB_TIMEOUT_SECONDS) {
			_isBeingGrabbed = false;
			EventBusGame.NotifyRemoteGrab(playerId, _isBeingGrabbed);
		}
		// 应用拖拽物理
		if (_isBeingGrabbed) {
			ApplyPullPhysics();
		}
	}

	private void OnDestroy() {
		_itemCache.Clear();
		_currentItemObject = null;
		_currentItemPrefabName = null;
	}

	public void Initialize() {
		EnsureRenderer();
	}

	private void EnsureRenderer() {
		if (_renderer == null) _renderer = GetComponent<MeshRenderer>();
	}

	#endregion

	/// <summary>
	/// 施加拖拽吸引力
	/// </summary>
	private void ApplyPullPhysics() {
		var player = ENT_Player.GetPlayer();
		if (player == null) return;
		// 计算距离 手部吸附点 -> 玩家
		float distance = Vector3.Distance( transform.position + grabAttachOffset, player.transform.position);
		// 超距断开
		if (distance > maxGrabDistance) {
			player.SetGrappled(false);
			_isBeingGrabbed = false;
			return;
		}
		player.SetGrappled(true);
		// 计算距离因子 泊松分布, 距离适中时力度最大
		float k = distance / 2.0f;
		float distanceFactor = k * Mathf.Exp(1.0f - k);
		if (distance > 4.0f) distanceFactor *= (5.0f - distance) / 2.0f;
		_currentGrabStrength = Mathf.Lerp(
			_currentGrabStrength,
			baseGrabStrength,
			Time.fixedDeltaTime * 0.8f
		);
		// 计算力
		Vector3 pullDirection = (transform.position - player.transform.position).normalized;
		Vector3 finalVelocity = pullDirection * Time.fixedDeltaTime * _currentGrabStrength * distanceFactor;

		player.TonguePull(finalVelocity);
	}

	/// <summary>
	/// 根据非托管手部数据更新手部位置与抓/拽交互状态
	/// </summary>
	public void UpdateFromHandData(in PlayerUnmanagedData.HandData handData, IDType targetPlayerId = 0) {
		// 重置传送标志
		_isTeleporting = false;
		_targetWorldPosition = handData.position;

		if (handData.interactState == (byte)ENT_Player.InteractType.grab && handData.targetId == targetPlayerId) {
			_targetWorldPosition = handData.desiredPos;
			_isBeingGrabbed = true;
			_lastGrabTimestamp = Time.time;
		} else {
			_isBeingGrabbed = false;
		}
		_isBeingHanged = handData.interactState == (byte)ENT_Player.InteractType.hanging && handData.targetId == targetPlayerId;
		// 被抓取状态变化通知
		if (_isBeingHanged != _wasBeingHanged) {
			EventBusGame.NotifyRemoteHang(playerId, _isBeingHanged);
			_wasBeingHanged = _isBeingHanged;
		}
		// 被拖拽状态变化通知
		if (_isBeingGrabbed != _wasBeingGrabbed) {
			EventBusGame.NotifyRemoteGrab(playerId, _isBeingGrabbed);
			_wasBeingGrabbed = _isBeingGrabbed;
		}
	}

	/// <summary>
	/// 更新手持物品外观 (由 RPContainer 在收到物品变更时调用) 
	/// </summary>
	public void UpdateHandItem(byte interactState, string itemPrefabName) {
		EnsureRenderer();
		// 处于抓取/拖拽交互状态时不切换普通手持物品显示
		if (interactState != (byte)ENT_Player.InteractType.none) return;
		string normalizedName = string.IsNullOrEmpty(itemPrefabName) ? NONE_ITEM_NAME : itemPrefabName;
		// 物品未变化
		if (normalizedName == _currentItemPrefabName 
			&& (_currentItemObject != null || normalizedName == NONE_ITEM_NAME))
			return;
		// 对象意外析构, 引用赋空
		if (_currentItemObject == null) _currentItemObject = null;
		// 空物品
		if (normalizedName == NONE_ITEM_NAME) {
			_currentItemPrefabName = null;
			if (_currentItemObject != null) _currentItemObject.SetActive(false);
			if (_renderer != null) _renderer.enabled = true;
			return;
		}
		// 是否是手套 (关闭手模型)
		if (_renderer != null) {
			_renderer.enabled = normalizedName != ITEM_GLOVE_NAME;
		}
		// 获取或创建物品实例
		GameObject? item = GetOrCreateItem(normalizedName);
		if (item == null) return;
		// 切换物品显示
		if (_currentItemObject != null && _currentItemObject != item) {
			_currentItemObject.SetActive(false);
		}
		item.SetActive(true);
		_currentItemObject = item;
		_currentItemPrefabName = normalizedName;
	}

	/// <summary>
	/// 获取或创建手持物品实例
	/// </summary>
	/// <param name="prefabName"></param>
	private GameObject? GetOrCreateItem(string prefabName) {
		if (_itemCache.TryGetValue(prefabName, out var obj)) {
			if (obj != null) return obj;
			_itemCache.Remove(prefabName);
		}
		// 重新构建物品实例
		obj = BuildItem(prefabName);
		if (obj != null) _itemCache[prefabName] = obj;
		return obj;
	}

	/// <summary>
	/// 构建手持物品实例
	/// </summary>
	private GameObject? BuildItem(string prefabName) {
		if (!MPUtil.TryGetItemPrefab(prefabName, out var itemPrefab)) {
			MPMain.LogError(Localization.GetLog("MPMessageHandlers.PrefabDoesNotExist", prefabName));
			if (!MPUtil.TryGetItemPrefab(ITEM_TEMP, out var itemPrefabTemp)) {
				MPMain.LogError(Localization.GetLog("MPMessageHandlers.PrefabDoesNotExist", ITEM_TEMP));
				return null;
			}
			itemPrefab = itemPrefabTemp;
		}
		// 构建物品实例
		var itemObj = GameObject.Instantiate(itemPrefab, transform);
		var obj = itemObj.gameObject;
		//// TODO: 电梯软父级区域 暂时禁用
		//// 移除所有 MeshCollider(镜像后会失效) 
		//bool needBuildCollider = false;
		//foreach (var meshCol in obj.GetComponentsInChildren<MeshCollider>(true)) {
		//	meshCol.enabled = false;
		//	Destroy(meshCol);
		//	needBuildCollider = true;
		//}
		//// 构建BoxCollider
		//var meshFilter = obj.GetComponentInChildren<MeshFilter>();
		//if (needBuildCollider && meshFilter != null) {
		//	var box = obj.AddComponent<BoxCollider>();
		//	box.isTrigger = true;
		//	Bounds meshBounds = meshFilter.sharedMesh.bounds;
		//	// MeshFilter 就挂在 gameObject 本身节点上
		//	if (meshFilter.gameObject == obj) {
		//		box.center = meshBounds.center;
		//		box.size = meshBounds.size;
		//	} else {
		//		// MeshFilter 挂在 gameObject 的子节点上
		//		Transform childT = meshFilter.transform;
		//		// 将子节点的本地 center 转换到 parent(gameObject) 的本地空间
		//		box.center = obj.transform.InverseTransformPoint(childT.TransformPoint(meshBounds.center));
		//		// 考虑子节点自身的相对 localScale
		//		box.size = Vector3.Scale(meshBounds.size, childT.localScale);
		//	}
		//}
		// 移除所有 Collider(电梯软父级区域 暂时移除) 
		foreach (var col in obj.GetComponentsInChildren<Collider>(true)) {
			col.enabled = false;
			Destroy(col);
		}
		// 删除生物组件 
		var denizen = obj.GetComponent<Denizen>();
		if (denizen != null) {
			denizen.enabled = false;
			Destroy(denizen);
		}
		// 禁用物理受力(仅碰撞)
		var rb = obj.GetComponent<Rigidbody>();
		if (rb != null) rb.isKinematic = true;
		// 修正位置
		if (itemTransform != null && itemTransform.TryGetValue(prefabName, out var poseData)) {
			// 沿x轴对称
			if (handType == 0) {
				obj.transform.localScale = new Vector3(
					-poseData.itemScale.x,
					poseData.itemScale.y,
					poseData.itemScale.z);

				Vector3 euler = poseData.itemRotation.eulerAngles;
				obj.transform.localRotation =
					Quaternion.Euler(euler.x, -euler.y, -euler.z);

				obj.transform.localPosition = new Vector3(
					-poseData.itemPosition.x,
					poseData.itemPosition.y,
					poseData.itemPosition.z);
			} else {
				obj.transform.localScale = poseData.itemScale;
				obj.transform.localRotation = poseData.itemRotation;
				obj.transform.localPosition = poseData.itemPosition;
			}
		} else {
			obj.transform.localScale =
				handType == 0 ? new Vector3(1, -1, 1) : Vector3.one;
			obj.transform.localRotation = Quaternion.identity;
			obj.transform.localPosition = Vector3.zero;
		}
		// 修改标签
		var tags = obj.GetComponent<ObjectTagger>();
		if (tags != null) {
			tags.RemoveTag("Item");
			tags.RemoveTag("Prop");
		}
		var item = itemObj.itemData;
		if (item != null) {
			item.itemTags.Add(MPKeys.OTHER_PLAYER_ITEM);
			item.itemTags.Add("inLocker");
		}

		obj.SetActive(false);
		return obj;
	}

	/// <summary>
	/// 立即传送
	/// </summary>
	public void TeleportToPosition(Vector3 worldPosition) {
		_isTeleporting = true;
		transform.position = worldPosition;
		_targetWorldPosition = worldPosition;
		_smoothVelocity = Vector3.zero;
		// 传送完成后重置状态(延迟一帧确保不会立即开始平滑)
		StartCoroutine(ResetTeleportFlag());

		/// <summary>
		/// 传送结束后等待一帧
		/// </summary>
		IEnumerator ResetTeleportFlag() {
			yield return null;
			_isTeleporting = false;
		}
	}
}