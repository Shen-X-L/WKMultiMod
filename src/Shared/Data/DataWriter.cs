using System.Buffers;
using System.Buffers.Binary;
using System.Text;
using Unity.Collections.LowLevel.Unsafe;
using UnityEngine;

namespace WKMPMod.Data;

// TODO: 使用unsafe原始指针进行填充
public class DataWriter : IDisposable {
	#region[原始byte包]

	private byte[] _buffer;
	private int _position;
	private readonly ArrayPool<byte> _pool;
	public ArraySegment<byte> Data => new ArraySegment<byte>(_buffer, 0, _position);

	#endregion

	#region [游标与长度属性]

	/// <summary>
	/// 当前写入游标位置 / 已写入字节数
	/// </summary>
	public int Position {
		get => _position;
		set => _position = value;
	}

	/// <summary>
	/// 当前数据总长度
	/// </summary>
	public int Length => _position;

	#endregion

	public DataWriter(int initialCapacity = 1024) {
		_pool = ArrayPool<byte>.Shared;
		_buffer = _pool.Rent(initialCapacity);
		_position = 0;
	}

	// 获取已写入数据的副本
	public byte[] ToArray() {
		// 仅拷贝已写入的部分
		byte[] result = new byte[_position];
		Array.Copy(_buffer, 0, result, 0, _position);
		return result;
	}

	// 将数据复制到目标数组
	public void CopyDataTo(byte[] target, int targetOffset = 0) {
		if (target.Length - targetOffset < _position)
			throw new ArgumentException("Target buffer is too small");

		Array.Copy(_buffer, 0, target, targetOffset, _position);
	}

	// 重置写入位置,准备重新写入
	public void Reset() {
		_position = 0;
		// 注意:通常不需要清除 _buffer 里的旧数据,
		// 因为新的写入会通过 _position 覆盖旧数据. 
	}

	#region[指针直写]

	public unsafe void WriteUnmanaged<T>(T value) where T : unmanaged {
		int size = sizeof(T);
		EnsureCapacity(_position + size);

		fixed (byte* ptr = &_buffer[_position]){
			*(T*)ptr = value;
		}

		_position += size;
	}
	#endregion

	#region[写入基本类型函数]

	// 写入 bool (1 字节)
	public DataWriter Put(bool value) {
		EnsureCapacity(1);
		_buffer[_position] = (byte)(value ? 1 : 0);
		_position += 1;
		return this;
	}

	// 写入 byte (8 位无符号整数)
	public DataWriter Put(byte value) {
		EnsureCapacity(1);
		_buffer[_position] = value;
		_position += 1;
		return this;
	}

	// 写入 short (16 位有符号整数)
	public DataWriter Put(short value) {
		EnsureCapacity(2);
		BinaryPrimitives.WriteInt16LittleEndian(_buffer.AsSpan(_position), value);
		_position += 2;
		return this;
	}

	// 写入 ushort (16 位无符号整数)
	public DataWriter Put(ushort value) {
		EnsureCapacity(2);
		BinaryPrimitives.WriteUInt16LittleEndian(_buffer.AsSpan(_position), value);
		_position += 2;
		return this;
	}

	// 写入 int (32 位有符号整数)
	public DataWriter Put(int value) {
		EnsureCapacity(4);
		BinaryPrimitives.WriteInt32LittleEndian(_buffer.AsSpan(_position), value);
		_position += 4;
		return this;
	}

	// 写入 uint (32 位无符号整数)
	public DataWriter Put(uint value) {
		EnsureCapacity(4);
		BinaryPrimitives.WriteUInt32LittleEndian(_buffer.AsSpan(_position), value);
		_position += 4;
		return this;
	}

	// 写入 long (64 位有符号整数)
	public DataWriter Put(long value) {
		EnsureCapacity(8);
		BinaryPrimitives.WriteInt64LittleEndian(_buffer.AsSpan(_position), value);
		_position += 8;
		return this;
	}

	// 写入 ulong (64 位无符号整数)
	public DataWriter Put(ulong value) {
		EnsureCapacity(8);
		BinaryPrimitives.WriteUInt64LittleEndian(_buffer.AsSpan(_position), value);
		_position += 8;
		return this;
	}

