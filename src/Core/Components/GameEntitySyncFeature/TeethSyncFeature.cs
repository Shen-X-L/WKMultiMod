using HarmonyLib;
using System;
using System.Collections;
using System.Collections.Generic;
using System.Security.Principal;
using System.Text;
using Unity.Entities;
using UnityEngine;
using WKMPMod.Data;
using WKMPMod.World;

namespace WKMPMod.Components;

public class TeethSyncFeature : IInitialSyncFeature, ICustomSyncFeature, IFrameUpdateFeature {
	#region[内部类]

	/// <summary>
	/// 内部的状态机 订阅者使用teeth组件使用wait状态表示被接管
	/// 所有者自行迭代 订阅者使用替代状态机
	/// </summary>
	internal enum TeethState : byte {
		None,
		BurrowStart,    // TEETH钻入开始 广播 -> 关闭特效
		BurrowHide,     // TEETH钻入完成 广播 -> TEETH隐形
		BurrowSurface,  // TEETH钻出开始 广播 -> TEETH显性
		BurrowEnd,      // TEETH钻出完成 广播 -> 开启特效 (作为信号存在 运行后被Wander替代)
		Chase,          // TEETH原本状态机 追击
		Retreat,        // TEETH原本状态机 逃跑
		Wander,         // TEETH原本状态机 搜寻
		KillPlayer,     // TEETH击杀玩家动画中

	}

	private enum Message : byte {
		StateChange,	// 状态切换 广播
		Damage,			// 所有者: 其他玩家被TEETH伤害 单播
		KillTriggered,  // 订阅者: 当前玩家被TEETH击杀 单播所有者
	}

	#endregion

	#region[静态反射缓存]

	private static readonly AccessTools.FieldRef<DEN_Teeth, bool> _locked =
		AccessTools.FieldRefAccess<DEN_Teeth, bool>("locked");
	// 动画重置hashID
	private const int RESET_ANIMA_HASH = -554291977;

	#endregion

	#region[常量]
	public float tickRate = 0.5f;               // Tick 更新间隔 (秒) 
	private float tickTime;                     // Tick 计时器

	#endregion

	#region[运行时状态]

	private DEN_Teeth _teeth;
	private NetworkedGameEntity _net;
	private TeethState _state;


	#endregion

	public TeethSyncFeature(DEN_Teeth teeth, NetworkedGameEntity netEntity) {
		_teeth = teeth;
		_net = netEntity;
		AIStateSyncFeature.OnChangeStateField(teeth) += OnChangeState;
	}

	#region[ISyncFeature 基础实现]

	public string FeatureId => "Teeth";
	public void OnDestroy() {
		var onChangeStateAction = AIStateSyncFeature.OnChangeStateField(_teeth);
		if (onChangeStateAction != null) onChangeStateAction -= OnChangeState;
	}

	public void OnReset() {
	}

	#endregion

	#region[IFrameUpdateFeature 帧更新实现]

	public void OnUpdate(float deltaTime) {
		// Tick 更新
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
		if (!_net.IsOwnedByMe) return;
		if (_teeth.GetCurrentState().name != "wait") return;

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
				_teeth.ChangeState("wander");
				break;
		}
	}

	/// <summary>
	/// teeth索敌函数
	/// </summary>
	public void TargetCheck() {
		if (!_net.IsOwnedByMe) return;
	}

	#endregion

	#region[ICustomSyncFeature 信号式交互实现]

	public byte CustomIndex { get; set; }
	public void HandleCustomMessage(ulong senderId, DataReader reader, bool needReply) {
		throw new NotImplementedException();
	}

	public void HandleCustomReply(ulong senderId) {
		throw new NotImplementedException();
	}

	#endregion

	#region[IInitialSyncFeature 初始化状态实现]

	/// <summary>
	/// 该 InitialFeature 在实体内部的唯一索引编号 (0~255)
	/// </summary>
	public byte InitialIndex { get; set; }

	/// <summary>
	/// 写入当前完整状态
	/// </summary>
	public void WriteInitialState(DataWriter writer) { }

	/// <summary>
	/// 应用所有者发送的完整状态
	/// </summary>
	public void ReadInitialState(DataReader reader) { }

	#endregion

	#region[状态切换]

	/// <summary>
	/// 所有者 TEETH状态机切换时调用
	/// </summary>
	public void OnChangeState(string newState) {
		if (!_net.IsOwnedByMe) return;
	}

	/// <summary>
	/// 订阅者 进行非直接调用的TEETH状态机切换
	/// </summary>
	private void ChangeState(TeethState state) {
		if (_net.IsOwnedByMe) return;
		switch (state) {
			// 钻入开始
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
			case TeethState.Wander:
				// 强制钻出
				if (_state == TeethState.None || _state == TeethState.BurrowStart || _state == TeethState.BurrowHide
					|| _state == TeethState.BurrowSurface || _state == TeethState.BurrowEnd) {
					_teeth.geoRoot.gameObject.SetActive(true);
					_teeth.handParticle.Play();
					_teeth.screenHandEffect.Play();
					_locked(_teeth) = false;
				}
				_state = TeethState.Wander;
				break;
			case TeethState.Chase:      // 仅记录状态 不进行任何操作
			case TeethState.Retreat:        // 仅记录状态 不进行任何操作
			case TeethState.KillPlayer: // 击杀玩家动画由动画同步调用
				_state = state;
				break;
		}
	}

	#endregion

	#region[HOOK接口]

	public static void OnDamage(DEN_Teeth teeth, GameEntity hitEntity, float damage) {
		// 同步为启用
		if (!EnemySyncModule.Instance.IsEnabled
			|| !teeth.TryGetComponent<NetworkedGameEntity>(out var identity)
			|| !identity.IsOwnedByMe) return;
		// 寻找对应的 TeethSyncFeature
		TeethSyncFeature? teethFeature = null;
		foreach (var feature in identity.CustomSyncFeatures) {
			if (feature is TeethSyncFeature tempFeature) {
				teethFeature = tempFeature;
				break;
			}
		}
		if (teethFeature == null) return;
		// 查找目标ID
		IDType targetId;
		if (hitEntity is RemotePlayer remotePlayer) {
			targetId = remotePlayer.playerId;
		} else if (hitEntity is RemoteProp remoteProp) {
			targetId = remoteProp.remoteEntity.playerId;
		} else return;
		// 发送伤害消息
		EnemySyncModule.Instance.SendCustomFeature(
			targetId, teethFeature._net.InstanceId, teethFeature.CustomIndex,
			writer => { writer.Put((byte)Message.Damage); writer.Put(damage); },
			needReply: false);
	}

	#endregion
}
