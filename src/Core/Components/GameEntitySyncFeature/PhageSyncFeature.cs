using HarmonyLib;
using System;
using System.Collections;
using UnityEngine;
using WKMPMod.Core;
using WKMPMod.Data;
using WKMPMod.Patch;
using WKMPMod.World;

namespace WKMPMod.Components;

public class PhageSyncFeature : IStateSyncFeature, ICustomSyncFeature {
	#region[静态反射缓存]

	private static readonly Action<DEN_Phage> _onKillPlayer =
		AccessTools.MethodDelegate<Action<DEN_Phage>>(AccessTools.Method(typeof(DEN_Phage), "OnKillPlayer"));
	// 动画重置hashID
	private const int RESET_ANIMA_HASH = -554291977;

	#endregion

	#region[运行时状态]

	// 引用
	private readonly NetworkedGameEntity _netEntity;
	private readonly DEN_Phage _phage;
	// 缓存状态
	private bool _killAnimationStarted;
	private bool _canSeeTarget;
	private bool _canRememberTarget;
	private Quaternion _lastSyncedRot = Quaternion.identity;// eyeLamp 同步缓存
	private const float RotEpsilonDegrees = 5.0f; // 旋转变化阈值, 避免每帧无限发包

	#endregion

	public PhageSyncFeature(DEN_Phage phage, NetworkedGameEntity netEntity) {
		_phage = phage;
		_netEntity = netEntity;
		_lastSyncedRot = _phage.eyeLamp.transform.rotation;
		_phage.stunEvent?.AddListener(SendStunEvent);
		_phage.stunRecoverEvent?.AddListener(SendStunRecoverEvent);
	}

	#region[ISyncFeature 基础实现]

	public string FeatureId => _featureId;
	public const string _featureId = "Phage";

	public void OnReset() { }

	public void OnDestroy() {
		_phage?.stunEvent?.RemoveListener(SendStunEvent);
		_phage?.stunRecoverEvent?.RemoveListener(SendStunRecoverEvent);
	}

	#endregion

	#region[IStateSyncFeature 状态同步实现]

	public byte StateIndex { get; set; }
	public bool IsDirty =>
		_canSeeTarget != Patch_DEN_Phage.canSeeTargetField(_phage)
		|| _canRememberTarget != Patch_DEN_Phage.canRememberTargetField(_phage)
		|| Quaternion.Angle(_lastSyncedRot, _phage.eyeLamp.transform.rotation) > RotEpsilonDegrees;

	public void WriteState(DataWriter writer) {
		_canSeeTarget = Patch_DEN_Phage.canSeeTargetField(_phage);
		_canRememberTarget = Patch_DEN_Phage.canRememberTargetField(_phage);
		_lastSyncedRot = _phage.eyeLamp.transform.rotation;
		writer.Put((byte)((_canSeeTarget ? 1 : 0) | ((_canRememberTarget ? 1 : 0) << 1)));
		writer.Put(_lastSyncedRot);
	}

	public void ReadState(DataReader reader) {
		if (_phage == null) return;
		byte state = reader.Get<byte>();
		Quaternion remoteRot = reader.Get<Quaternion>();
		_canSeeTarget = (state & 1) != 0;
		_canRememberTarget = (state & 2) != 0;
		Patch_DEN_Phage.canSeeTargetField(_phage) = _canSeeTarget;
		Patch_DEN_Phage.canRememberTargetField(_phage) = _canRememberTarget;
		_phage.eyeLamp.transform.rotation = remoteRot;
		_lastSyncedRot = remoteRot;
	}

	#endregion

	#region[ICustomSyncFeature 信号式交互实现]

	public byte CustomIndex { get; set; }
	public void HandleCustomMessage(IDType senderId, DataReader reader, bool needReply) {
		var message = (Message)reader.Get<byte>();
		switch (message) {
			case Message.AttackHit:
				HandleAttackHit(senderId);
				break;
			case Message.VictimKillTriggered:
				HandleVictimKillTriggered(senderId);
				break;
			case Message.Stun:
				HandleStun();
				break;
			case Message.StunRecover:
				HandleStunRecover();
				break;
			default:
				MPMain.LogWarning($"[MP PhageSF] Unknown PhageSync message: {message}");
				break;
		}
	}

	public void HandleCustomReply(IDType senderId) {

	}

	#endregion

	#region[网络消息]

	private enum Message : byte {
		AttackHit = 0,	// 击中玩家 单播 -> 被击中玩家添加perk
		VictimKillTriggered = 1,	// 玩家被击杀 广播 -> 其他玩家进入动画
		Stun = 2,	// 噬菌体眩晕 切换状态(红灯)
		StunRecover = 3	// 噬菌体恢复 切换状态(绿灯)
	}

	/// <summary>
	/// 攻击命中其他远程玩家, 发送信号让其添加感染perk和击杀判定
	/// 接收函数: <see cref="HandleAttackHit"/>
	/// </summary>
	private void SendAttackHit(IDType targetId) {
		if (_netEntity == null || _phage == null || !_netEntity.IsOwnedByMe) return;
		EnemySyncModule.Instance.SendCustomFeature(
			targetId, _netEntity.InstanceId, CustomIndex,
			writer => { writer.Put((byte)Message.AttackHit); }, 
			needReply: false);
	}

