using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Reflection;
using TMPro;
using Unity.Transforms;
using UnityEngine;
using UnityEngine.SceneManagement;
using UnityEngine.UI;
using WKMPMod.Asset;
using WKMPMod.Core;
using WKMPMod.Data;
using WKMPMod.NetWork;
using WKMPMod.Util;
using static WKMPMod.Data.MPWriterPool;

namespace WKMPMod.UI;

public class UI_Manager : MonoSingleton<UI_Manager> {
	/// <summary>
	/// UI层级
	/// _lobbyPaneContainer		(Play Pane)
	/// ├-_screenTabs			(Tabs)
	/// │ └─_screenTabButtons	(Tab Buttons)
	/// │   ├-LB
	/// │   ├-_newTabButton
	/// │   ├-_tabButtonTemplate
	/// │   └-RB
	/// └-_screenTabObjects		(Tab Object)
	///   ├-_mpLobbyPane		()
	///   └─_lobbyPaneTemplate
	/// </summary>
	/// 

	public enum UIDisplayType {
		None,
		AscentHeader,// 最顶部
		TipHeader,//1/3处
		Header,//2/5处
		HighscoreHeader,//3/5处
		Subtitle,//最底部字幕
	}

	#region[常量字段 - 主菜单UI对象路径]

	// 主菜单UI按钮容器路径
	const string MAIN_MENU_PATH = "Main Menu";
	const string MAIN_MENU_BUTTONS_PATH = "Main Menu/Main Menu Buttons";
	// Play屏幕UI容器路径
	const string CANVAS_SCREEN_PLAY_PATH = "Screens/Canvas - Screen - Play";
	const string PLAY_PANE_PATH = "Play Pane";
	// 游戏模式信息屏幕UI容器路径
	const string GAMEMODE_SCREEN_PATH = "Screens/Canvas - Screen - Play/Play Menu/GamemodeScreen";

	// Loading界面路径
	const string LOADING_SCREEN_PATH = "Screens";

	#endregion

	#region[字段 - UI对象引用]
	// 主菜单引用
	Transform? _mainMenu;
	// 主屏幕引用
	Transform? _screens;

	// 主菜单按钮
	GameObject? _mpButton;
	// 多人模式屏幕
	GameObject? _mpScreen;
	// Play屏幕
	GameObject? _lobbyPaneContainer;
	UI_PlayPane? _playPane;

	// 标签页选项总容器
	GameObject? _screenTabs;
	// 标签页选项按钮容器
	GameObject? _screenTabButtons;
	// 新标签页选项按钮
	GameObject? _newTabButton;
	GameObject? _tabButtonTemplate;

	// 标签页内容总容器
	GameObject? _screenTabObjects;
	// 新标签页内容容器
	GameObject? _mpLobbyPane;
	GameObject? _lobbyPaneTemplate;

	// Loading界面模版
	GameObject? loadingTemplate;
	// 新Loading界面
	GameObject? newloading;

	GameObject? facility;

	#endregion

	#region[字段 - 其他]

	// 修复Facility Button初始化导致Facility界面返回绑定引用错误的问题
	// 是否正在克隆 屏幕
	public static bool IsCloningMultiplayerMenu = false;

	private Image _stateImage;
	private Coroutine _fadeRoutine;// 状态图标变淡协程

	#endregion

	#region[生命周期函数]

	protected override void Awake() {
		base.Awake();
		SceneManager.sceneLoaded += OnSceneLoaded;
		Scene currentScene = SceneManager.GetActiveScene();
		HandleSceneInit(currentScene);
	}

	// 场景切换时重注册UI
	public void OnSceneLoaded(Scene scene, LoadSceneMode mode) {
		HandleSceneInit(scene);
	}

	private void HandleSceneInit(Scene scene) {
		if (scene.name == "Main-Menu") {
			try {
				// 每次进入主菜单, 彻底清理旧对象, 防止重复创建
				if (_mpButton != null) Destroy(_mpButton);
				if (_mpScreen != null) Destroy(_mpScreen);
				// 获取根节点引用
				if (!CacheRoots()) return;
				// 初始化主菜单按钮
				CreateMenuButton();
				// 初始化联机屏幕
				CreateLobbyScreen();
				// 连接按钮与屏幕
				Initialize();
			} catch (Exception ex) {
				// 捕获所有未预期的崩溃, 并记录日志
				MPMain.LogError(Localization.GetLog("UI_Manager.CreateMenuUIFailed", ex.Message));
			}
			try {
				// 初始化等待按钮
				CreateLoadingScreen();
			} catch (Exception ex) {
				// 捕获所有未预期的崩溃, 并记录日志
				MPMain.LogError(Localization.GetLog("UI_Manager.CreateMenuUIFailed", ex.Message));
			}
			MPMain.LogInfo(Localization.GetLog("UI_Manager.MultiplayerLobbyUIBuildComplete"));
		}
	}

