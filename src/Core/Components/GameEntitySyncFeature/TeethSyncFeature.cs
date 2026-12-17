using DarkMachine.AI;
using HarmonyLib;
using Steamworks;
using Steamworks.Data;
using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Security.Principal;
using UnityEngine;
using UnityEngine.InputSystem.LowLevel;
using WKMPMod.Core;
using WKMPMod.Data;
using WKMPMod.NetWork;
using WKMPMod.Patch;
using WKMPMod.RemotePlayers;
using WKMPMod.World;

namespace WKMPMod.Components;

public class TeethSyncFeature : IInitialSyncFeature, ICustomSyncFeature, IFrameUpdateFeature {
	#region[内部类]

	/// <summary>
	/// 内部状态机: 所有者自行迭代, 订阅者根据状态信号驱动表现层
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
	private Coroutine _killAnimationRoutine;


	#endregion

	#region[索敌与仇恨]

	private readonly Dictionary<IDType, float> _threatByPlayer = new();

	private const float MaxTargetDistance = 30.0f;	// 最大索敌距离
	private const float ThreatDecayPerSecond = 1f;	// 每秒仇恨衰减量
	private const float ThreatPerDamage = 3.0f;		// 每点伤害转化仇恨倍率
	private const float DistanceWeight = 1.0f;		// 距离惩罚权重
	private const float CurrentTargetBonus = 5f;	// 当前锁定目标额外加分

	#endregion

	public TeethSyncFeature(DEN_Teeth teeth, NetworkedGameEntity netEntity) {
		_teeth = teeth;
		_net = netEntity;
		if (_teeth != null) {
			var current = AIStateSyncFeature.OnChangeStateField(_teeth);
			AIStateSyncFeature.OnChangeStateField(_teeth) = current + OnChangeState;
		}
		EventBusNet.OnLobbyMemberLeave += OnLobbyMemberLeave;
	}

	#region[ISyncFeature 基础实现]

	public string FeatureId => "Teeth";

	public void OnReset() {
		tickTime = 0f;
		_state = TeethState.None;
		_killAnimationStarted = false;
		_threatByPlayer.Clear();
		StopKillAnimationRoutine();
	}

	public void OnDestroy() {
		EventBusNet.OnLobbyMemberLeave -= OnLobbyMemberLeave;
		if (_teeth != null) {
			var current = AIStateSyncFeature.OnChangeStateField(_teeth);
			if (current != null) AIStateSyncFeature.OnChangeStateField(_teeth) = current - OnChangeState;
		}
		OnReset();
	}

	#endregion

	#region[IFrameUpdateFeature 帧更新实现]

