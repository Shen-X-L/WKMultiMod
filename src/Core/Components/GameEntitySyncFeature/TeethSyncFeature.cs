using DarkMachine.AI;
using HarmonyLib;
using System;
using System.Collections;
using UnityEngine;
using WKMPMod.Core;
using WKMPMod.Data;
using WKMPMod.Patch;
using WKMPMod.RemotePlayers;
using WKMPMod.World;

namespace WKMPMod.Components;

public class TeethSyncFeature : IInitialSyncFeature, ICustomSyncFeature, IFrameUpdateFeature {
	#region[内部类]

	/// <summary>
	/// 内部状态机：所有者自行迭代，订阅者根据状态信号驱动表现层
	/// </summary>
	internal enum TeethState : byte {
		None,
		BurrowStart,    // 钻入开始 -> 关闭特效与音效/震动
		BurrowHide,     // 钻入完成 -> 隐藏几何体
		BurrowSurface,  // 钻出开始 -> 显示几何体与音效/震动
		BurrowEnd,      // 钻出完成 -> 恢复特效与解锁
		Chase,          // 追击
		Retreat,        // 逃跑
		Wander,         // 搜寻
		KillPlayer,     // 击杀玩家动画中
	}

	private enum Message : byte {
		StateChange = 0,    // 所有者 -> 所有对等端广播 TeethState
		Damage = 1,         // 所有者 -> 目标客户端单播伤害
		KillTriggered = 2,  // 受害客户端 -> 所有者单播击杀触发
	}

	#endregion

	#region[静态反射缓存]

	private static readonly AccessTools.FieldRef<DEN_Teeth, bool> _locked =
		AccessTools.FieldRefAccess<DEN_Teeth, bool>("locked");
	private static readonly Func<AIC_Teeth_Chase, IEnumerator> _killPlayerAnimation =
		AccessTools.MethodDelegate<Func<AIC_Teeth_Chase, IEnumerator>>(AccessTools.Method(typeof(AIC_Teeth_Chase), "KillPlayerAnimation"));

	private const int RESET_ANIMA_HASH = 765711723;

	#endregion

	#region[常量与运行时状态]

	public float tickRate = 0.5f;
	private float tickTime;

	private readonly DEN_Teeth _teeth;
	private readonly NetworkedGameEntity _net;
	private TeethState _state = TeethState.None;
	private bool _killAnimationStarted;

	#endregion

	public TeethSyncFeature(DEN_Teeth teeth, NetworkedGameEntity netEntity) {
		_teeth = teeth;
		_net = netEntity;
		if (_teeth != null) {
			var current = AIStateSyncFeature.OnChangeStateField(_teeth);
			AIStateSyncFeature.OnChangeStateField(_teeth) = current + OnChangeState;
		}
	}

	#region[ISyncFeature 基础实现]

	public string FeatureId => "Teeth";

	public void OnReset() {
		tickTime = 0f;
		_state = TeethState.None;
		_killAnimationStarted = false;
	}

	public void OnDestroy() {
		if (_teeth != null) {
			var current = AIStateSyncFeature.OnChangeStateField(_teeth);
			if (current != null) AIStateSyncFeature.OnChangeStateField(_teeth) = current - OnChangeState;
		}
		OnReset();
	}

	#endregion

	#region[IFrameUpdateFeature 帧更新实现]

	public void OnUpdate(float deltaTime) {
		tickTime -= deltaTime;
		if (tickTime < 0f) {
			tickTime = tickRate;
			TargetCheck();
			ResumeOwnerState();
		}
	}

	/// <summary>
	/// 订阅者成为新的所有者时 恢复原本的状态机
	/// </summary>
	private void ResumeOwnerState() {
		if (!_net.IsOwnedByMe && _teeth.GetCurrentState().name != "wait") {
			_teeth.ChangeState("wait");
			return;
		}
		if (_net.IsOwnedByMe && _teeth.GetCurrentState().name != "wait") return;

		switch (_state) {
			case TeethState.BurrowStart:
			case TeethState.BurrowHide:
				// 钻入过程被中断，重新开始原版钻地协程
				_teeth.ChangeState("burrow");
				break;

			case TeethState.BurrowSurface:
			case TeethState.BurrowEnd:
				// 钻出过程被中断，直接完成钻出
				_teeth.geoRoot.gameObject.SetActive(true);
				_teeth.handParticle.Play();
				_teeth.screenHandEffect.Play();
				_locked(_teeth) = false;
				_teeth.ChangeState("wander");
				break;
			case TeethState.Wander:
				_teeth.ChangeState("wander");
				break;
			case TeethState.Chase:
				_teeth.ChangeState("chase");
				break;

			case TeethState.Retreat:
				_teeth.ChangeState("retreat");
				break;

			case TeethState.None:
			case TeethState.KillPlayer:
			default:
				_teeth.ChangeState("wander");
				break;
		}
	}

