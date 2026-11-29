using System;
using System.Runtime.CompilerServices;
using UnityEngine.SocialPlatforms.Impl;
using WKMPMod.Data;
using WKMPMod.NetWork;


namespace WKMPMod.Components;

public enum NetworkOwnership : byte {
	None,	// 没有所有者
	Local,	// 本机是所有者
	Remote	// 其他人是所有者
}

public readonly struct NetworkObjectId : IEquatable<NetworkObjectId> , INetworkSerializable<NetworkObjectId> {
	public readonly IDType OwnerId;
	public readonly int InstanceId;
	public readonly NetworkOwnership Ownership;
	public static IDType UserId;

	public NetworkObjectId(IDType ownerId, int instanceId) {
		OwnerId = ownerId;
		InstanceId = instanceId;
		Ownership = ownerId == 0 
			? NetworkOwnership.None
			: (UserId != 0 && ownerId == UserId ? NetworkOwnership.Local : NetworkOwnership.Remote);
	}

	public NetworkObjectId(int instanceId) {
		OwnerId = UserId;
		InstanceId = instanceId;
		Ownership = NetworkOwnership.Local;
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	public bool Equals(NetworkObjectId other)
		=> InstanceId == other.InstanceId && OwnerId == other.OwnerId;

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	public override bool Equals(object obj) =>
		obj is NetworkObjectId other && Equals(other);

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	public override int GetHashCode() =>
		HashCode.Combine(OwnerId, InstanceId);

	public override string ToString() {
		return "OwnerId: " + OwnerId + " InstanceId: " + InstanceId;
	}

	// 元组 → 自定义类型
	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	public static implicit operator NetworkObjectId((IDType OwnerId, int InstanceId) tuple) 
		=> new NetworkObjectId(tuple.OwnerId, tuple.InstanceId);

	// 自定义类型 → 元组
	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	public static implicit operator (IDType, int)(NetworkObjectId data) 
		=> (data.OwnerId, data.InstanceId);

	// == 运算符
	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	public static bool operator ==(NetworkObjectId left, NetworkObjectId right)
		=> left.InstanceId == right.InstanceId && left.OwnerId == right.OwnerId;

	// != 运算符
	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	public static bool operator !=(NetworkObjectId left, NetworkObjectId right)
		=> left.InstanceId != right.InstanceId || left.OwnerId != right.OwnerId;

	public void Serialize(DataWriter writer) {
		writer.Put((ulong)OwnerId);
		writer.Put(InstanceId);
	}

	public NetworkObjectId Deserialize(DataReader reader) {
		IDType ownerId = reader.GetULong();
		int instanceId = reader.GetInt();

		return new NetworkObjectId(ownerId, instanceId);
	}
}

public interface INetworkedObject {

	public NetworkObjectId NetworkId { get; }
	public bool IsStateAuthority { get; }   // 本机是该对象状态的权威来源, 实现类自定义状态对应
	public bool IsStateReplica { get; }     // 本机是该对象的远程副本, 需要跟随权威状态, 实现类自定义状态对应
}