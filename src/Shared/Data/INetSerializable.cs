namespace WKMPMod.Data;

public interface INetworkSerializable<T> {
	void Serialize(DataWriter writer);
	T Deserialize(DataReader reader);
}