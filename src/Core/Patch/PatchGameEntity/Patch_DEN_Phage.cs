using HarmonyLib;
using System;
using UnityEngine;
using WKMPMod.Components;
using WKMPMod.Core;
using WKMPMod.World;

namespace WKMPMod.Patch;

/// <summary>
/// 噬菌体
/// </summary>
[HarmonyPatch(typeof(DEN_Phage))]
public static class Patch_DEN_Phage {
	public static readonly AccessTools.FieldRef<DEN_BasicNavigator, bool> canSeeTargetField =
		AccessTools.FieldRefAccess<DEN_BasicNavigator, bool>("canSeeTarget");
	public static readonly AccessTools.FieldRef<DEN_BasicNavigator, bool> canRememberTargetField =
		AccessTools.FieldRefAccess<DEN_BasicNavigator, bool>("canRememberTarget");
	private static readonly AccessTools.FieldRef<DEN_Phage, float> _lookBlendField =
		AccessTools.FieldRefAccess<DEN_Phage, float>("lookBlend");
	private static readonly AccessTools.FieldRef<DEN_Phage, BuffContainer> _lookDebuffField =
		AccessTools.FieldRefAccess<DEN_Phage, BuffContainer>("lookDebuff");
	private static readonly AccessTools.FieldRef<DEN_Phage, float> _stunTimeField =
		AccessTools.FieldRefAccess<DEN_Phage, float>("stunTime");

	private static readonly Action<DEN_Phage> InvokeDataLerp =
		AccessTools.MethodDelegate<Action<DEN_Phage>>(AccessTools.Method(typeof(DEN_Phage), "DataLerp"));

	[HarmonyPatch("OnAttackHit")]
	[HarmonyPrefix]
	public static void Patch_OnAttackHit(DEN_Phage __instance, GameEntity hitEntity) {
		if (!EnemySyncModule.Instance.IsEnabled
			|| !EnemySyncModule.TryGetNetworked(__instance.gameObject.GetInstanceID(), out var netEntity)
			|| !netEntity.IsOwnedByMe) return;
		// 查找噬菌体模块, 发送攻击命中消息
		foreach (var feature in netEntity.CustomSyncFeatures)
			if (feature is PhageSyncFeature phageFeature) {
				phageFeature.PhageOnAttackHit(__instance, hitEntity);
				return;
			}
	}

	[HarmonyPatch(nameof(DEN_Phage.Damage))]
	[HarmonyPrefix]
	public static void Patch_Damage(DEN_Phage __instance, Damageable.DamageInfo info) {
		EnemySyncModule.Instance.SendEnemyDamage(__instance, info);
	}

	[HarmonyPatch(nameof(DEN_Phage.LookCheck))]
	[HarmonyPrefix]
	public static bool Patch_LookCheck(DEN_Phage __instance) {
		MPMain.LogDebug($"target: {__instance.target} player: {ENT_Player.GetPlayer()?.transform} isEqual: {__instance.target == ENT_Player.GetPlayer().transform}");
		// 索敌为玩家时 正常执行
		if (__instance.target == ENT_Player.GetPlayer().transform) return true;
		// 获取并更新 lookBlend (等价于 lookBlend = Mathf.Lerp(lookBlend, 0, Time.deltaTime))
		float currentBlend = _lookBlendField(__instance);
		float newBlend = Mathf.Lerp(currentBlend, 0f, Time.deltaTime);
		_lookBlendField(__instance) = newBlend;
		// 获取 lookDebuff 并调用 SetMultiplier
		BuffContainer debuff = _lookDebuffField(__instance);
		if (debuff != null) debuff.SetMultiplier(newBlend);
		// 相机抖动: 视线丢失时抖动相机,抖动幅度随 lookBlend 变化
		ENT_Player.playerObject.camRoot.ShakeCamera(__instance.lookCamShake * newBlend * (Mathf.Sin(Time.time * 3f) + 1f) * Time.deltaTime);
		// 调用私有方法 DataLerp()
		InvokeDataLerp(__instance);
		return false;
	}

	[HarmonyPatch(nameof(DEN_Phage.Update))]
	[HarmonyPrefix]
	public static bool Patch_Update(DEN_Phage __instance) {
		if (!__instance.locked) return true;
		float stunTime = _stunTimeField(__instance);
		if (stunTime > 0f) {
			stunTime -= Time.deltaTime;
			if (stunTime <= 0f) __instance.stunRecoverEvent.Invoke();
			_stunTimeField(__instance) = stunTime;
		}
		return false;
	}
}
