using HarmonyLib;
using System;
using System.Collections.Generic;
using System.Reflection;
using UnityEngine;
using WKMPMod.Data;

namespace WKMPMod.Components;

public class FieldSyncFeature<T, F> : IStateSyncFeature {
	#region[反射缓存]

	// 静态缓存字段访问器, 避免每次创建新的委托
	private static readonly Dictionary<string, AccessTools.FieldRef<T, F>> _accessorCache = new();
	// 字段访问器委托,用于获取和设置字段值					 
	private AccessTools.FieldRef<T, F> _fieldAccessor;
	// 在类型加载时确定 F 是否属于 Unity 对象体系
	private static readonly bool IsUnmanaged = IsUnmanagedType(typeof(F));
	private static readonly bool IsUnityObjectType = typeof(UnityEngine.Object).IsAssignableFrom(typeof(F));
	private static readonly Action<DataWriter, F> _writerAction = CreateWriterAction();
	private static readonly Func<DataReader, F> _readerAction = CreateReaderAction();

	private static Action<DataWriter, F> CreateWriterAction() {
		Type type = typeof(F);

		if (type == typeof(int)) return (w, v) => w.Put((int)(object)v!);
		if (type == typeof(float)) return (w, v) => w.Put((float)(object)v!);
		if (type == typeof(bool)) return (w, v) => w.Put((bool)(object)v!);
		if (type == typeof(string)) return (w, v) => w.Put((string)(object)v!);
		if (type == typeof(Vector3)) return (w, v) => w.Put((Vector3)(object)v!);
		if (type == typeof(Quaternion)) return (w, v) => w.Put((Quaternion)(object)v!);

		if (IsUnmanaged) {
			// 绑定封闭的 Put<F> 或 WriteUnmanaged<F> 生成强类型委托
			var putMethod = typeof(DataWriter).GetMethod(
				nameof(DataWriter.WriteUnmanaged),
				BindingFlags.Instance | BindingFlags.Public
			)?.MakeGenericMethod(type);

			if (putMethod != null) {
				return (Action<DataWriter, F>)Delegate.CreateDelegate(typeof(Action<DataWriter, F>), putMethod);
			}
		}

		if (DataWriter.IsWriterRegistered<F>()) return (w, v) => w.Write(v);

		throw new NotSupportedException($"FieldSyncFeature<T, F> does not support serializing type: {type.Name}");
	}

	private static Func<DataReader, F> CreateReaderAction() {
		Type type = typeof(F);

		if (type == typeof(int)) return r => (F)(object)r.Get<int>();
		if (type == typeof(float)) return r => (F)(object)r.Get<float>();
		if (type == typeof(bool)) return r => (F)(object)r.GetBool();
		if (type == typeof(string)) return r => (F)(object)r.GetString()!;
		if (type == typeof(Vector3)) return r => (F)(object)r.Get<Vector3>();
		if (type == typeof(Quaternion)) return r => (F)(object)r.Get<Quaternion>();

		if (IsUnmanaged) {
			var readMethod = typeof(DataReader).GetMethod(
				nameof(DataReader.ReadUnmanaged),
				BindingFlags.Instance | BindingFlags.Public
			)?.MakeGenericMethod(type);

			if (readMethod != null) {
				return (Func<DataReader, F>)Delegate.CreateDelegate(typeof(Func<DataReader, F>), readMethod);
			}
		}

		if (DataReader.IsReaderRegistered<F>()) return r => r.Read<F>();

		throw new NotSupportedException($"FieldSyncFeature<T, F> does not support deserializing type: {type.Name}");
	}

	private static bool IsUnmanagedType(Type type) {
		if (type == null || type.IsPointer || type.IsByRef || type.ContainsGenericParameters)return false;
		if (type.IsEnum)return true;
		if (!type.IsValueType)return false;
		// Primitive 值类型 (含 bool, byte, sbyte, short, ushort, int, uint, long, ulong, char, float, double, IntPtr, UIntPtr)均为 unmanaged
		if (type.IsPrimitive) return true;
		// 检查所有实例字段 (含基类/嵌套 struct 字段)
		const BindingFlags flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
		for (Type? current = type; current != null && current != typeof(ValueType); current = current.BaseType) {
			FieldInfo[] fields = current.GetFields(flags);
			for (int i = 0; i < fields.Length; i++) {
				if (!IsUnmanagedType(fields[i].FieldType))
					return false;
			}
		}

		return true;
	}

	#endregion

	#region[运行时状态]

	private T _target;// 目标对象
	private F _lastValue;// 上一帧的字段值

	#endregion

	/// <summary>
	/// 相等性比较
	/// </summary>
	private static bool AreEquals(F a, F b) {
		if (IsUnityObjectType) {
			// 通过 object 中转安全转换为 UnityEngine.Object, 并调用 Unity 的 op_Equality
			UnityEngine.Object objA = a as object as UnityEngine.Object;
			UnityEngine.Object objB = b as object as UnityEngine.Object;
			return objA == objB;
		} else {
			return EqualityComparer<F>.Default.Equals(a, b);
		}
	}

	public FieldSyncFeature(T targetObject, string fieldName) {
		_target = targetObject;
		FeatureId = $"Field_{fieldName}";
		if (!_accessorCache.TryGetValue(fieldName, out _fieldAccessor)) {
			_fieldAccessor = AccessTools.FieldRefAccess<T, F>(fieldName);
			_accessorCache[fieldName] = _fieldAccessor;
		}
		_lastValue = _fieldAccessor(targetObject);
	}

	#region [ISyncFeature 基础实现]

	public string FeatureId { get; }
	public void OnReset() { if (_target != null) _lastValue = _fieldAccessor(_target); }
	public void OnDestroy() { }

	#endregion

	#region [IStateSyncFeature 状态同步实现]

	public byte StateIndex { get; set; }
	public bool IsDirty => !AreEquals(_fieldAccessor(_target), _lastValue);
	public void WriteState(DataWriter writer) {
		_lastValue = _fieldAccessor(_target);
		_writerAction(writer, _lastValue);
	}
	public void ReadState(DataReader reader) {
		_lastValue = _readerAction(reader);
		_fieldAccessor(_target) = _lastValue;
	}

	#endregion

	#region [IInitialSyncFeature 初始化状态实现]

	public byte InitialIndex { get; set; }

	public void WriteInitialState(DataWriter writer) {
		F val = _fieldAccessor(_target);
		_writerAction(writer, val);
	}

	public void ReadInitialState(DataReader reader) {
		F val = _readerAction(reader);
		if (_target != null) _fieldAccessor(_target) = val;
		_lastValue = val;
	}

	#endregion
}