	/// <summary>
	/// teeth索敌函数
	/// </summary>
	public void TargetCheck() {
		if (_net == null || !_net.IsOwnedByMe) return;
		// 无目标: 尝试检测
		if (!_teeth.targetComponent.HasTarget())
			_teeth.targetComponent.CheckForTarget(_teeth.transform.position, _teeth.sight.sightDistance, _teeth.sight);

		if (_teeth.targetComponent.HasTarget()) {
			// 无法记住目标: 设定为玩家
			if (!_teeth.sight.CanRemember()) {
				_teeth.targetComponent.target.Clear();
				_teeth.target = ENT_Player.GetPlayer().transform;
			} else _teeth.target = _teeth.targetComponent.target.targetTransform;
		}
	}

	#endregion

	#region[ICustomSyncFeature 信号式交互实现]

	public byte CustomIndex { get; set; }

	public void HandleCustomMessage(IDType senderId, DataReader reader, bool needReply) {
		if (_teeth == null || _net == null) return;

		var message = (Message)reader.GetByte();
		switch (message) {
			case Message.StateChange:
				HandleRemoteStateChange(senderId, reader);
				break;
			case Message.Damage:
				HandleRemoteDamage(senderId, reader);
				break;
			case Message.KillTriggered:
				HandleKillTriggered(senderId);
				break;
			default:
				MPMain.LogWarning($"[MP TeethSF] Unknown TeethSync message: {message}");
				break;
		}
	}

	public void HandleCustomReply(IDType senderId) { }

	#endregion

	#region[IInitialSyncFeature 初始化状态实现]

	public byte InitialIndex { get; set; }

	public void WriteInitialState(DataWriter writer) {
		writer.Put((byte)_state);
		writer.Put(_teeth != null && _teeth.geoRoot != null && _teeth.geoRoot.gameObject.activeSelf);
	}

	public void ReadInitialState(DataReader reader) {
		TeethState state = (TeethState)reader.GetByte();
		bool geoActive = reader.GetBool();
		if (_teeth == null || _net == null || _net.IsOwnedByMe) return;
		_state = state;
		if (_teeth.geoRoot != null) _teeth.geoRoot.gameObject.SetActive(geoActive);
	}

	#endregion

	#region[状态切换与发送]

	/// <summary>
	/// 所有者：状态机切换时同步内部状态并广播钻地阶段变化
	/// </summary>
	public void OnChangeState(string newState) {
		if (_net == null || !_net.IsOwnedByMe) return;

		TeethState mapped = newState switch {
			"chase" => TeethState.Chase,
			"retreat" => TeethState.Retreat,
			"wander" => TeethState.Wander,
			_ => _state
		};

		if (mapped != _state && (mapped == TeethState.Chase || mapped == TeethState.Retreat || mapped == TeethState.Wander)) {
			_state = mapped;
			BroadcastState(_state);
		}
	}

	/// <summary>
	/// 所有者广播钻地阶段（可在钻地流程对应节点调用）
	/// </summary>
	private void BroadcastState(TeethState state) {
		if (_net == null || !_net.IsOwnedByMe || !EnemySyncModule.Instance.IsEnabled) return;
		_state = state;
		EnemySyncModule.Instance.BroadcastCustomFeature(
			_net.InstanceId, CustomIndex,
			writer => { writer.Put((byte)Message.StateChange); writer.Put((byte)state); },
			needReply: false);
	}

	/// <summary>
	/// 订阅者收到状态切换广播，应用本地钻地显隐/特效表现
	/// </summary>
	private void HandleRemoteStateChange(IDType senderId, DataReader reader) {
		TeethState state = (TeethState)reader.GetByte();
		if (_net.IsOwnedByMe || _net.OwnerId != senderId) return;
		ChangeState(state);
	}

