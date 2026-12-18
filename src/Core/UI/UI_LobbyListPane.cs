using Steamworks;
using Steamworks.Data;
using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading.Tasks;
using TMPro;
using UnityEngine;
using UnityEngine.UI;
using WKMPMod.Core;
using WKMPMod.Data;
using WKMPMod.NetWork;
using WKMPMod.Util;

namespace WKMPMod.UI;

public class UI_LobbyListPane : MonoBehaviour {
	private static GameObject? s_cachedTemplate;
	private static Transform? s_templateCacheRoot;

	// 模板对象路径
	public GameObject? template;

	// 大厅ID与对应UI_LobbyButton的字典,用于快速查找和更新UI
	public Dictionary<ulong, UI_LobbyJoinButton> LobbyDic = new Dictionary<ulong, UI_LobbyJoinButton>();

	// 内容容器路径
	public const string CONTENT_PATH = "Viewport/Content";
	public Transform? contentTransform;

	// 用来防止刷新大厅生成的新按钮在刷新过程中被点击导致错误,刷新过程中所有按钮不可交互,刷新完成后恢复交互
	public bool interactable = true;

	// 事件处理器引用,用于在OnDestroy中解绑事件
	private Func<Task> refreshHandle;

	public void Awake() {
		refreshHandle = async () => {
			EventBusGame.NotifyShowLoading(10f);
			await RefreshLobbyList();
			EventBusGame.NotifyHideLoading();
		};
		// 刷新事件绑定,当接收到刷新事件时调用RefreshLobbyList方法刷新大厅列表
		EventBusGame.OnRefreshLobbyList += refreshHandle;
		// 大厅数据更新事件绑定,当接收到大厅数据更新事件时调用RefreshLobbyList方法刷新大厅列表,以确保UI显示最新的数据
		SteamMatchmaking.OnLobbyDataChanged += OnSteamLobbyDataUpdate;
	}

	public void OnDestroy() {
		EventBusGame.OnRefreshLobbyList -= refreshHandle;
		SteamMatchmaking.OnLobbyDataChanged -= OnSteamLobbyDataUpdate;
	}

	// 启用时调用MPSteamworks的RefreshLobbyList方法,刷新大厅列表
	private void Start() {
		try {
			SetupTemplate();
		} catch (Exception ex) {
			MPMain.LogError(Localization.GetLog("UI_LobbyListPane.ButtonTemplateBuildFailed", ex.Message));
		}
		contentTransform = transform.Find(CONTENT_PATH);
	}

	private void OnEnable() {
		//_ = RefreshLobbyList();
	}

	/// <summary>
	/// 刷新大厅列表并创建对应的UI_LobbyButton
	/// </summary>
	public async Task RefreshLobbyList() {
		// 获取最新的大厅列表
		List<Lobby> lobbies = await MPSteamworks.Instance.RefreshLobbyListAsync();
		HashSet<ulong> activeIds = lobbies.Select(lobby => lobby.Id.Value).ToHashSet();
		// 移除已关闭的大厅对应的UI_LobbyButton
		foreach (var id in LobbyDic.Keys.Where(id => !activeIds.Contains(id)).ToList()) {
			Destroy(LobbyDic[id].gameObject); 
			LobbyDic.Remove(id);
		}
		if (template == null) {
			MPMain.LogError(Localization.GetLog("UI_LobbyListPane.LobbyButtonTemplateNull"));
			return;
		}
		foreach (var lobby in lobbies) {
			if (LobbyDic.TryGetValue(lobby.Id.Value, out var existingButton)) {
				// 已存在的大厅: 强制触发一次刷新,以获取最新的房主,大厅名
				lobby.Refresh();
				existingButton.OnLobbyDataUpdated(lobby);
			} else {
				// 新发现的大厅: 创建并刷新
				var newButton = CreateLobbyButton(lobby);
				if (newButton != null) {
					LobbyDic[lobby.Id.Value] = newButton;
					lobby.Refresh(); // 初始刷新
				}
			}
		}
	}

