using DG.Tweening.Plugins.Core;
using System;
using System.Collections.Generic;
using System.Text;
using UnityEngine;
using UnityEngine.UIElements;
using WKMPMod.Core;

namespace WKMPMod.Util;

public static class MPUtil {

	/// <summary>
	/// 通过预制体名称获取物品预制体
	/// </summary>
	/// <param name="prefabName">预制体资源名称</param>
	public static bool TryGetItemPrefab(string prefabName, out Item_Object item) {
		item = null;
		// 参数防御校验
		if (string.IsNullOrEmpty(prefabName)) {
			MPMain.LogWarning("[MP] prefabName is null or empty.");
			return false;
		}

		// 双重检测获取 Item_Object 组件
		Item_Object itemObject = null;
		try {
			// 优先使用专用的 Item_Object 查找机制
			itemObject = CL_AssetManager.GetItemObjectPrefab(prefabName);
		} catch (Exception e) {
			MPMain.LogError("[MP] " + e.ToString());
		}
		if (itemObject == null) {
			// 备用: 从通用 GameObject 中获取组件
			GameObject go = CL_AssetManager.GetAssetGameObject(prefabName);
			itemObject = go?.GetComponent<Item_Object>();
		}
		if (itemObject == null || itemObject.itemData == null) {
			MPMain.LogError($"[MP] Item_Object or itemData not found for prefab '{prefabName}'");
			return false;
		}

		item = itemObject;
		return true;
	}

	private const ulong FNV_offset_basis = 14695981039346656037UL;
	private const ulong FNV_prime = 1099511628211UL;

	/// <summary>
	/// FNV-1a 64位哈希 (零 GC, 结果跨平台绝对一致)
	/// </summary>
	public static unsafe ulong Hash64(ReadOnlySpan<char> str) {
		if (str.IsEmpty) return 0;

		ulong hash = FNV_offset_basis;
		fixed (char* ptr = str) {
			char* current = ptr;
			char* end = ptr + str.Length;

			while (current < end) {
				hash ^= *current;
				hash *= FNV_prime;
				current++;
			}
		}
		return hash;
	}

	private const uint FNV_offset_basis32 = 2166136261U;
	private const uint FNV_prime32 = 16777619U;

	public static unsafe uint Hash32(ReadOnlySpan<char> str) {
		if (str.IsEmpty) return 0;

		uint hash = FNV_offset_basis32;
		fixed (char* ptr = str) {
			char* current = ptr;
			char* end = ptr + str.Length;

			while (current < end) {
				hash ^= *current;
				hash *= FNV_prime32;
				current++;
			}
		}
		return hash;
	}

	#region[对象名称获取与路径构建]

	/// <summary>
	/// 标准化PrefabKey
	/// 去除空格和Unity实例化后附加的(Clone)后缀<br/>
	///
	/// Normalizes a prefab key
	/// Removes whitespace and Unity's instantiated "(Clone)" suffix
	/// </summary>
	public static string CleanCloneName(string prefabKey) {
		return string.IsNullOrEmpty(prefabKey) ? string.Empty : prefabKey.Replace("(Clone)", string.Empty).Trim();
	}

	/// <summary>
	/// 构建变换层级路径. 例如 "Root[0]/Child[1]/Grandchild[0]".
	/// </summary>
	public static string BuildFullPath(Transform transform) {
		if (transform == null) return string.Empty;
		var stack = new Stack<string>();
		var current = transform;
		while (current != null) {
			stack.Push($"{CleanCloneName(current.name)}[{current.GetSiblingIndex()}]");
			current = current.parent;
		}
		return string.Join("/", stack);
	}

	/// <summary>
	/// 构建变换层级路径. 指定父子对象. 例如 "Parent[0]/Child[1]/Grandchild[0]".
	/// </summary>
	public static string BuildFullPath(Transform child, Transform parent) {
		if (child == null) return string.Empty;
		var stack = new Stack<string>();
		Transform current = child;
		while (current != null && current != parent) {
			stack.Push($"{CleanCloneName(current.name)}[{current.GetSiblingIndex()}]");
			current = current.parent;
		}
		if (current == parent) {
			stack.Push(CleanCloneName(parent.name));
		}
		return string.Join("/", stack);
	}

	/// <summary>
	/// 构建变换层级路径. 例如 "Root/Child/Grandchild".
	/// </summary>
	public static string BuildNamePath(Transform transform) {
		if (transform == null) return string.Empty;
		var stack = new Stack<string>();
		var current = transform;
		while (current != null) {
			stack.Push(CleanCloneName(current.name));
			current = current.parent;
		}
		return string.Join("/", stack);
	}

	/// <summary>
	/// 构建变换层级路径. 指定父子对象. 例如 "Parent/Child/Grandchild".
	/// </summary>
	public static string BuildNamePath(Transform child, Transform parent) {
		if (child == null) return string.Empty;
		var stack = new Stack<string>();
		Transform current = child;
		while (current != null && current != parent) {
			stack.Push(CleanCloneName(current.name));
			current = current.parent;
		}
		if (current == parent) {
			stack.Push(CleanCloneName(parent.name));
		}
		return string.Join("/", stack);
	}

	#endregion

	#region[颜色相关]

	// 默认颜色字典
	public static readonly Dictionary<string, Color32> PlayerColorPresets = new(StringComparer.OrdinalIgnoreCase) {
		{ "default", new Color32(255, 255, 255, 255) },
		{ "white", new Color32(255, 255, 255, 255) },
		{ "red", new Color32(255, 80, 80, 255) },
		{ "orange", new Color32(255, 165, 0, 255) },
		{ "yellow", new Color32(255, 220, 64, 255) },
		{ "green", new Color32(80, 220, 120, 255) },
		{ "cyan", new Color32(64, 220, 255, 255) },
		{ "blue", new Color32(90, 140, 255, 255) },
		{ "purple", new Color32(170, 90, 255, 255) },
		{ "pink", new Color32(255, 110, 180, 255) },
		{ "black", new Color32(32, 32, 32, 255) },
	};


	/// <summary>
	/// 颜色进行字符串序列化
	/// </summary>
	public static string SerializePlayerColor(Color32 color) => $"{color.r},{color.g},{color.b}";

	/// <summary>
	/// 反字符串序列化
	/// </summary>
	public static bool TryParsePlayerColor(string value, out Color32 color) {
		color = new Color32(255, 255, 255, 255);
		if (string.IsNullOrWhiteSpace(value)) {
			return false;
		}

		var parts = value.Split(',');
		if (parts.Length != 3) {
			return false;
		}

		if (!TryParseColorChannel(parts[0], out var r)
			|| !TryParseColorChannel(parts[1], out var g)
			|| !TryParseColorChannel(parts[2], out var b)) {
			return false;
		}

		color = new Color32((byte)r, (byte)g, (byte)b, 255);
		return true;
	}

	public static bool TryParseColorChannel(string value, out int channel) {
		if (int.TryParse(value.Trim(), out channel)) {
			return channel >= 0 && channel <= 255;
		}

		return false;
	}

	#endregion
}
