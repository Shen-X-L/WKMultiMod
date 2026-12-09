using System.Buffers;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text;
using Debug = UnityEngine.Debug;

namespace WKMPMod.Data;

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
		set {
			if (value < 0 || value > Capacity)
				throw new ArgumentOutOfRangeException(nameof(value));
			_position = value;
		}
	}

	/// <summary>
	/// 当前数据总长度
	/// </summary>
	public int Count => _position;


	public int Capacity => _buffer.Length;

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
	// 不需要清除 _buffer 里的旧数据,
	// 因为新的写入会通过 _position 覆盖旧数据. 
	public void Reset() {
		_position = 0;
	}

	#region[指针直写]

	public unsafe void WriteUnmanaged<T>(T value) where T : unmanaged {
		int size = sizeof(T);
		EnsureCapacity(_position + size);
		fixed (byte* ptr = &_buffer[_position]) {
			*(T*)ptr = value;
		}
		_position += size;
	}

	public unsafe void WriteUnmanagedAt<T>(int offset, T value) where T : unmanaged {
		int size = sizeof(T);
		if (offset < 0 || offset > _position - size)
			throw new ArgumentOutOfRangeException(nameof(offset));
		fixed (byte* ptr = &_buffer[offset]) {
			*(T*)ptr = value;
		}
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	public void WriteUnmanagedNullable<T>(T? value) where T : unmanaged {
		Put((byte)(value.HasValue ? 0x01 : 0x00));
		if (value.HasValue) WriteUnmanaged(value.Value);
	}

	#endregion

	#region[写入非托管类型]

	// 写入 bool (扩充为 1 字节)
	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	public DataWriter Put(bool value) {
		WriteUnmanaged((byte)(value ? 0x01 : 0x00));
		return this;
	}

	// 写入 unmanaged 非托管类型约束
	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	public DataWriter Put<T>(T value) where T : unmanaged {
		WriteUnmanaged(value);
		return this;
	}

	// 写入可空 unmanaged 非托管类型约束
	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	public DataWriter Put<T>(T? value) where T : unmanaged {
		WriteUnmanagedNullable(value);
		return this;
	}

	// 在指定的缓冲区偏移量处回填 bool 值 (扩充为 1 字节)(不移动当前写入游标)
	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	public DataWriter PutAt(int offset, bool value) {
		WriteUnmanagedAt(offset, value);
		return this;
	}

	// 在指定的缓冲区偏移量处回填 T 值 (不移动当前写入游标)
	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	public DataWriter PutAt<T>(int offset, T value) where T : unmanaged {
		WriteUnmanagedAt(offset, value);
		return this;
	}

	#endregion

	#region[写入托管类型]

	// 写入全量数组
	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	public DataWriter Put(byte[] value) {
		if (value == null) return Put(-1);
		return Put(value, 0, value.Length);
	}

	// 写入数组的一部分(最常用,避免外部 Slice 产生开销)
	public DataWriter Put(byte[] value, int offset, int length) {
		if (value == null) return Put(-1);
		if (offset < 0 || length < 0 || offset > value.Length - length)
			throw new ArgumentOutOfRangeException();

		Put(length);
		if (length == 0) return this;

		EnsureCapacity(_position + length);
		Buffer.BlockCopy(value, offset, _buffer, _position, length);
		_position += length;

		return this;
	}

	// 写入原始字节数组 (不包含长度前缀)
	public DataWriter PutRaw(byte[] value, int offset, int length) {
		if (value == null)
			throw new ArgumentNullException(nameof(value));
		if (offset < 0 || length < 0 || offset > value.Length - length)
			throw new ArgumentOutOfRangeException();
		if (length == 0) return this;

		EnsureCapacity(_position + length);
		Buffer.BlockCopy(value, offset, _buffer, _position, length);
		_position += length;

		return this;
	}

	// 写入字符串(UTF-8 编码,前缀长度)
	public DataWriter Put(string value) {
		if (value == null) return Put(-1);
		// 预估最大长度 空出 4 字节存长度位
		int byteCount = Encoding.UTF8.GetByteCount(value);
		EnsureCapacity(_position + 4 + byteCount);
		int lengthPos = _position;
		_position += 4;
		// 直接编码到目标缓冲区, 不产生中间 byte[]
		int actualBytes = Encoding.UTF8.GetBytes(value, 0, value.Length, _buffer, _position);
		// 回填真实的字节长度
		WriteUnmanagedAt(lengthPos, actualBytes);
		_position += actualBytes;
		return this;
	}

	#endregion

	#region[写入自定义类型接口]

	public static class Writer<T> {
		public static Action<DataWriter, T> write;
	}

	public static void Register<T>(Action<DataWriter, T> writer) {
		Debug.LogWarning($"注册: {typeof(T).FullName}");
		if (writer == null) throw new ArgumentNullException(nameof(writer));
		Writer<T>.write = writer;
	}

	public static bool IsWriterRegistered<T>() => Writer<T>.write != null;

	public void Write<T>(T value) {
		
		Action<DataWriter, T> writeDelegate = Writer<T>.write;
		if (writeDelegate == null) throw new InvalidOperationException($"No writer registered for type {typeof(T).FullName}.");
		writeDelegate(this, value);
	}

	#endregion

	#region[内存管理函数]

	// 确保缓冲区有足够的空间
	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	public void EnsureCapacity(int requiredCapacity) {
		if (_buffer.Length < requiredCapacity) {
			byte[] newBuffer = _pool.Rent(Math.Max(requiredCapacity, _buffer.Length * 2));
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

	public override string ToString() => $"[{Position}/{Count}/{Capacity}] {DataReader.ToHexString(Data.Array)}";
}

