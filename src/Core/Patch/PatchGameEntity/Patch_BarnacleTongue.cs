using HarmonyLib;
using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using UnityEngine;
using WKMPMod.Components;
using WKMPMod.Core;

namespace WKMPMod.Patch;

/// <summary>
/// 藤壶触手同步的补丁入口, 逻辑见 <see cref="BarnacleTongueSyncFeature"/>
/// </summary>
[HarmonyPatch(typeof(Barnacle_Tongue_Basic))]
public class Patch_BarnacleTongue {
	private static bool _cutting;

	[HarmonyPatch("AI")]
	[HarmonyPrefix]
	static bool AI_Prefix(Barnacle_Tongue_Basic __instance) =>
		!BarnacleTongueSyncFeature.TryGet(__instance, out var feature, out byte index) || feature.AllowAI(__instance, index);

	[HarmonyPatch(nameof(Barnacle_Tongue_Basic.Update))]
	[HarmonyPrefix]
	static void Update_Prefix(Barnacle_Tongue_Basic __instance) {
		if (BarnacleTongueSyncFeature.TryGet(__instance, out _, out _)) BarnacleTongueSyncFeature.SnapResting(__instance);
	}

	[HarmonyPatch(nameof(Barnacle_Tongue_Basic.Update))]
	[HarmonyPostfix]
	static void Update_Postfix(Barnacle_Tongue_Basic __instance) {
		if (BarnacleTongueSyncFeature.TryGet(__instance, out var feature, out byte index)) feature.AfterUpdate(__instance, index);
	}

	[HarmonyPatch(nameof(Barnacle_Tongue_Basic.Extend))]
	[HarmonyPostfix]
	static void Extend_Postfix(Barnacle_Tongue_Basic __instance) {
		if (BarnacleTongueSyncFeature.TryGet(__instance, out var feature, out byte index)) feature.OnExtend(__instance, index);
	}

	[HarmonyPatch(nameof(Barnacle_Tongue_Basic.Retract))]
	[HarmonyPrefix]
	static void Retract_Prefix(Barnacle_Tongue_Basic __instance, out bool __state) {
		var grabbed = BarnacleTongueSyncFeature.Grabbed(__instance);
		__state = grabbed != null && grabbed == ENT_Player.GetPlayer();
	}

	[HarmonyPatch(nameof(Barnacle_Tongue_Basic.Retract))]
	[HarmonyPostfix]
	static void Retract_Postfix(Barnacle_Tongue_Basic __instance, bool __state) {
		if (BarnacleTongueSyncFeature.TryGet(__instance, out var feature, out byte index)) feature.OnRetract(index, __state, _cutting);
	}

	// 触手被打断 (打到触手 / 藤壶受伤松开): 对正被抓的人也生效
	[HarmonyPatch(nameof(Barnacle_Tongue_Basic.KillTongue))]
	[HarmonyPrefix]
	static void KillTongue_Prefix() => _cutting = true;

	[HarmonyPatch(nameof(Barnacle_Tongue_Basic.KillTongue))]
	[HarmonyFinalizer]
	static Exception KillTongue_Finalizer(Exception __exception) {
		_cutting = false;
		return __exception;
	}

	[HarmonyPatch("ScanForHitEntity")]
	[HarmonyPrefix]
	static bool Scan_Prefix(Barnacle_Tongue_Basic __instance) =>
		!BarnacleTongueSyncFeature.TryGet(__instance, out var feature, out byte index) || feature.AllowScan(__instance, index);

	[HarmonyPatch("ScanForHitEntity")]
	[HarmonyPostfix]
	static void Scan_Postfix(Barnacle_Tongue_Basic __instance) {
		if (BarnacleTongueSyncFeature.TryGet(__instance, out var feature, out byte index)) feature.AfterScan(__instance, index);
	}

