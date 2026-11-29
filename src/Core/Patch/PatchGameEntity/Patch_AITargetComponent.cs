using DarkMachine.AI;
using HarmonyLib;
using System;
using System.Collections.Generic;
using System.Text;
using WKMPMod.Components;

namespace WKMPMod.Patch;

[HarmonyPatch(typeof(AITargetComponent))]
public static class Patch_AITargetComponent {

	[HarmonyPostfix]
	[HarmonyPatch(nameof(AITargetComponent.CheckForTarget))]
	public static void Patch_CheckForTarget(AITargetComponent __instance) {
		TargetSyncFeature.OnCheckForTarget(__instance);
	}
}