	#endregion

	#region[初始引用获取]
	public bool CacheRoots() {
		if (_screens != null) return true;

		_screens = GameObject.Find("Canvas - Screens")?.transform;
		_mainMenu = GameObject.Find("Canvas - Main Menu")?.transform;

		return _screens != null && _mainMenu != null;
	}

	#endregion

	#region[主菜单UI]

	// 在主菜单创建多人模式按钮
	public void CreateMenuButton() {
		// 找到现有的菜单容器
		GameObject menuContent = _mainMenu!.Find(MAIN_MENU_BUTTONS_PATH).gameObject;
		if (menuContent == null) {
			MPMain.LogError(Localization.GetLog("UI_Manager.MainMenuContainerNotFound"));
			return;
		}
		// 找到一个现有的按钮作为模版
		GameObject? templateButton = menuContent.transform.Find("Cosmetics")?.gameObject;
		if (templateButton == null) {
			MPMain.LogError(Localization.GetLog("UI_Manager.ButtonTemplateNotFound"));
			return;
		}
		// 克隆并修改名称
		_mpButton = Instantiate(templateButton, menuContent.transform);
		_mpButton.name = "Multi Play";
		// 修改层级
		_mpButton.transform.SetSiblingIndex(2);
		// 修改文字
		_mpButton.transform.Find("Text (TMP)").GetComponent<TextMeshProUGUI>()?.text
			= Localization.Get("UI_Manager.Main Menu Multi Play");
	}

	#endregion

	#region[多人模式菜单]

	// 创建多人模式大厅屏幕
	public void CreateLobbyScreen() {
		// 准备和克隆UI容器
		if (!PrepareRootContainers()) return;
		// 设置标签页按钮和内容
		if (!SetupTabButtons()) return;
		if (!SetupTabContents()) return;
		// 细节处理与事件绑定
		SetupMutators();
		BindTabEvents();
		// 删除组件 防止重复该对象的Unity生命周期函数被调用? (不知道为什么关闭激活不行 删除是可行的?)
		Destroy(_playPane);
	}

	// 准备和克隆UI容器, 返回是否成功
	private bool PrepareRootContainers() {
		GameObject screenContent = _screens!.Find(CANVAS_SCREEN_PLAY_PATH).gameObject;
		if (screenContent == null) return Error(Localization.GetLog("UI_Manager.PlayScreenContainerNotFound"));

		GameObject? templateScreen = screenContent.transform.Find("Play Menu")?.gameObject;
		if (templateScreen == null) return Error(Localization.GetLog("UI_Manager.PlayMenuTemplateNotFound"));
		// 克隆大厅屏幕
		IsCloningMultiplayerMenu = true; // 开启拦截标记
		_mpScreen = Instantiate(templateScreen, screenContent.transform);
		IsCloningMultiplayerMenu = false; // 关闭拦截标记
		_mpScreen.name = "Multi Play Menu";
		_mpScreen.transform.SetSiblingIndex(0);
		// 缓存核心容器
		_lobbyPaneContainer = _mpScreen.transform.Find(PLAY_PANE_PATH)?.gameObject;
		if (_lobbyPaneContainer == null) return Error(Localization.GetLog("UI_Manager.LobbyPaneContainerPathError"));
		_lobbyPaneContainer.name = "Lobby Pane";
		// 获取组件引用
		_playPane = _lobbyPaneContainer.GetComponent<UI_PlayPane>();
		_playPane.enabled = false;
		if (_playPane == null) return Error("UI_PlayPane 组件不存在 无法构建UI");
		// 清理不需要的元素
		Destroy(_mpScreen.transform.Find("GamemodeScreen")?.gameObject);
		// TODO: 复用这个按钮 换成新刷新+Discord链接按钮
		facility = _lobbyPaneContainer.transform.Find("Facility Button")?.gameObject;
		// 修复UI_LerpOpen组件可能存在的目标位置和缩放问题,防止界面打开动画异常
		FixLerpComponent(_lobbyPaneContainer);
		return true;
	}