	public void OnUpdate(float deltaTime) {
		UpdateThreatDecay(deltaTime);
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
		if (!_net.IsOwnedByMe) {
			if(_teeth.GetCurrentState().name != "wait")
				_teeth.ChangeState("wait");
			return;
		}
		if (_net.IsOwnedByMe && _teeth.GetCurrentState().name != "wait") return;

		switch (_state) {
			case TeethState.BurrowStart:
			case TeethState.BurrowHide:
				// 钻入过程被中断, 重新开始原版钻地协程
				_teeth.ChangeState("burrow");
				break;

			case TeethState.BurrowSurface:
			case TeethState.BurrowEnd:
				// 钻出过程被中断, 直接完成钻出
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

	private void UpdateThreatDecay(float deltaTime) {
		if (_threatByPlayer.Count == 0 || ThreatDecayPerSecond <= 0f) return;
		float decay = ThreatDecayPerSecond * deltaTime;
		// 直接收集需移除的 key 避免边遍历边改字典
		List<IDType> toRemove = null;
		List<(IDType key, float value)> toUpdate = null;
		foreach (var kvp in _threatByPlayer) {
			float next = kvp.Value - decay;
			if (next <= 0.01f) {
				toRemove ??= new List<IDType>();
				toRemove.Add(kvp.Key);
			} else {
				toUpdate ??= new List<(IDType, float)>();
				toUpdate.Add((kvp.Key, next));
			}
		}
		// 遍历结束后再修改
		if (toUpdate != null) for (int i = 0; i < toUpdate.Count; i++)
			_threatByPlayer[toUpdate[i].key] = toUpdate[i].value;

		if (toRemove != null) for (int i = 0; i < toRemove.Count; i++)
			_threatByPlayer.Remove(toRemove[i]);
	}

	/// <summary>
	/// teeth索敌函数
	/// </summary>
	public void TargetCheck() {
		if (_net == null || !_net.IsOwnedByMe || _teeth == null || _killAnimationStarted) return;
		Transform origin = _teeth.transform;	
		Transform currentTarget = _teeth.target;	// 当前目标
		// 最佳目标和分数
		Transform bestTransform = null;
		float bestScore = float.NegativeInfinity;
		// 1. 评估本地玩家
		var localPlayer = ENT_Player.GetPlayer();
		if (localPlayer != null && !localPlayer.IsDead() && localPlayer.gameObject.activeInHierarchy) {
			if (TryEvaluateCandidate(localPlayer.transform, MPSteamworks.UserSteamId, out float score) && score > bestScore) {
				bestScore = score;
				bestTransform = localPlayer.transform;
			}
		}
		// 2. 评估远端订阅玩家
		if (EnemySyncModule.TryGetSubscribers(_net.InstanceId, out var subscribers) && subscribers != null) {
			foreach (var kvp in RPManager.Instance.Players) {
				var rp = kvp.Value;
				if (rp == null || rp.remoteBody == null || !rp.remoteBody.gameObject.activeInHierarchy) continue;
				if (!subscribers.Contains(rp.PlayerId)) continue;
				Transform t = rp.remoteBody.transform;
				// 分数更高且可见
				if (TryEvaluateCandidate(t, rp.PlayerId, out float score) 
					&& score > bestScore && _teeth.sight.CanSeeTarget(t)) {
					bestScore = score;
					bestTransform = t;
				}
			}
		}
		// 3. 无有效候选时回退默认本地玩家, 否则直接赋最高分目标
		_teeth.target = bestTransform != null ? bestTransform : ENT_Player.GetPlayer()?.transform;

		bool TryEvaluateCandidate(Transform candidate, IDType playerId, out float score) {
			score = float.NegativeInfinity;
			if (candidate == null) return false;
			// 距离分数 距离>30则不为目标
			float dist = Vector3.Distance(origin.position, candidate.position);
			if (dist > MaxTargetDistance) return false;
			// 仇恨值
			float threat = _threatByPlayer.TryGetValue(playerId, out float val) ? val : 0f;
			// 当前目标额外仇恨
			bool isCurrentTarget = candidate == currentTarget;
			float bonus = isCurrentTarget ? CurrentTargetBonus : 0f;
			score = threat - dist * DistanceWeight + bonus;
			return true;
		}
	}

	#endregion

	#region[ICustomSyncFeature 信号式交互实现]

	public byte CustomIndex { get; set; }

	public void HandleCustomMessage(IDType senderId, DataReader reader, bool needReply) {
		if (_teeth == null || _net == null) return;

		var message = (Message)reader.Get<byte>();
		switch (message) {
			case Message.StateChange:
				HandleStateChange(senderId, reader);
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
		TeethState state = (TeethState)reader.Get<byte>();
		bool geoActive = reader.GetBool();
		if (_teeth == null || _net == null || _net.IsOwnedByMe) return;
		_state = state;
		if (_teeth.geoRoot != null) _teeth.geoRoot.gameObject.SetActive(geoActive);
		ChangeState(state);
	}

	#endregion

	#region[状态切换与发送]

	/// <summary>
	/// 所有者: 状态机切换时同步内部状态并广播钻地阶段变化
	/// </summary>
	public void OnChangeState(string newState) {
		MPMain.LogTest($"OnChangeState: {newState}");
		if (_net == null || !_net.IsOwnedByMe) return;

		TeethState mapped = newState switch {
			"burrowStart" => TeethState.BurrowStart,
			"burrowHide" => TeethState.BurrowHide,
			"burrowSurface" => TeethState.BurrowSurface,
			"burrowEnd" => TeethState.BurrowEnd,
			"chase" => TeethState.Chase,
			"retreat" => TeethState.Retreat,
			"wander" => TeethState.Wander,
			"killPlayer" => TeethState.KillPlayer,
			_ => _state
		};

		if (mapped != _state && (mapped == TeethState.Chase || mapped == TeethState.Retreat || mapped == TeethState.Wander)) {
			_state = mapped;
			BroadcastState(_state);
		}
	}

	/// <summary>
	/// 所有者广播状态机阶段 (可在钻地流程对应节点调用)
	/// 接收函数: <see cref="HandleStateChange"/>
	/// </summary>
	private void BroadcastState(TeethState state) {
		MPMain.LogTest($"BroadcastState: {state}");
		if (_net == null || !_net.IsOwnedByMe || !EnemySyncModule.Instance.IsEnabled) return;
		_state = state;
		EnemySyncModule.Instance.BroadcastCustomFeature(
			_net.InstanceId, CustomIndex,
			writer => { writer.Put((byte)Message.StateChange); writer.Put((byte)state); },
			needReply: false);
	}

	/// <summary>
	/// 订阅者收到状态切换广播, 应用本地钻地显隐/特效表现
	/// 发送函数: <see cref="BroadcastState"/>
	/// </summary>
	private void HandleStateChange(IDType senderId, DataReader reader) {
		TeethState state = (TeethState)reader.Get<byte>();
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
	/// 所有者命中远端玩家或远端道具时, 单播伤害消息给对应目标玩家
	/// 接收函数: <see cref="HandleRemoteDamage"/>
	/// </summary>
	public void OnAttackHit(DEN_Teeth teeth, GameEntity hitEntity, float damage) {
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
			targetId, _net.InstanceId, CustomIndex,
			writer => { writer.Put((byte)Message.Damage); writer.Put(damage); },
			needReply: false);
	}

	/// <summary>
	/// 受害者客户端收到 Teeth 所有者发来的伤害包, 应用到本地玩家
	/// 发送函数: <see cref="OnAttackHit"/>
	/// </summary>
	private void HandleRemoteDamage(IDType senderId, DataReader reader) {
		float damage = reader.Get<float>();
		if (_net.OwnerId != senderId) return;
		var player = ENT_Player.GetPlayer();
		if (player == null || player.IsDead()) return;
		// 构建伤害
		var info = Damageable.DamageInfo.CreateDamageInfo(damage, "teeth");
		bool isKill = player.Damage(info);
		// 击杀判定
		if (isKill) {
			SendKillTriggered();
			if (_killAnimationRoutine == null && _teeth.GetState("chase") is AIC_Teeth_Chase chase) 
				_killAnimationRoutine = _teeth.StartCoroutine(RunKillPlayerAnimation(chase));
		}
	}

	private IEnumerator RunKillPlayerAnimation(AIC_Teeth_Chase chase) {
		try {
			IEnumerator inner = _killPlayerAnimation?.Invoke(chase);
			if (inner != null) {
				while (inner.MoveNext())  yield return inner.Current;
			}
		} finally {
			_killAnimationRoutine = null;
		}
	}

	private void StopKillAnimationRoutine() {
		if (_killAnimationRoutine != null && _teeth != null) 
			_teeth.StopCoroutine(_killAnimationRoutine);
		_killAnimationRoutine = null;
	}

	/// <summary>
	/// 本地玩家被 Teeth 击杀时调用, 单播通知 Teeth 所有者
	/// 接收函数: <see cref="HandleKillTriggered"/>
	/// </summary>
	public void SendKillTriggered() {
		if (_net == null || !_net.HasOwner || _net.IsOwnedByMe || !EnemySyncModule.Instance.IsEnabled) return;
		EnemySyncModule.Instance.SendCustomFeature(
			_net.OwnerId, _net.InstanceId, CustomIndex,
			writer => writer.Put((byte)Message.KillTriggered),
			needReply: false);
	}

	/// <summary>
	/// 所有者收到受害者击杀通知, 执行防重入的击杀定身与动画表现
	/// 发送函数: <see cref="SendKillTriggered"/>
	/// </summary>
	private void HandleKillTriggered(IDType senderId) {
		MPMain.LogTest("HandleKillTriggered");
		if (_net == null || !_net.IsOwnedByMe || _teeth == null) return;
		if (_killAnimationStarted) return;
		_killAnimationStarted = true;
		_state = TeethState.KillPlayer;

		bool tempLocked = _locked(_teeth);
		_teeth.StartCoroutine(KillOtherPlayerAnimation());
		IEnumerator KillOtherPlayerAnimation() {
			try {
				OnChangeState("killPlayer");
				_locked(_teeth) = true;
				AnimatorInterceptor.OnSetTriggerStr(_teeth.anim, "killplayer");
				yield return new WaitForSeconds(2.8f);
			} finally {
				if (_teeth != null) {
					_locked(_teeth) = tempLocked;
					AnimatorInterceptor.OnPlayHash(_teeth.anim, RESET_ANIMA_HASH, 0, 0f);
				}
				_killAnimationStarted = false;
				if (_state == TeethState.KillPlayer) OnChangeState("wander"); ;
			}
		}
	}

	#endregion

	#region[索敌与仇恨]

	/// <summary>
	/// 玩家离线时移除索敌字典
	/// </summary>
	private void OnLobbyMemberLeave(Friend friend) {
		IDType leftPlayerId = friend.Id;
		if (leftPlayerId == 0) return;

		_threatByPlayer.Remove(leftPlayerId);

		if (_teeth != null && _teeth.target != null && RPManager.Instance != null) {
			if (RPManager.Instance.Players.TryGetValue(leftPlayerId, out var rp)
				&& rp?.remotePlayer != null
				&& _teeth.target == rp.remotePlayer.transform) {
				_teeth.target = null;
			}
		}
	}

	/// <summary>
	/// TEETH受到远程/本地玩家给予的伤害
	/// </summary>
	public void OnDamage(Damageable.DamageInfo info) {
		if (!_net.IsOwnedByMe) return;
		// 伤害来源ID
		IDType attackerId;
		if (info.sourceEntity == null) {
			return;
		} else if (info.sourceEntity is ENT_Player entPlayer) {
			attackerId = MPSteamworks.UserSteamId;
		} else if (info.sourceEntity is RemotePlayer remotePlayer) {
			attackerId = remotePlayer.playerId;
		} else if (info.sourceEntity is RemoteProp remoteProp) {
			if (remoteProp.remoteEntity == null) return;
			attackerId = remoteProp.remoteEntity.playerId;
		} else return;
		float current = _threatByPlayer.TryGetValue(attackerId, out float t) ? t : 0f;
		_threatByPlayer[attackerId] = current + info.amount * ThreatPerDamage;
	}

	#endregion
}