	/// <summary>
	/// 创建大厅按钮并初始化数据
	/// </summary>
	public UI_LobbyJoinButton? CreateLobbyButton(Lobby lobby) {
		if (template == null) return null;
		GameObject? newButtonObj = Instantiate(template, contentTransform);
		if (newButtonObj == null) {
			MPMain.LogError(Localization.GetLog("UI_LobbyListPane.LobbyButtonCloneFailed"));
			return null;
		};
		newButtonObj.name = $"LobbyButton_{lobby.Id}";
		newButtonObj.SetActive(true);
		// 获取UI_LobbyButton组件并初始化数据
		Button btnComp = newButtonObj.GetComponent<Button>() ?? newButtonObj.AddComponent<Button>();
		UI_LobbyJoinButton lobbyBtn = newButtonObj.GetComponent<UI_LobbyJoinButton>();
		// 设置是否可点击
		btnComp.interactable = interactable;

		if (lobbyBtn != null) {
			try{ 
				lobbyBtn.Initialize(lobby); 
			}catch(Exception ex) {
				MPMain.LogError(Localization.GetLog("UI_LobbyListPane.InitializeLobbyButtonFailed", lobby.Id, ex.Message));
				Destroy(newButtonObj);
				return null;
			}
			return lobbyBtn;
		} else {
			MPMain.LogError(Localization.GetLog("UI_LobbyListPane.LobbyButtonComponentNotFound",newButtonObj.name));
			Destroy(newButtonObj);
			return null;
		}
	}

	/// <summary>
	/// 切换所有大厅按钮的可操作性
	/// </summary>
	/// <param name="interactable">是否可以点击</param>
	public void SetAllButtonsInteractable(bool interactable) {
		this.interactable = interactable;

		foreach (var buttonObject in LobbyDic.Values) 
			if (buttonObject != null) 
				buttonObject.GetComponent<Button>()?.interactable = interactable;
		// 以后给刷新按钮添加交互控制 
		// refreshButton.interactable = interactable;
	}

	/// <summary>
	/// 全局 Steam 回调: 当任何一个大厅的数据同步到本地时触发
	/// </summary>
	private void OnSteamLobbyDataUpdate(Lobby lobby) {
		// 利用 Dictionary 快速定位对应的按钮
		if (LobbyDic.TryGetValue(lobby.Id.Value, out var button) && button != null) 
			button.OnLobbyDataUpdated(lobby);
	}

	#region[模板对象]

	private static Transform EnsureTemplateCacheRoot() {
		if (s_templateCacheRoot != null) return s_templateCacheRoot;
		var go = new GameObject("WKMP_LobbyTemplateCache");
		go.SetActive(false);
		DontDestroyOnLoad(go);
		s_templateCacheRoot = go.transform;
		return s_templateCacheRoot;
	}

	private static Transform? FindChallengeButtonTemplate() {
		const string tabObjectsPath = "Canvas - Screens/Screens/Canvas - Screen - Play/Play Menu/Play Pane/Tab Objects";
		var tabObjectsGo = GameObject.Find(tabObjectsPath);
		if (tabObjectsGo == null) return null;
		Transform tabObjects = tabObjectsGo.transform;
		if (tabObjects.childCount <= 2) return null;
		Transform scrollViewTemplate = tabObjects.GetChild(2);
		if (scrollViewTemplate == null) return null;
		Transform? challenge = scrollViewTemplate.Find("Viewport/Content/challenge");
		if (challenge == null || challenge.childCount == 0) return null;
		return challenge.GetChild(0);
	}

