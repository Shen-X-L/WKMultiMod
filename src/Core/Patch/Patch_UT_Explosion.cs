using HarmonyLib;
using System;
using System.Collections.Generic;
using UnityEngine;
using WKMPMod.Data;

namespace WKMPMod.Patch;

[HarmonyPatch(typeof(UT_Explosion))]
public static class Patch_UT_Explosion {

	[HarmonyPrefix]
	[HarmonyPatch(nameof(UT_Explosion.Explode))]
	public static bool Prefix_Explode(UT_Explosion __instance) {
		if (__instance == null) return true;
		Transform originTransform = __instance.transform;
		Vector3 origin = originTransform.position;
		// 屏幕震动
		CL_CameraControl.ShakeAtPosition(origin, __instance.shakeMagnitude, __instance.shakeDistance);
		// 获取碰撞
		Collider[] colliders = Physics.OverlapSphere(origin, __instance.maxDistance, __instance.hitMask);
		if (colliders.Length == 0) return false;

		var processedEntities = new List<GameEntity>();
		List<UT_Explosion.ExplosionEffect> effects = __instance.effects;
		if (effects == null || effects.Count == 0) return false;

		for (int i = 0; i < colliders.Length; i++) {
			Collider col = colliders[i];
			if (col == null) continue;
			// 优先从 Hitbox 取实体, 否则直接从碰撞体取
			ObjectTagger tagger = col.GetComponent<ObjectTagger>();
			Hitbox hitbox = col.GetComponent<Hitbox>();
			GameEntity gameEntity = hitbox == null ? col.GetComponent<GameEntity>() : hitbox.GetGameEntity();
			// 同一个实体只处理一次
			if (gameEntity != null) {
				if (processedEntities.Contains(gameEntity)) continue;
				processedEntities.Add(gameEntity);
			}
			// 距离获取
			float distance = Vector3.Distance(origin, col.transform.position);
			if (tagger == null) continue;
			// 应用效果
			for (int e = 0; e < effects.Count; e++) {
				UT_Explosion.ExplosionEffect effect = effects[e];
				if (effect == null) continue;
				// 标签不匹配则跳过
				if (effect.hitTags == null || !tagger.HasTagInList(effect.hitTags.ToArray())) continue;
				// 跳过远程玩家标签
				if (tagger.HasTag(MPKeys.REMOTE_PLAYER_TAG)) continue;
				// 超出该效果距离则停止
				if (distance > effect.distance) break;
				// 按距离曲线计算伤害衰减
				float normalizedDist = effect.distance != 0f ? distance / effect.distance : 0f;
				float damageCurveValue = effect.damageCurve != null ? effect.damageCurve.Evaluate(normalizedDist) : 1f;
				Damageable.DamageInfo damageInfo = Damageable.DamageInfo.CreateDamageInfo(
					effect.damage * damageCurveValue * __instance.damageMult,
					__instance.damageType,
					__instance.damageTags
				);
				damageInfo.position = origin;
				if (gameEntity != null) {
					gameEntity.Damage(damageInfo);
					// 施加力 (水平 + 向上) 与随机扭矩
					float forceCurveValue = effect.forceCurve != null ? effect.forceCurve.Evaluate(normalizedDist) : 1f;
					Vector3 dir = (gameEntity.transform.position - origin).normalized;
					gameEntity.AddForce(
						dir * (effect.force * forceCurveValue) + Vector3.up * effect.upwardsForce * forceCurveValue
					);
					Rigidbody rb = col.GetComponent<Rigidbody>();
					if (rb != null) rb.AddTorque(UnityEngine.Random.insideUnitSphere * effect.torqueMultiplier * (effect.force * forceCurveValue));
					if (__instance.incendiary) gameEntity.AddEffect("fire", __instance.incendiaryAmount);
					// 命中定格
					if (effect.hitFreeze > 0f) CL_GameManager.gMan.FreezeForTime(effect.hitFreeze, 0.01f);
					break;
				}
				col.gameObject.GetComponent<Damageable>()?.Damage(damageInfo);
			}
		}
		// 阻止继续运行
		return false;
	}
}