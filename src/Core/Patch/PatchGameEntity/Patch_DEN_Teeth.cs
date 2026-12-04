using DarkMachine.AI;
using HarmonyLib;
using Mono.Cecil.Cil;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Text;
using UnityEngine;
using WKMPMod.Components;
using WKMPMod.Core;
using WKMPMod.World;
using OpCodes = System.Reflection.Emit.OpCodes;

namespace WKMPMod.Patch;

[HarmonyPatch(typeof(DEN_Teeth))]
public static class Patch_DEN_Teeth {
	[HarmonyPatch(nameof(DEN_Teeth.OnEnable))]
	[HarmonyPostfix]
	public static void Patch_OnEnable(DEN_Teeth __instance) {
		EnemySyncModule.Instance?.OnEntityEnabled(__instance);
	}
}


/// <summary>
/// 钻地状态机拆分hook
/// </summary>
[HarmonyPatch]
public static class Patch_AIC_Teeth_Burrow {

	private static readonly FieldInfo TeethField = AccessTools.Field(typeof(AIC_Teeth_Burrow), "teeth");
	private static readonly MethodInfo SetActiveMethod =
		AccessTools.Method(typeof(GameObject), nameof(GameObject.SetActive), new[] { typeof(bool) });

	private static readonly MethodInfo HookStart =
		AccessTools.Method(typeof(Patch_AIC_Teeth_Burrow), nameof(BurrowStart));
	private static readonly MethodInfo HookHide =
		AccessTools.Method(typeof(Patch_AIC_Teeth_Burrow), nameof(BurrowHide));
	private static readonly MethodInfo HookSurface =
		AccessTools.Method(typeof(Patch_AIC_Teeth_Burrow), nameof(BurrowSurface));
	private static readonly MethodInfo HookEnd =
		AccessTools.Method(typeof(Patch_AIC_Teeth_Burrow), nameof(BurrowEnd));

	#region[IL修改]

	/// <summary>
	/// 定位协程
	/// </summary>
	private static MethodBase TargetMethod() {
		var original = AccessTools.Method(typeof(AIC_Teeth_Burrow), "BurrowAnimation");
		var attribute = original.GetCustomAttribute<IteratorStateMachineAttribute>();
		var moveNext = AccessTools.Method(attribute.StateMachineType, "MoveNext");
		if (moveNext == null) throw new MissingMethodException($"{attribute.StateMachineType.FullName}.MoveNext not found.");
		return moveNext;
	}

	private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions, ILGenerator generator, MethodBase __originalMethod) {
		var stateMachineType = __originalMethod.DeclaringType;

		// 找到状态机中保存原始 AIC_Teeth_Burrow 实例的字段。
		var ownerField = stateMachineType
			.GetFields(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)
			.FirstOrDefault(f => f.FieldType == typeof(AIC_Teeth_Burrow));

		if (ownerField == null || TeethField == null) {
			MPMain.LogError("Failed to locate TeethBurrow state machine fields.");
			return instructions;
		}

		var codes = new List<CodeInstruction>(instructions);
		// 1. burrowstart Trigger 之后插入 BurrowStart
		InsertBeforeString(codes, "teeth:burrowstart", ownerField, HookStart);
		// 2. SetActive(false) 之后插入 BurrowHide
		InsertAfterSetActiveFalse(codes, ownerField, HookHide);
		// 3. burrowend Trigger 之前插入 BurrowSurface
		InsertBeforeString(codes, "teeth:burrowend", ownerField, HookSurface);
		// 4. ChangeState("wander") 之前插入 BurrowEnd
		InsertBeforeString(codes, "wander", ownerField, HookEnd);
		return codes;
	}

	private static IEnumerable<CodeInstruction> BuildHookCall(int ownerLocal, MethodInfo hook) {
		return new[] {
			new CodeInstruction(OpCodes.Ldloc, ownerLocal),
			new CodeInstruction(OpCodes.Ldfld, TeethField),
			new CodeInstruction(OpCodes.Call, hook)
		};
	}

	private static void InsertBeforeString(List<CodeInstruction> codes, string text, FieldInfo ownerField, MethodInfo hook) {
		int index = codes.FindIndex(ci => ci.opcode == OpCodes.Ldstr && Equals(ci.operand, text));
		if (index < 0) {
			MPMain.LogError($"TeethBurrowTranspiler: string anchor not found: {text}");
			return;
		}
		codes.InsertRange(index + 1, BuildHookCall(1, hook));
	}

	private static void InsertAfterSetActiveFalse(List<CodeInstruction> codes, FieldInfo ownerField, MethodInfo hook) {
		int index = -1;
		for (int i = 0; i < codes.Count - 1; i++) {
			if (codes[i].opcode == OpCodes.Ldc_I4_0 && codes[i + 1].Calls(SetActiveMethod)) {
				index = i + 2;
				break;
			}
		}
		if (index < 0) {
			MPMain.LogError("TeethBurrowTranspiler: SetActive(false) anchor not found.");
			return;
		}
		codes.InsertRange(index + 1, BuildHookCall(1, hook));
	}

	#endregion

	#region[HOOK桥接调用]

	private static void BurrowStart(DEN_Teeth teeth) {
		if (!teeth.TryGetComponent<NetworkedGameEntity>(out var netEntity)) return;
		foreach (var feature in netEntity.Features)
			if (feature is TeethSyncFeature teethFeature) teethFeature.OnChangeState("BurrowStart");
	}
	private static void BurrowHide(DEN_Teeth teeth) {
		if (!teeth.TryGetComponent<NetworkedGameEntity>(out var netEntity)) return;
		foreach (var feature in netEntity.Features)
			if (feature is TeethSyncFeature teethFeature) teethFeature.OnChangeState("BurrowHide");
	}
	private static void BurrowSurface(DEN_Teeth teeth) {
		if (!teeth.TryGetComponent<NetworkedGameEntity>(out var netEntity)) return;
		foreach (var feature in netEntity.Features)
			if (feature is TeethSyncFeature teethFeature) teethFeature.OnChangeState("BurrowSurface");
	}
	private static void BurrowEnd(DEN_Teeth teeth) {
		if (!teeth.TryGetComponent<NetworkedGameEntity>(out var netEntity)) return;
		foreach (var feature in netEntity.Features)
			if (feature is TeethSyncFeature teethFeature) teethFeature.OnChangeState("BurrowEnd");
	}

	#endregion
}

