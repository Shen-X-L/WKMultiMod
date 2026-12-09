using System;
using System.Collections.Generic;
using System.IO;

namespace WKMPMod.Data;

public static class DataCollectionExtensions {
	public static void RegisterAll() {
		DataWriter.Register<IReadOnlyList<string>>(WriteStringList);
		DataWriter.Register<List<string>>(WriteStringList);
		DataReader.Register<List<string>>(ReadStringList);

		DataWriter.Register<Dictionary<string, byte>>(WriteStringByteDictionary);
		DataReader.Register<Dictionary<string, byte>>(ReadStringByteDictionary);

		DataWriter.Register<Dictionary<string, string>>(WriteStringDictionary);
		DataReader.Register<Dictionary<string, string>>(ReadStringDictionary);
	}

	private static string NormalizeString(string value) => value ?? string.Empty;

	#region [IReadOnlyList<string>]

	public static void WriteStringList(DataWriter writer, IReadOnlyList<string> list) {
		if (writer == null) throw new ArgumentNullException(nameof(writer));
		if (list == null) throw new ArgumentNullException(nameof(list));

		writer.Put(list.Count);
		for (int i = 0; i < list.Count; i++) writer.Put(NormalizeString(list[i]));
	}

	public static void WriteStringList(DataWriter writer, List<string> list) {
		if (writer == null) throw new ArgumentNullException(nameof(writer));
		if (list == null) throw new ArgumentNullException(nameof(list));

		writer.Put(list.Count);
		for (int i = 0; i < list.Count; i++) writer.Put(NormalizeString(list[i]));
	}

	public static List<string> ReadStringList(DataReader reader) {
		if (reader == null) throw new ArgumentNullException(nameof(reader));

		int count = reader.Get<int>();
		if (count < 0)
			throw new InvalidDataException($"Invalid string list count: {count}");

		var list = new List<string>(count);
		for (int i = 0; i < count; i++) {
			string item = reader.GetString()
				?? throw new InvalidDataException($"Unexpected null string element at index {i}.");
			list.Add(NormalizeString(item));
		}
		return list;
	}

	#endregion

	#region [Dictionary<string, byte>]

	public static void WriteStringByteDictionary(DataWriter writer, Dictionary<string, byte> dict) {
		if (writer == null) throw new ArgumentNullException(nameof(writer));
		if (dict == null) throw new ArgumentNullException(nameof(dict));

		writer.Put(dict.Count);
		foreach (var kvp in dict) {
			writer.Put(NormalizeString(kvp.Key));
			writer.Put(kvp.Value);
		}
	}

	public static Dictionary<string, byte> ReadStringByteDictionary(DataReader reader) {
		if (reader == null) throw new ArgumentNullException(nameof(reader));

		int count = reader.Get<int>();
		if (count < 0)
			throw new InvalidDataException($"Invalid string-byte dictionary count: {count}");

		var dict = new Dictionary<string, byte>(count);
		for (int i = 0; i < count; i++) {
			string rawKey = reader.GetString()
				?? throw new InvalidDataException($"Unexpected null dictionary key at index {i}.");
			string key = NormalizeString(rawKey);
			byte value = reader.Get<byte>();
			dict[key] = value;
		}
		return dict;
	}

	#endregion

	#region [Dictionary<string, string>]

	public static void WriteStringDictionary(DataWriter writer, Dictionary<string, string> dict) {
		if (writer == null) throw new ArgumentNullException(nameof(writer));
		if (dict == null) throw new ArgumentNullException(nameof(dict));

		writer.Put(dict.Count);
		foreach (var kvp in dict) {
			writer.Put(NormalizeString(kvp.Key));
			writer.Put(NormalizeString(kvp.Value));
		}
	}

	public static Dictionary<string, string> ReadStringDictionary(DataReader reader) {
		if (reader == null) throw new ArgumentNullException(nameof(reader));

		int count = reader.Get<int>();
		if (count < 0)
			throw new InvalidDataException($"Invalid string-string dictionary count: {count}");

		var dict = new Dictionary<string, string>(count);
		for (int i = 0; i < count; i++) {
			string rawKey = reader.GetString()
				?? throw new InvalidDataException($"Unexpected null dictionary key at index {i}.");
			string rawValue = reader.GetString()
				?? throw new InvalidDataException($"Unexpected null dictionary value at index {i}.");
			dict[NormalizeString(rawKey)] = NormalizeString(rawValue);
		}
		return dict;
	}

	#endregion
}