	/// <summary>
	/// 安全查找并缓存大厅按钮模板 若已缓存且有效则直接复用
	/// </summary>
	public void SetupTemplate() {
		if (template != null && template.GetComponent<UI_LobbyJoinButton>() != null) {
			s_cachedTemplate = template;
			return;
		}
		if (s_cachedTemplate != null && s_cachedTemplate.GetComponent<UI_LobbyJoinButton>() != null) {
			template = s_cachedTemplate;
			return;
		}
		// 搜寻模板目标
		Transform? modeButton = FindChallengeButtonTemplate();
		if (modeButton == null) {
			throw new Exception("Template source not found or Tab Objects not ready");
		}
		// 创建模板
		GameObject builtTemplate = Instantiate(modeButton.gameObject, EnsureTemplateCacheRoot());
		builtTemplate.name = "LobbyButton_Template";
		builtTemplate.SetActive(false);
		// 添加UI_LobbyButton组件
		var lobbyButton = builtTemplate.GetComponent<UI_LobbyJoinButton>() ?? builtTemplate.AddComponent<UI_LobbyJoinButton>();
		if (!builtTemplate.TryGetComponent<UI_Gamemode_Button>(out var gamemodeButton))
			throw new Exception("UI_Gamemode_Button component missing on template");
		if (!builtTemplate.TryGetComponent<UI_CapsuleButton>(out var capsuleButton))
			throw new Exception("UI_CapsuleButton component missing on template");
		// 获取原UI_Gamemode_Button组件的相关字段(如果存在),以便复用其功能
		lobbyButton.runInProgressDisplay = gamemodeButton.runInProgressDisplay;
		lobbyButton.unlockText = gamemodeButton.unlockText
			?? builtTemplate.transform.Find("Lock Image/Unlock Requirement")?.GetComponent<TMP_Text>();
		if (lobbyButton.unlockText == null) throw new Exception("Unlock text component missing");
		// 获取原UI_CapsuleButton组件的相关字段(如果存在),以便复用其功能
		lobbyButton.button = builtTemplate.GetComponent<Selectable>();
		lobbyButton.group = builtTemplate.GetComponent<CanvasGroup>();
		lobbyButton.unlockIcon = capsuleButton.unlockIcon
			?? builtTemplate.transform.Find("Lock Image")?.GetComponent<UnityEngine.UI.Image>();
		if (lobbyButton.unlockIcon == null) throw new Exception("Lock Image component missing");
		lobbyButton.showDelayAnimation = capsuleButton.showDelayAnimation;
		// 赋值新的UI_LobbyButton特有的字段
		lobbyButton.lobbyName = gamemodeButton.title
			?? builtTemplate.transform.Find("Mode Name")?.GetComponent<TMP_Text>();
		if (lobbyButton.lobbyName == null) throw new Exception("Mode Name component missing");

		lobbyButton.hostAvatar = builtTemplate.transform.Find("Roach Counter")?.GetComponent<UnityEngine.UI.Image>();
		if (lobbyButton.hostAvatar == null)
			MPMain.LogError(Localization.GetLog("UI_LobbyJoinButton.RoachCounterNotFound"));

		lobbyButton.hostName = builtTemplate.transform.Find("Roach Counter/Roaches")?.GetComponent<TMP_Text>();
		if (lobbyButton.hostName == null)
			MPMain.LogError(Localization.GetLog("UI_LobbyJoinButton.RoachCounterRoachesNotFound"));

		lobbyButton.btnComp = builtTemplate.GetComponent<Button>() ?? builtTemplate.AddComponent<Button>();
		lobbyButton.lobbyImage = builtTemplate.GetComponent<UnityEngine.UI.Image>();
		if (lobbyButton.lobbyImage == null)
			MPMain.LogError(Localization.GetLog("UI_LobbyJoinButton.RoachCounterNotFound"));
		// 初始化一些基础状态
		lobbyButton.btnComp.onClick.RemoveAllListeners();
		var roachCounter = builtTemplate.transform.Find("Roach Counter")?.gameObject;
		if (roachCounter != null) roachCounter.SetActive(true);
		if (lobbyButton.hostAvatar != null) lobbyButton.hostAvatar.enabled = false;
		if (lobbyButton.hostName != null) lobbyButton.hostName.text = "Fetching...";
		if (lobbyButton.unlockText != null)
			lobbyButton.unlockText.text = "Unknown reason: unable to connect.";
		// 移除不需要的子物体(如果存在),避免显示错误信息
		var medal = builtTemplate.transform.Find("Medal")?.gameObject;
		if (medal != null) Destroy(medal);
		var tracker = builtTemplate.transform.Find("High Score Tracker")?.gameObject;
		if (tracker != null) Destroy(tracker);
		// 移除原有的UI_Gamemode_Button和UI_CapsuleButton组件
		DestroyImmediate(gamemodeButton);
		DestroyImmediate(capsuleButton);

		s_cachedTemplate = builtTemplate;
		template = builtTemplate;
	}

	#endregion
}