	// 写入 float (32 位浮点数)
	public DataWriter Put(float value) {
		EnsureCapacity(4);
		// 关键:将 float 的 32 位数据完全不动地解释为 int
		// 在旧版 .NET 中使用 SingleToInt32Bits
		int intVal = BitConverter.SingleToInt32Bits(value);
		BinaryPrimitives.WriteInt32LittleEndian(_buffer.AsSpan(_position), intVal);
		_position += 4;
		return this;
	}

	// 写入 double (64 位浮点数)
	public DataWriter Put(double value) {
		EnsureCapacity(8);
		// 将 double 解释为 long (64位)
		long longVal = BitConverter.DoubleToInt64Bits(value);
		BinaryPrimitives.WriteInt64LittleEndian(_buffer.AsSpan(_position), longVal);
		_position += 8;
		return this;
	}

	#endregion

	#region [定点写入基本类型函数]

	/// <summary>
	/// 在指定的缓冲区偏移量处回填 ushort 值 (不移动当前写入游标)
	/// </summary>
	public void PutUShortAt(int offset, ushort value) {
		if (offset < 0 || offset + 2 > _position)
			throw new ArgumentOutOfRangeException(nameof(offset), "Offset out of buffer bounds.");
		BinaryPrimitives.WriteUInt16LittleEndian(_buffer.AsSpan(offset), value);
	}

	/// <summary>
	/// 在指定的缓冲区偏移量处回填 int 值 (不移动当前写入游标)
	/// </summary>
	public void PutIntAt(int offset, int value) {
		if (offset < 0 || offset + 4 > _position)
			throw new ArgumentOutOfRangeException(nameof(offset), "Offset out of buffer bounds.");
		BinaryPrimitives.WriteInt32LittleEndian(_buffer.AsSpan(offset), value);
	}

	/// <summary>
	/// 写入原始字节数组 (不包含长度前缀)
	/// </summary>
	public DataWriter PutRaw(byte[] value, int offset, int length) {
		if (value == null || length <= 0) return this;
		EnsureCapacity(length);
		Array.Copy(value, offset, _buffer, _position, length);
		_position += length;
		return this;
	}

	#endregion

	#region[写入可空值类型]

	public DataWriter Put(byte? value) {
		if (value == null) {
			Put(false);
		} else {
			Put(true);
			Put(value.Value);
		}
		return this;
	}

	public DataWriter Put(int? value) {
		if (value == null) {
			Put(false);
		} else {
			Put(true);
			Put(value.Value);
		}
		return this;
	}

	public DataWriter Put(float? value) {
		if (value == null) {
			Put(false);
		} else {
			Put(true);
			Put(value.Value);
		}
		return this;
	}

	#endregion

	#region[写入复合类型]

	// 写入全量数组
	public DataWriter Put(byte[] value) {
		if (value == null) return Put(0);
		return Put(value, 0, value.Length);
	}

	// 写入数组的一部分(最常用,避免外部 Slice 产生开销)
	public DataWriter Put(byte[] value, int offset, int length) {
		if (value == null) {
			EnsureCapacity(4);
			BinaryPrimitives.WriteInt32LittleEndian(_buffer.AsSpan(_position), 0);
			_position += 4;
			return this;
		}

		// 写入长度前缀(可选,根据你的协议决定是否需要先写长度)
		Put(length);

		EnsureCapacity(length);
		Array.Copy(value, offset, _buffer, _position, length);
		_position += length;
		return this;
	}

	// 写入另一个只读视图 (ReadOnlySpan)
	public DataWriter Put(ReadOnlySpan<byte> value) {
		Put(value.Length);
		EnsureCapacity(value.Length);
		value.CopyTo(_buffer.AsSpan(_position));
		_position += value.Length;
		return this;
	}

	// 写入字符串(UTF-8 编码,前缀长度)
	public DataWriter Put(string value) {
		if (string.IsNullOrEmpty(value)) {
			Put(0);
			return this;
		}

		// 预估最大长度
		int maxByteCount = Encoding.UTF8.GetMaxByteCount(value.Length);
		EnsureCapacity(maxByteCount + 4); // +4 是为了预留长度信息的位置

		// 先空出 4 字节存长度
		int lengthPos = _position;
		_position += 4;

		// 直接编码
		// 将value直接写入_buffer中
		int actualBytes = Encoding.UTF8.GetBytes(value, 0, value.Length, _buffer, _position);

		// 回头填入真实的字节长度
		// 获取之前的切片并编辑
		BinaryPrimitives.WriteInt32LittleEndian(_buffer.AsSpan(lengthPos), actualBytes);

		_position += actualBytes;
		return this;
	}