	private void ChangeState(TeethState state) {
		if (_net == null || _net.IsOwnedByMe || _teeth == null) return;
		switch (state) {
			case TeethState.BurrowStart:
				_locked(_teeth) = true;
				_teeth.clipHandler.PlaySound("teeth:burrowstart");
				_teeth.handParticle.Stop();
				_teeth.screenHandEffect.Stop();
				CL_CameraControl.ShakeAtPosition(_teeth.transform.position, 0.2f, 15f);
				_state = TeethState.BurrowStart;
				break;
			// 钻入完成
			case TeethState.BurrowHide:
				_teeth.geoRoot.gameObject.SetActive(false);
				_state = TeethState.BurrowHide;
				break;
			// 钻出开始
			case TeethState.BurrowSurface:
				_teeth.geoRoot.gameObject.SetActive(true);
				_teeth.clipHandler.PlaySound("teeth:burrowend");
				CL_CameraControl.ShakeAtPosition(_teeth.transform.position, 0.2f, 15f);
				_state = TeethState.BurrowSurface;
				break;
			// 钻出完成
			case TeethState.BurrowEnd:
				_teeth.handParticle.Play();
				_teeth.screenHandEffect.Play();
				_locked(_teeth) = false;
				_state = TeethState.Wander;
				break;
			// 强制钻出
			case TeethState.Wander:
				if (_state == TeethState.None || _state == TeethState.BurrowStart || _state == TeethState.BurrowHide
					|| _state == TeethState.BurrowSurface || _state == TeethState.BurrowEnd) {
					_teeth.geoRoot.gameObject.SetActive(true);
					_teeth.handParticle.Play();
					_teeth.screenHandEffect.Play();
					_locked(_teeth) = false;
				}
				_state = TeethState.Wander;
				break;

			case TeethState.Chase:
			case TeethState.Retreat:
			case TeethState.KillPlayer:
				_state = state;
				break;
		}
	}

	#endregion

	#region[伤害与击杀交互]

	/// <summary>
	/// 受害者客户端收到 Teeth 所有者发来的伤害包，应用到本地玩家
	/// </summary>
	private void HandleRemoteDamage(IDType senderId, DataReader reader) {
		float damage = reader.GetFloat();
		if (_net.OwnerId != senderId) return;

		var player = ENT_Player.GetPlayer();
		if (player == null || player.IsDead()) return;

		var info = Damageable.DamageInfo.CreateDamageInfo(damage, "teeth");
		if (player.Damage(info)) {
			SendKillTriggered();
			if(_teeth.GetState("chase") is AIC_Teeth_Chase chase) _killPlayerAnimation(chase);
		}
	}

	/// <summary>
	/// 本地玩家被 Teeth 击杀时调用，单播通知 Teeth 所有者
	/// </summary>
	public void SendKillTriggered() {
		if (_net == null || !_net.HasOwner || _net.IsOwnedByMe || !EnemySyncModule.Instance.IsEnabled) return;
		EnemySyncModule.Instance.SendCustomFeature(
			_net.OwnerId, _net.InstanceId, CustomIndex,
			writer => writer.Put((byte)Message.KillTriggered),
			needReply: false);
	}

	/// <summary>
	/// 所有者收到受害者击杀通知，执行防重入的击杀定身与动画表现
	/// </summary>
	private void HandleKillTriggered(IDType senderId) {
		if (_net == null || !_net.IsOwnedByMe || _teeth == null) return;
		if (_killAnimationStarted) return;
		_killAnimationStarted = true;
		_state = TeethState.KillPlayer;

		bool tempLocked = _locked(_teeth);
		_teeth.StartCoroutine(KillOtherPlayerAnimation());
		IEnumerator KillOtherPlayerAnimation() {
			try {
				_locked(_teeth) = true;
				yield return new WaitForSeconds(1f);
				AnimatorInterceptor.OnSetTriggerStr(_teeth.anim, "killplayer");
				yield return new WaitForSeconds(1.8f);
			} finally {
				if (_teeth != null) {
					_locked(_teeth) = tempLocked;
					AnimatorInterceptor.OnPlayHash(_teeth.anim, RESET_ANIMA_HASH, 0, 0f);
				}
				_killAnimationStarted = false;
				if (_state == TeethState.KillPlayer) _state = TeethState.Wander;
			}
		}
	}

	/// <summary>
	/// 所有者命中远端玩家或远端道具时，单播伤害消息给对应目标玩家
	/// </summary>
	public static void OnDamage(DEN_Teeth teeth, GameEntity hitEntity, float damage) {
		if (teeth == null || !EnemySyncModule.Instance.IsEnabled
			|| !teeth.TryGetComponent<NetworkedGameEntity>(out var identity)
			|| !identity.IsOwnedByMe) return;

		TeethSyncFeature teethFeature = null;
		foreach (var feature in identity.CustomSyncFeatures) {
			if (feature is TeethSyncFeature tempFeature) {
				teethFeature = tempFeature;
				break;
			}
		}
		if (teethFeature == null) return;

		IDType targetId;
		if (hitEntity is RemotePlayer remotePlayer) {
			targetId = remotePlayer.playerId;
		} else if (hitEntity is RemoteProp remoteProp) {
			if (remoteProp.remoteEntity == null) return;
			targetId = remoteProp.remoteEntity.playerId;
		} else {
			return;
		}

		EnemySyncModule.Instance.SendCustomFeature(
			targetId, teethFeature._net.InstanceId, teethFeature.CustomIndex,
			writer => { writer.Put((byte)Message.Damage); writer.Put(damage);},
			needReply: false);
	}

	#endregion
}