	// 设置标签页按钮, 返回是否成功
	private bool SetupTabButtons() {
		_playPane = _lobbyPaneContainer?.GetComponent<UI_PlayPane>();
		if (_playPane == null) return Error("UI_PlayPane 组件不存在 无法构建UI");
		// 定位标签页
		_screenTabs = _playPane.tabGroup.gameObject;
		_screenTabButtons = _playPane.tabButtonRoot.gameObject;
		// 定位模板
		_tabButtonTemplate = _playPane.tabButtonAsset;
		if (_screenTabs == null || _screenTabButtons == null || _tabButtonTemplate == null)
			return Error($"Tab组件引用缺失 _screenTabs: {_screenTabs != null} " +
			$"_screenTabButtons: {_screenTabButtons != null} _tabButtonTemplate: {_tabButtonTemplate != null}");
		// 创建新按钮
		_newTabButton = Instantiate(_tabButtonTemplate, _screenTabButtons.transform);
		_newTabButton.name = "ModeButton_Lobby";
		_newTabButton.transform.Find("Text (TMP)")
			?.gameObject.GetComponent<TextMeshProUGUI>()
			?.text = Localization.Get("UI_Manager.LOBBY");
		// 设置排序
		_newTabButton.transform.SetSiblingIndex(1);
		_newTabButton.SetActive(true);
		return true;
	}

	// 设置标签页内容, 返回是否成功
	private bool SetupTabContents() {
		if (_playPane == null) return Error("UI_PlayPane 组件不存在 无法构建UI");
		// 缓存标签页内容容器 内容模板
		_screenTabObjects = _playPane.tabContentRoot.gameObject;
		_lobbyPaneTemplate = _playPane.scrollTabContentTemplate.gameObject;
		if (_screenTabObjects == null || _lobbyPaneTemplate == null)
			return Error($"Tab组件引用缺失 _screenTabObjects: {_screenTabObjects != null} _lobbyPaneTemplate: {_lobbyPaneTemplate != null}");
		// 创建多人大厅面板
		_mpLobbyPane = Instantiate(_lobbyPaneTemplate, _screenTabObjects.transform);
		_mpLobbyPane.name = "Lobby Pane - Scroll View Tab - Lobby";
		// 清理面板内部
		Transform? content = _mpLobbyPane.transform.Find("Viewport/Content");
		if (content != null) foreach (Transform child in content)
			Destroy(child.gameObject);
		// 添加大厅列表组件
		_mpLobbyPane.AddComponent<UI_LobbyListPane>();
		return true;
	}

	// 配置模式变体标签页
	private bool SetupMutators() {
		if (facility == null) return false;
		// 1. 清除除白名单外的组件
		// 保留 RectTransform / CanvasRenderer / Button / Image / UT_ButtonAudio / UI_PressButtonOnInput / UI_SelectEventTrigger
		var keepTypes = new HashSet<Type> {
			typeof(RectTransform),
			typeof(CanvasRenderer),
			typeof(Button),
			typeof(Image),
			typeof(UT_ButtonAudio),
			typeof(UI_PressButtonOnInput),
			typeof(UI_SelectEventTrigger)
		};
		foreach (Component comp in facility.GetComponents<Component>()) {
			if (comp == null) continue;
			if (!keepTypes.Contains(comp.GetType())) {
				Destroy(comp);
			}
		}
		// 2. 重设点击事件
		Button button = facility.GetComponent<Button>() ?? facility.AddComponent<Button>();
		button.onClick.RemoveAllListeners();
		button.onClick.AddListener(() => {
			/// <see cref="UI_LobbyListPane.Awake">
			EventBusGame.NotifyRefreshLobbyList();
		});
		// 3. 清除子对象 Roaches Icon
		Transform? roaches = facility.transform.Find("Roaches");
		if (roaches != null) Destroy(roaches.gameObject);
		Transform? icon = facility.transform.Find("Icon");
		if (icon != null) Destroy(icon.gameObject);
		// 4. 修改 Title (TextMeshProUGUI) 文字
		Transform? titleTransform = facility.transform.Find("Title")
			?? facility.transform.Find("Text (TMP)");
		var titleText = titleTransform?.GetComponent<TextMeshProUGUI>()
			?? facility.GetComponentInChildren<TextMeshProUGUI>(true);
		if (titleText != null) titleText.text = Localization.Get("UI_Manager.Refresh");

		return true;

		#region[Discord链接]

		//// 克隆一个选项按钮作为Discord链接
		//GameObject discord = Instantiate(_mutators.transform.Find("Options"), _mutators.transform).gameObject;
		//discord.name = "Discord";

		//var discordFitter = discord.GetComponent<ContentSizeFitter>() ?? discord.AddComponent<ContentSizeFitter>();
		//discordFitter.horizontalFit = ContentSizeFitter.FitMode.PreferredSize;

		//// 修改文字和字体
		//var discordText = discord.GetComponent<TextMeshProUGUI>() ?? discord.AddComponent<TextMeshProUGUI>();
		//discordText.enableWordWrapping = false;
		//discordText.overflowMode = TextOverflowModes.Overflow;
		//discordText.font = _mutators.transform.Find("Ironman Toggle/Background/Label (1)")?.GetComponent<TextMeshProUGUI>()?.font;
		//discordText.text = "MPMod Discord";
		//discordText.fontSize = 24;

		//// 添加点击事件
		//var discordButton = discord.AddComponent<Button>();
		//discordButton.onClick.AddListener(() => {
		//	// 打开Discord链接
		//	Application.OpenURL("https://discord.gg/DVr4h6Gc9w");
		//});

		#endregion
	}

