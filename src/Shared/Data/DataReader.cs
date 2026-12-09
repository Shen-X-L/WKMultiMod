using System.Runtime.CompilerServices;
using System.Text;
using UnityEngine;
using static WKMPMod.Data.DataWriter;

namespace WKMPMod.Data;

public class DataReader {
	#region [原始 byte 包]

	private ReadOnlyMemory<byte> _data; // 原始数据包
	private int _position;              // 游标

	public int AvailableBytes => _data.Length - _position;  // 剩余长度
	public int Length => _data.Length;  // 数据包总字节长度

	#endregion

	#region [游标属性]

	public int Position {
		get => _position;
		set {
			if (value < 0 || value > _data.Length)
				throw new ArgumentOutOfRangeException(nameof(value));
			_position = value;
		}
	}

	#endregion

	#region [数据源]

	// 视图
	public void SetSource(ArraySegment<byte> source) {
		if (source.Array == null)
			throw new ArgumentException("Source array is null.", nameof(source));

		_data = new ReadOnlyMemory<byte>(
			source.Array,
			source.Offset,
			source.Count
		);
		_position = 0;
	}

	// 原始数组
	public void SetSource(byte[] source) {
		if (source == null)
			throw new ArgumentNullException(nameof(source));

		_data = source;
		_position = 0;
	}

	// 部分数组
	public void SetSource(byte[] source, int offset, int length) {
		if (source == null)
			throw new ArgumentNullException(nameof(source));

		if (offset < 0 || length < 0 || offset > source.Length - length)
			throw new ArgumentOutOfRangeException();

		_data = new ReadOnlyMemory<byte>(source, offset, length);
		_position = 0;
	}

	public void Reset() {
		_position = 0;
	}

	#endregion

	#region [边界检查]

	// 边界检查
	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	private void EnsureAvailable(int requiredBytes) {
		if (requiredBytes < 0 || requiredBytes > AvailableBytes)
			throw new EndOfStreamException(
				$"Not enough data. Required: {requiredBytes}, Available: {AvailableBytes}"
			);
	}

	// 跳过指定字节数量
	public void Skip(int byteCount) {
		if (byteCount < 0)
			throw new ArgumentOutOfRangeException(nameof(byteCount));

		EnsureAvailable(byteCount);
		_position += byteCount;
	}

	#endregion

	#region [指针直读]

	public unsafe T ReadUnmanaged<T>() where T : unmanaged {
		int size = sizeof(T);
		EnsureAvailable(size);

		T value;

		fixed (byte* ptr = _data.Span.Slice(_position, size)) {
			value = *(T*)ptr;
		}

		_position += size;
		return value;
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	public T? ReadUnmanagedNullable<T>() where T : unmanaged {
		if (!GetBool()) return null;
		return ReadUnmanaged<T>();
	}

	#endregion

	#region [读取非托管类型]

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	public bool GetBool() {
		return ReadUnmanaged<byte>() != 0;
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	public T Get<T>() where T : unmanaged {
		return ReadUnmanaged<T>();
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	public T? GetNullable<T>() where T : unmanaged {
		if (!GetBool()) return null;
		return ReadUnmanaged<T>();
	}


	#endregion

	#region [读取托管类型]

	// 读取 byte[]，长度前缀为 int32
	// -1 = null，0 = 空数组
	public byte[]? GetByteArray() {
		int length = Get<int>();
		if (length == -1) return null;
		if (length < 0) throw new InvalidDataException("Invalid byte array length.");

		EnsureAvailable(length);

		if (length == 0) return Array.Empty<byte>();

		byte[] result = new byte[length];
		_data.Span.Slice(_position, length).CopyTo(result);
		_position += length;

		return result;
	}

	// 读取指定长度的原始字节
	// 不包含长度前缀
	public ReadOnlySpan<byte> GetRaw(int length) {
		EnsureAvailable(length);

		var result = _data.Span.Slice(_position, length);
		_position += length;

		return result;
	}

	// 读取带长度前缀的 Span
	// null 和空数据均返回空 Span
	public ReadOnlySpan<byte> GetBytes() {
		int length = Get<int>();
		if (length == -1) return ReadOnlySpan<byte>.Empty;

		return GetRaw(length);
	}

	// 读取带长度前缀的 Memory
	// null 和空数据均返回空 Memory
	public ReadOnlyMemory<byte> GetMemory() {
		int length = Get<int>();
		if (length == -1) return ReadOnlyMemory<byte>.Empty;

		EnsureAvailable(length);

		var result = _data.Slice(_position, length);
		_position += length;

		return result;
	}
	
	// 读取 UTF-8 字符串
	// -1 = null，0 = 空字符串
	public string? GetString() {
		int length = Get<int>();
		if (length == -1) return null;
		if (length < 0) throw new InvalidDataException("Invalid string length.");

		EnsureAvailable(length);

		if (length == 0) return string.Empty;

		string result = Encoding.UTF8.GetString(
			_data.Span.Slice(_position, length)
		);

		_position += length;
		return result;
	}

	#endregion

	#region[读取自定义类型接口]

	public static class Reader<T> {
		public static Func<DataReader, T> read;
	}

	public static void Register<T>(Func<DataReader, T> reader) {
		Debug.LogWarning($"注册: {typeof(T).FullName}");
		if (reader == null) throw new ArgumentNullException(nameof(reader));
		Reader<T>.read = reader;
	}

	public static bool IsReaderRegistered<T>() => Reader<T>.read != null;
	
	public T Read<T>() {
		Func<DataReader, T> readerDelegate = Reader<T>.read;
		if (readerDelegate == null) throw new InvalidOperationException($"No reader registered for type {typeof(T).FullName}.");
		return readerDelegate(this);
	}

	#endregion

	public override string ToString() => $"[{Position}/{AvailableBytes}/{Length}] {ToHexString(_data.Span)}";

	public static string ToHexString(ReadOnlySpan<byte> data, bool useDash = true) {
		if (data.IsEmpty) return string.Empty;

		int len = useDash ? data.Length * 3 - 1 : data.Length * 2;
		var sb = new StringBuilder(len);

		for (int i = 0; i < data.Length; i++) {
			if (useDash && i > 0) sb.Append('-');
			sb.Append(data[i].ToString("X2"));
		}
		return sb.ToString();
	}
}