	#endregion

	#region[写入Unity类型]

	/// <summary>
	/// 写入 UnityEngine.Vector3
	/// </summary>
	public DataWriter Put(Vector3 value) {
		// 一次性扩充 12 字节
		EnsureCapacity(12);

		var span = _buffer.AsSpan(_position);
		BinaryPrimitives.WriteInt32LittleEndian(span, BitConverter.SingleToInt32Bits(value.x));
		BinaryPrimitives.WriteInt32LittleEndian(span.Slice(4), BitConverter.SingleToInt32Bits(value.y));
		BinaryPrimitives.WriteInt32LittleEndian(span.Slice(8), BitConverter.SingleToInt32Bits(value.z));

		_position += 12;
		return this;
	}

	/// <summary>
	/// 写入 UnityEngine.Quaternion
	/// </summary>
	public DataWriter Put(Quaternion value) {
		// 一次性扩充 16 字节
		EnsureCapacity(16);

		var span = _buffer.AsSpan(_position);
		BinaryPrimitives.WriteInt32LittleEndian(span, BitConverter.SingleToInt32Bits(value.x));
		BinaryPrimitives.WriteInt32LittleEndian(span.Slice(4), BitConverter.SingleToInt32Bits(value.y));
		BinaryPrimitives.WriteInt32LittleEndian(span.Slice(8), BitConverter.SingleToInt32Bits(value.z));
		BinaryPrimitives.WriteInt32LittleEndian(span.Slice(12), BitConverter.SingleToInt32Bits(value.w));

		_position += 16;
		return this;
	}

	#endregion

	#region[写入容器类型]

	/// <summary>
	/// 写入 Dictionary&lt;string, byte&gt; 用于(物品名称,数量)
	/// </summary>
	public DataWriter Put(Dictionary<string, byte> dict) {
		if (dict == null) {
			Put(0);  // 写入数量 0
			return this;
		}

		// 先写入字典大小
		Put(dict.Count);

		// 遍历写入键值对
		foreach (var kvp in dict) 
			Put(kvp.Key).Put(kvp.Value);
		
		return this;
	}

	/// <summary>
	/// 写入 IReadOnlyList&lt;string&gt; 用于tags等List<string>
	/// </summary>
	public DataWriter Put(IReadOnlyList<string> strings) {
		if (strings == null) {
			Put(0);
			return this;
		}
		Put(strings.Count);
		foreach (var x in strings)
			Put(x);
		return this;
	}

	/// <summary>
	/// 写入 Dictionary&lt;string, string&gt; 用于(字典)
	/// </summary>
	public DataWriter Put(Dictionary<string, string> dict) {
		if (dict == null) {
			Put(0);  // 写入数量 0
			return this;
		}

		// 先写入字典大小
		Put(dict.Count);

		// 遍历写入键值对
		foreach (var kvp in dict)
			Put(kvp.Key).Put(kvp.Value);

		return this;
	}
	#endregion

	#region[写入泛型类型]
	public DataWriter Put<T>(T obj) where T : INetworkSerializable<T> {
		obj.Serialize(this);
		return this;
	}

	/// <summary>
	/// 适用于大的 struct, 避免克隆开销
	/// </summary>
	public DataWriter PutIn<T>(in T obj) where T : struct, INetworkSerializable<T> {
		obj.Serialize(this);
		return this;
	}

	public DataWriter Put<T>(IReadOnlyList<T> list) where T : INetworkSerializable<T> {
		if (list == null || list.Count == 0) {
			Put(0);
			return this;
		}
		Put(list.Count);
		foreach (var x in list) x.Serialize(this); // 调已有基础序列化
		return this;
	}

	#endregion

	#region[内存管理函数]

	// 确保缓冲区有足够的空间
	public void EnsureCapacity(int additional) {
		// 如果当前缓冲区不够大,生成一个更大的
		if (_position + additional > _buffer.Length) {
			byte[] newBuffer = _pool.Rent((_position + additional) * 2);
			Array.Copy(_buffer, 0, newBuffer, 0, _position);
			_pool.Return(_buffer);
			_buffer = newBuffer;
		}
	}

	// 清空
	public void Dispose() {
		if (_buffer != null) {
			_pool.Return(_buffer);
			_buffer = null; // 设置为 null,防止重复 Return
			_position = 0;
		}
	}

	#endregion
}