	// 绑定标签页事件
	private void BindTabEvents() {
		if (_screenTabs == null || _newTabButton == null || _mpLobbyPane == null) return;

		var tabGroup = _screenTabs.GetComponent<UI_TabGroup>();
		if (tabGroup == null) return;

		tabGroup.tabs = new List<UI_TabGroup.Tab> {
			new UI_TabGroup.Tab {
				name = "lobby",
				button = _newTabButton.GetComponent<UnityEngine.UI.Button>(),
				tabObject = _mpLobbyPane,
				buttonText = _newTabButton.transform.Find("Text (TMP)").GetComponent<TextMeshProUGUI>()
			},
		};
	}

	#endregion

	#region[初始化UI关联]

	// 初始化UI关联
	public void Initialize() {
		// 移除点击事件
		_mpButton?.GetComponent<Button>()?.onClick.RemoveAllListeners();
		// 添加点击事件
		_mpButton?.GetComponent<Button>()?.onClick.AddListener(() => {
			// 触发大厅列表刷新事件
			/// <see cref="UI_LobbyListPane.Awake">
			EventBusGame.NotifyRefreshLobbyList();
		});
		// 修改关联菜单
		var menuButtonComponent = _mpButton?.GetComponent<UI_MenuButton>();
		if (menuButtonComponent == null) {
			MPMain.LogError(Localization.GetLog("UI_Manager.MenuButtonComponentNotFound"));
			return;
		}
		menuButtonComponent.screen = _mpScreen?.GetComponent<UI_MenuScreen>();
		// 初始化函数
		GameObject menu = _mainMenu!.Find(MAIN_MENU_PATH).gameObject;
		var uI_MenuComponent = menu.GetComponent<UI_Menu>();
		menuButtonComponent.Initialize(uI_MenuComponent);
	}

	#endregion

	#region[Loading界面构建]

	public void CreateLoadingScreen() {
		loadingTemplate = _mainMenu!.Find("Loading")?.gameObject;
		if (loadingTemplate == null) {
			MPMain.LogError(Localization.GetLog("UI_Manager.LoadingTemplateNotFound"));
			return;
		}
		var screenTransform = _screens!.Find(LOADING_SCREEN_PATH);
		newloading = Instantiate(loadingTemplate, screenTransform);
		newloading.AddComponent<UI_LoadingDisplay>();
		// 激活新Loading界面
		newloading.SetActive(true);
		// 调整层级到最前
		newloading.transform.SetSiblingIndex(screenTransform.childCount - 1);
	}

	#endregion

	#region[工具函数]

	// 修复UI_LerpOpen组件可能存在的目标位置和缩放问题
	private void FixLerpComponent(GameObject target) {
		var lerp = target.GetComponent<UI_LerpOpen>();
		if (lerp == null) return;

		// 获取私有字段的 FieldInfo
		// 游戏源码中的变量名: targetPosition, targetSize, rootPositon, rootScale
		Type type = typeof(UI_LerpOpen);
		BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;

		// 可能的字段名列表, 考虑到大小写错误
		string[] posFields = { "rootPositon", "rootPosition", "targetPosition" };
		string[] scaleFields = { "rootScale", "targetSize" };
		// 修正目标位置
		foreach (var fieldName in posFields) {
			type.GetField(fieldName, flags)?.SetValue(lerp, Vector3.zero);
		}
		// 修正目标缩放
		foreach (var fieldName in scaleFields) {
			type.GetField(fieldName, flags)?.SetValue(lerp, Vector3.one);
		}
	}