[HarmonyPatch(typeof(AIC_Teeth_Chase))]
public static class Patch_AIC_Teeth_Chase {
	private static readonly FieldInfo TeethField = AccessTools.Field(typeof(AIC_Teeth_Chase), "teeth");

	private static readonly MethodInfo OnDamageMethod = AccessTools.Method(
		typeof(Patch_AIC_Teeth_Chase), nameof(OnDamage),
		new[] { typeof(DEN_Teeth), typeof(GameEntity), typeof(float) });

	private static readonly MethodInfo DamageMethod = AccessTools.Method(
		typeof(GameEntity), nameof(GameEntity.Damage),
		new[] { typeof(Damageable.DamageInfo) }
	);

	[HarmonyPatch(nameof(AIC_Teeth_Chase.Execute))]
	[HarmonyTranspiler]
	private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions) {
		if (TeethField == null) throw new MissingFieldException(typeof(AIC_Teeth_Chase).FullName, "teeth");
		if (OnDamageMethod == null) throw new MissingMethodException(typeof(Patch_AIC_Teeth_Chase).FullName, nameof(OnDamage));
		if (DamageMethod == null) throw new MissingMethodException(typeof(GameEntity).FullName, nameof(GameEntity.Damage));

		var codes = instructions.ToList();
		int damageCallIndex = -1;
		int matchCount = 0;

		for (int i = 0; i < codes.Count; i++) {
			if (codes[i].opcode != OpCodes.Callvirt && codes[i].opcode != OpCodes.Call
				|| !Equals(codes[i].operand, DamageMethod)) continue;
			damageCallIndex = i;
			matchCount++;
		}

		if (matchCount != 1 || damageCallIndex < 2)
			throw new InvalidOperationException($"AIC_Teeth_Chase.Execute: GameEntity.Damage anchor expected once, found {matchCount}.");

		// 从 Damage 调用往前找对应的 ldloc.3（IL_0628）
		int insertIndex = -1;
		for (int i = damageCallIndex - 1; i >= 0; i--) {
			if (codes[i].opcode == OpCodes.Ldloc_3) {
				insertIndex = i;
				break;
			}
		}

		if (insertIndex == -1 || insertIndex + 1 >= codes.Count)
			throw new InvalidOperationException("AIC_Teeth_Chase.Execute: failed to locate target local before Damage call.");

		var targetLoad = codes[insertIndex];
		var damageLoad = codes[insertIndex + 1];

		var injected = new List<CodeInstruction> {
			new CodeInstruction(OpCodes.Ldarg_0),
			new CodeInstruction(OpCodes.Ldfld, TeethField),
			new CodeInstruction(targetLoad.opcode, targetLoad.operand),
			new CodeInstruction(damageLoad.opcode, damageLoad.operand),
			new CodeInstruction(OpCodes.Call, OnDamageMethod)
		};

		injected[0].MoveLabelsFrom(targetLoad);
		injected[0].MoveBlocksFrom(targetLoad);

		codes.InsertRange(insertIndex, injected);
		return codes;
	}

	public static void OnDamage(DEN_Teeth teeth, GameEntity targetEntity, float attackDamage) {
		TeethSyncFeature.OnDamage(teeth, targetEntity, attackDamage);
	}
}
