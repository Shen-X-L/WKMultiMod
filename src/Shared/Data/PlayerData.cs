using System.Numerics;
using UnityEngine;
using Quaternion = UnityEngine.Quaternion;
using Vector3 = UnityEngine.Vector3;

namespace WKMPMod.Data;

public struct PlayerData {
	public const float POSITION_CHANGE_THRESHOLD_SQR = 0.0025f;    // 0.05单位的平方
	public const float ROTATION_CHANGE_THRESHOLD_DEG = 0.5f;       // 最小旋转角度
	public PlayerUnmanagedData unmanagedData;
	public byte posture;  // 姿态类型
	public byte handItemUpdate;// 是否更新手部物品
	public string[] itemPrefabNames;// 手部持握物品

	static PlayerData() {

	}

	public static PlayerData Deserialize(DataReader reader) {
		var data = new PlayerData {
			unmanagedData = reader.ReadUnmanaged<PlayerUnmanagedData>(),
			posture = reader.Get<byte>(),
			handItemUpdate = reader.Get<byte>()
		};

		bool leftChanged = (data.handItemUpdate & 0b01) != 0;
		bool rightChanged = (data.handItemUpdate & 0b10) != 0;

		if (leftChanged || rightChanged) {
			data.itemPrefabNames = new string[2];
			if (leftChanged) data.itemPrefabNames[0] = reader.GetString() ?? string.Empty;
			if (rightChanged) data.itemPrefabNames[1] = reader.GetString() ?? string.Empty;
		}

		return data;
	}

	public static void Serialize(DataWriter writer, PlayerData data) {
		writer.WriteUnmanaged<PlayerUnmanagedData>(data.unmanagedData);
		writer.Put<byte>(data.posture);
		writer.Put<byte>(data.handItemUpdate);

		bool leftChanged = (data.handItemUpdate & 0b01) != 0;
		bool rightChanged = (data.handItemUpdate & 0b10) != 0;

		if (leftChanged) writer.Put(GetPrefabAt(data.itemPrefabNames, 0));
		if (rightChanged) writer.Put(GetPrefabAt(data.itemPrefabNames, 1));
	}

	private static string GetPrefabAt(string[] items, int index) {
		if (items == null || index < 0 || index >= items.Length) return string.Empty;
		return items[index] ?? string.Empty;
	}
}

public class PlayerExtraData {

}

[Serializable]
public struct PlayerUnmanagedData {
	[Serializable]
	public struct HandData {

		public ulong targetId;  // 被抓取/拖拽玩家的 ID					
		public Vector3 position;// 位置					
		public Vector3 desiredPos;// 拖拽吸引点
		public byte handType;// 手部 ID
		public byte interactState;// 手部交互状态
		public readonly bool HasMeaningfulDifference(in HandData other) {
			if (handType != other.handType || interactState != other.interactState) return true;
			if ((position - other.position).sqrMagnitude >= PlayerData.POSITION_CHANGE_THRESHOLD_SQR) return true;
			switch (interactState) {
				case 2:
					return targetId != other.targetId
							|| (desiredPos - other.desiredPos).sqrMagnitude >= PlayerData.POSITION_CHANGE_THRESHOLD_SQR;
				case 4: return targetId != other.targetId;
				default: return false;
			}
		}
	}

	public ulong playId;    // 玩家ID
	public long TimestampTicks; // 时间戳
	public Vector3 position;    // 位置
	public Quaternion rotation; // 角度
	public HandData LeftHand;   // 左手
	public HandData RightHand;  // 右手

	/// <summary>
	/// 检查当前 PlayerData 与上一帧的 PlayerData 是否存在显著变化. 
	/// 使用 in 传递结构体, 避免大结构体按值传递的内存拷贝. 
	/// </summary>
	/// <param name="newData">当前帧的新数据</param>
	/// <param name="forceUpdate">是否进行强制更新</param>
	/// <returns>如果有显著变化, 返回 true</returns>
	public bool UpdateIfChanged(in PlayerUnmanagedData newData, bool forceUpdate = false) {
		// 强制更新
		if (forceUpdate) {
			this = newData;
			return true;
		}
		// 如果不是强制更新, 进行严格的浮点数距离计算
		if ((position - newData.position).sqrMagnitude >= PlayerData.POSITION_CHANGE_THRESHOLD_SQR
			|| !IsRotationSimilar(this.rotation, newData.rotation, PlayerData.ROTATION_CHANGE_THRESHOLD_DEG)
			|| LeftHand.HasMeaningfulDifference(newData.LeftHand) || RightHand.HasMeaningfulDifference(newData.RightHand)) {
			this = newData;
			return true;
		}
		return false;
	}

	/// <summary>
	/// 内部工具函数: 优化版的旋转相似性检查
	/// </summary>
	private static bool IsRotationSimilar(Quaternion a, Quaternion b, float thresholdDegrees) {
		float cosThreshold = Mathf.Cos(thresholdDegrees * Mathf.Deg2Rad * 0.5f);
		float dot = Mathf.Abs(Quaternion.Dot(a, b));
		return dot > cosThreshold;
	}
}