	// 统一的错误日志函数, 返回false方便在条件语句中使用
	private bool Error(string msg) {
		MPMain.LogError(msg);
		return false;
	}

	private void LogChildrenNames(Transform? parent) {
		if (parent == null) {
			MPMain.LogDebug("parent is null");
			return;
		}
		for (int i = 0; i < parent.childCount; i++)
			MPMain.LogDebug($"[{i}] {parent.name}: {parent.GetChild(i).name}");
	}
	#endregion

	#region[API函数]

	public static DataWriter BuildingMessage(string message, UIDisplayType type, ulong senderId = 0, ulong targetId = MPProtocol.BroadcastId, float duration = 5.0f, bool logToConsole = false) {
		if (message == null) return null;
		if (senderId == 0)
			senderId = MPSteamworks.UserSteamId;
		var writer = GetWriter(senderId, targetId, PacketType.GameUIMessage);
		writer.Put(message).Put((byte)type).Put(duration).Put(logToConsole);
		return writer;
	}

	#endregion

	#region[主游戏屏幕显示]

	public static void DisplayMessage(string message, UIDisplayType type, float duration = 5.0f) {
		var showSubtitles = SettingsManager.settings.showSubtitles;
		var uiMan = CL_GameManager.gMan?.uiMan;
		if (uiMan == null)
			return;
		try {
			switch (type) {
				case UIDisplayType.AscentHeader:
					uiMan?.ascentHeader.ShowText(message);
					break;
				case UIDisplayType.TipHeader:
					uiMan?.tipHeader.ShowText(message);
					break;
				case UIDisplayType.Header:
					uiMan?.header.ShowText(message);
					break;
				case UIDisplayType.HighscoreHeader:
					uiMan?.highscoreHeader.ShowText(message);
					break;
				case UIDisplayType.Subtitle: {
					SettingsManager.settings.showSubtitles = true;
					CL_UIManager.ShowSubtitle($"<delay={duration}>{message}");
					Instance.StartCoroutine(SubtitleDisplay(duration));
					break;
				}
				default:
					break;
			}
		} catch (Exception ex) {
			MPMain.LogError($"[MP UI] {ex.Message}");
			return;
		}

		IEnumerator SubtitleDisplay(float delay) {
			yield return new WaitForSeconds(1.5f + delay);
			SettingsManager.settings.showSubtitles = showSubtitles;
		}
	}

	#endregion

	#region[玩家抓握/拖拽切换]

	public void ShowStateIcon(ENT_Player.InteractType state) {
		// 获取准心对象
		var crosshairGo = CL_UIManager.instance.crosshairController.crosshairRoot?.gameObject;
		if (crosshairGo == null) return;
		// 获取精灵图
		Sprite iconSprite;
		if (state == ENT_Player.InteractType.grab)
			iconSprite = MPAssetManager.grubSprite;
		else if (state == ENT_Player.InteractType.hanging)
			iconSprite = MPAssetManager.hangSprite;
		else return;
		// 首次创建
		if (_stateImage == null) {
			var go = new GameObject("WKMP_State");
			go.transform.SetParent(crosshairGo.transform, false);
			_stateImage = go.AddComponent<Image>();
			var rect = go.GetComponent<RectTransform>();
			rect.sizeDelta = new Vector2(32, 32);
			rect.anchoredPosition = new Vector2(0, -20);
		}
		// 停止旧协程
		if (_fadeRoutine != null) {
			StopCoroutine(_fadeRoutine);
			_fadeRoutine = null;
		}
		// 切换精灵图
		_stateImage.sprite = iconSprite;
		// 设置透明度
		var color = _stateImage.color;
		color.a = 1f;
		_stateImage.color = color;
		// 启用组件
		_stateImage.enabled = true;
		// 启动协程
		_fadeRoutine = StartCoroutine(FadeStateIcon());
	}

	// 图标变淡协程
	private IEnumerator FadeStateIcon() {
		// 显示时长
		const float duration = 1.5f;
		float elapsed = 0f;

		while (elapsed < duration) {
			elapsed += Time.deltaTime;
			// 计算透明度并应用
			var color = _stateImage.color;
			color.a = 1f - (elapsed / duration);
			_stateImage.color = color;

			yield return null;
		}
		// 协程结束 关闭
		_stateImage.enabled = false;
		_fadeRoutine = null;
	}

	#endregion
}