	/// <summary>
	/// 所有者Phage眩晕 广播
	/// 接收函数: <see cref="HandleStun"/>
	/// </summary>
	private void SendStunEvent() {
		if (_netEntity == null || !_netEntity.IsOwnedByMe) return;
		// 主机触发眩晕, 向所有客户端广播
		EnemySyncModule.Instance.BroadcastCustomFeature(
			_netEntity.InstanceId, CustomIndex,
			writer => writer.Put((byte)Message.Stun),
			needReply: false);
	}

	/// <summary>
	/// 所有者Phage恢复 广播
	/// 接收函数: <see cref="HandleStunRecover"/>
	/// </summary>
	private void SendStunRecoverEvent() {
		if (_netEntity == null || !_netEntity.IsOwnedByMe) return;
		// 主机触发眩晕恢复, 向所有客户端广播
		EnemySyncModule.Instance.BroadcastCustomFeature(
			_netEntity.InstanceId, CustomIndex,
			writer => writer.Put((byte)Message.StunRecover),
			needReply: false);
	}

	/// <summary>
	/// 玩家收到所有者的 Phage攻击当前玩家
	/// 发送函数: <see cref="SendAttackHit"/>
	/// 如果击杀玩家 发送被击杀信号
	/// 接收函数: <see cref="HandleVictimKillTriggered"/>
	/// </summary>
	private void HandleAttackHit(IDType senderId) {
		// 只有 Phage 当前所有者可以发起攻击命中事件
		if (_netEntity == null || _netEntity.OwnerId != senderId) return;
		ENT_Player player = ENT_Player.GetPlayer();
		if (player == null || player.IsDead()) return;
		// 保持原版 OnAttackHit 的检查顺序
		// 进入击杀判定
		if (player.HasPerk(_phage.perkAsset.id) && player.GetPerk(_phage.perkAsset.id).stackAmount >= 3) {
			// 通知 Phage 所有者, 玩家已经进入 Phage 击杀流程	
			EnemySyncModule.Instance.SendCustomFeature(
				senderId, _netEntity.InstanceId, CustomIndex,
				writer => { writer.Put((byte)Message.VictimKillTriggered); }, needReply: false);
			// 本地玩家进入 Phage 击杀流程, 直接调用原版 OnKillPlayer 方法
			_onKillPlayer(_phage);
			return;
		}
		player.AddPerk(_phage.perkAsset, _phage.infectionAmount);
	}

	/// <summary>
	/// 所有者收到 Phage击杀玩家 设置动画行为
	/// 发送函数: <see cref="HandleAttackHit"/>
	/// </summary>
	private void HandleVictimKillTriggered(IDType senderId) {
		// 只有 Phage 的所有者负责执行权威动画和定身行为
		if (_netEntity == null || _phage == null || !_netEntity.IsOwnedByMe) return;
		// 避免重复消息导致重复启动击杀协程
		if (_killAnimationStarted) return;
		_killAnimationStarted = true;
		// 保存原始状态
		float tempSpeedMult = _phage.speedMult;
		bool tempLocked = _phage.locked;
		// 击杀其他玩家协程
		_phage.StartCoroutine(KillOtherPlayerAnimation());
		IEnumerator KillOtherPlayerAnimation() {
			_phage.speedMult = 0f;
			_phage.locked = true;
			yield return new WaitForSeconds(1f);
			AnimatorInterceptor.OnSetTriggerStr(_phage.animator, "killplayer");
			yield return new WaitForSeconds(1.8f);
			_phage.speedMult = tempSpeedMult;
			_phage.locked = tempLocked;
			// 重置状态
			AnimatorInterceptor.OnPlayHash(_phage.animator, RESET_ANIMA_HASH, 0, 0f);
		}
	}

	/// <summary>
	/// Phage眩晕
	/// 发送函数: <see cref="SendStunEvent"/>
	/// </summary>
	private void HandleStun() {
		if (_phage == null || _netEntity.IsOwnedByMe) return;
		// 客户端接收到主机的眩晕同步, 执行本地表现
		_phage.clipHandler?.PlaySound("phage:stun");
		CL_CameraControl.Shake(0.2f);
		_phage.stunEvent?.Invoke();
	}

	/// <summary>
	/// Phage恢复
	/// 发送函数: <see cref="SendStunRecoverEvent"/>
	/// </summary>
	private void HandleStunRecover() {
		if (_phage == null || _netEntity.IsOwnedByMe) return;
		// 客户端接收到主机的眩晕恢复同步
		_phage.stunRecoverEvent?.Invoke();
	}

	#endregion

	/// <summary>
	/// 噬菌体命中玩家 进行 类RPC调用
	/// </summary>
	public void PhageOnAttackHit(DEN_Phage instance, GameEntity hitEntity) {
		IDType targetId;
		if (hitEntity is RemotePlayer remotePlayer) {
			targetId = remotePlayer.playerId;
		} else if (hitEntity is RemoteProp remoteProp) {
			targetId = remoteProp.remoteEntity.playerId;
		} else return;
		SendAttackHit(targetId);
	}
}