	// 瞄准: 原版 FindTarget 只瞄本机玩家. 前缀选出目标 (所有者端可能是更近的远程玩家),
	// IL 把 FindTarget 里的 ENT_Player.playerObject 换成选出的目标, 原版逻辑 (速度提前量、散布、射线) 只跑一遍
	[HarmonyPatch(nameof(Barnacle_Tongue_Basic.FindTarget))]
	[HarmonyPrefix]
	static void FindTarget_Prefix(Barnacle_Tongue_Basic __instance){
		if (BarnacleTongueSyncFeature.TryGet(__instance, out var feature, out _)) feature.BeginFindTarget(__instance);
	}
	
	[HarmonyPatch(nameof(Barnacle_Tongue_Basic.FindTarget))]
	[HarmonyFinalizer]
	static Exception FindTarget_Finalizer(Exception __exception) {
		BarnacleTongueSyncFeature.EndFindTarget();
		return __exception;
	}
	
	[HarmonyPatch(nameof(Barnacle_Tongue_Basic.FindTarget))]
	[HarmonyTranspiler]
	static IEnumerable<CodeInstruction> FindTarget_Transpiler(IEnumerable<CodeInstruction> instructions) {
		var playerObject = AccessTools.Field(typeof(ENT_Player), nameof(ENT_Player.playerObject));
		var cCon = AccessTools.Field(typeof(ENT_Player), nameof(ENT_Player.cCon));
		var getTransform = AccessTools.PropertyGetter(typeof(Component), nameof(Component.transform));
		var getVelocity = AccessTools.PropertyGetter(typeof(CharacterController), nameof(CharacterController.velocity));
		var aimTransform = AccessTools.Method(typeof(BarnacleTongueSyncFeature), nameof(BarnacleTongueSyncFeature.AimTransform));
		var aimVelocity = AccessTools.Method(typeof(BarnacleTongueSyncFeature), nameof(BarnacleTongueSyncFeature.AimVelocity));

		var codes = new List<CodeInstruction>(instructions);
		var result = new List<CodeInstruction>(codes.Count);
		int transforms = 0, velocities = 0, nullChecks = 0;
		for (int i = 0; i < codes.Count; i++) {
			var code = codes[i];
			if (!code.LoadsField(playerObject)) {
				result.Add(code);
				continue;
			}
			// playerObject.cCon.velocity → AimVelocity()
			if (i + 2 < codes.Count && codes[i + 1].LoadsField(cCon) && codes[i + 2].Calls(getVelocity)) {
				result.Add(new CodeInstruction(OpCodes.Call, aimVelocity).MoveLabelsFrom(code));
				velocities++;
				i += 2;
				continue;
			}
			// playerObject.transform → AimTransform()
			if (i + 1 < codes.Count && codes[i + 1].Calls(getTransform)) {
				result.Add(new CodeInstruction(OpCodes.Call, aimTransform).MoveLabelsFrom(code));
				transforms++;
				i += 1;
				continue;
			}
			// playerObject != null → AimTransform() != null (UnityEngine.Object 比较)
			if (i + 1 < codes.Count && codes[i + 1].opcode == OpCodes.Ldnull) {
				result.Add(new CodeInstruction(OpCodes.Call, aimTransform).MoveLabelsFrom(code));
				nullChecks++;
				continue;
			}
			// 不认识的用法: 放弃替换, 保持原版 (只瞄本机玩家)
			MPMain.LogWarning($"[MP BarnacleTongue] FindTarget IL changed (unknown use of playerObject at {i}), aiming at remote players disabled");
			return codes;
		}
		if (transforms == 0 || velocities == 0) {
			MPMain.LogWarning($"[MP BarnacleTongue] FindTarget IL changed (transform {transforms}, velocity {velocities}), aiming at remote players disabled");
			return codes;
		}
		MPMain.LogDebug($"[MP BarnacleTongue] FindTarget aim target replaced: transform {transforms}, velocity {velocities}, null check {nullChecks}");
		return result;
	}
}
