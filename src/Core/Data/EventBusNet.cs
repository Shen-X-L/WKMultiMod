using WKMPMod.Core;
using Steamworks;
using Steamworks.Data;
using System;
using System.Collections.Generic;

namespace WKMPMod.Data;

// 数据包类型枚举 - 定义不同类型的网络消息
public enum PacketType : ushort {
	LobbyDataMessage = 0,   // 客机->主机: false: 请求房间数据 或 主机->客机: true: 响应房间数据
	MemberDataMessage = 2,  // P2P单发: false: 请求玩家数据 或 true: 响应玩家数据 
	GameUIMessage = 4,      // P2P广播: 调用游戏本体UI组件显示消息
	BroadcastMessage = 5,   // P2P广播: 广播信息
	WorldStateSync = 6,     // 主机->客机: 世界状态同步, 如Mess高度
	RemoteCommand = 7,      // 主机->客机: 主机命令注入, 如切换地图/重置世界/设置队伍

	// 非玩家实体状态同步
	ClimbableSync = 16,    // P2P广播: 同步已放置可攀爬物(岩钉/自动岩钉/钢筋/带绳钢筋)的创建/敲入/失效状态
	SceneItemSync = 17,     // P2P广播: 场景物品拾取
	DroppedItemSync = 18,     // P2P广播: 同步物品的扔出/拾取
	EnemySync = 19,    // 所有权申请制度
	ProjectileSync = 20,    // P2P广播: 同步投射物的创建/反弹/命中动画,实际逻辑靠其他模块

	// 玩家间互动
	PlayerDataUpdate = 32,  // P2P广播: 玩家位置状态/手部数据更新
	PlayerExtraDataUpdate = 33,	// P2P广播: 玩家额外数据广播
	PlayerDamage = 34,      // P2P单发: 玩家造成伤害
	PlayerAddForce = 35,    // P2P单发: 玩家添加冲击力
	PlayerStopInteraction = 36, // P2P单发: 玩家停止当前交互(如抓取)
	PlayerDeath = 37,       // P2P广播: 玩家死亡

	// 杂项
	PlayerTeleportMessage = 48, // P2P单发: false: 请求传送和传送数据 或 true: 响应传送和传送数据
	PlayerCheckRequest = 50,    // P2P单发: 请求检查数据
}

public static class EventBusNet {
	// 接收事件:网络 -> 远程玩家管理类
	public static event Action<ulong, ArraySegment<byte>> OnReceiveData;
	public static void NotifyReceive(ulong steamId, ArraySegment<byte> data)
		=> OnReceiveData(steamId, data);

	/// <summary>
	/// 接收事件: 玩家连接信息 玩家 -> 主机
	/// </summary>
	public static event Action<SteamId> OnPlayerConnected;
	/// <summary>
	/// 接收事件: 断开连接
	/// </summary>
	public static event Action<SteamId> OnPlayerDisconnected;
	/// <summary>
	/// 接收事件: 玩家数据发送改变 订阅者<see cref="MPCore.HandleMemberDataChanged"/>
	/// </summary>
	public static event Action<Friend, Dictionary<string, string>> OnMemberDataChanged;

	public static void NotifyPlayerConnected(SteamId steamId)
		=> OnPlayerConnected(steamId);
	public static void NotifyPlayerDisconnected(SteamId steamId)
		=> OnPlayerDisconnected(steamId);
	public static void NotifyMemberDataChanged(Friend steamId, Dictionary<string, string> data)
		=> OnMemberDataChanged(steamId, data);

	#region[大厅事件]

	/// <summary>
	/// 接收事件: 进入大厅
	/// </summary>
	public static event Action<Lobby> OnLobbyEntered;
	/// <summary>
	/// 接收事件: 玩家加入大厅
	/// </summary>
	public static event Action<Friend> OnLobbyMemberJoined;
	/// <summary>
	/// 接收事件: 玩家离开大厅
	/// </summary>
	public static event Action<Friend> OnLobbyMemberLeave;
	/// <summary>
	/// 接收事件: 大厅所有权发生变更
	/// </summary>
	public static event Action<Friend, bool> OnLobbyHostChanged;
	/// <summary>
	/// 接收事件: 大厅数据(规则)变动 订阅者<see cref="MPCore.HandleLobbyDataChanged"/>
	/// </summary>
	public static event Action<Dictionary<string, string>> OnLobbyDataChanged;

	public static void NotifyLobbyEntered(Lobby lobby)
		=> OnLobbyEntered(lobby);
	public static void NotifyLobbyMemberJoined(Friend steamId)
		=> OnLobbyMemberJoined(steamId);
	public static void NotifyLobbyMemberLeave(Friend steamId)
		=> OnLobbyMemberLeave(steamId);
	public static void NotifyLobbyHostChanged(Friend hostId, bool isHost)
		=> OnLobbyHostChanged(hostId, isHost);
	public static void NotifyLobbyDataChanged(Dictionary<string, string> delta)
		=> OnLobbyDataChanged(delta);

	#endregion


	// 邀请事件
	// 接收世界: 接收大厅邀请
	public static event Action<Friend, Lobby> OnLobbyInvite;
	public static void NotifyLobbyInvite(Friend friend, Lobby lobby)
		=> OnLobbyInvite(friend, lobby);
	// 接收事件: 接受游戏邀请
	public static event Action<Lobby, SteamId> OnGameLobbyJoinRequested;
	public static void NotifyGameLobbyJoinRequested(Lobby lobby, SteamId steamId)
		=> OnGameLobbyJoinRequested(lobby, steamId);
}
