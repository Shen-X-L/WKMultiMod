pcmd添加是否房主检查
添加踢人指令

气笑了 场景同步需要改一下 部分直接生成道具的机器会因为相同的hash而无法生成物品
检查SpawnTable被调用的环节来确定哪些是场景同步进行的生成 (额外检查居住区 手电筒,信号枪 巢穴 手枪,弩枪 核心 手枪,弩枪)
UT_SpawnEntityByID 生成点 激活时进行生成判定 生成Item_Object子对象
UT_TriggerSpawner 蟑螂生成点
UT_SpawnChance 挂载在Item_Object上 关卡未激活时存在, 激活时进行关闭判定
UT_SPT_Spawner是什么?
部分 Piton Bean Rebar完全没有生成相关组件
在调用 HandholdManager.LoadHandholds 之前创建的对象被视为预制体的一部分。生成器仅在该呼叫后被触发

对于现代处理器来说，字节不对齐不是问题。
真正的瓶颈在于网络本身以及玩家之间的延迟。
通过网络传输数据比解析消息花费的时间要长得多。
我的方法大大减少了同步所需的带宽。数据对齐带来的速度提升只有在高强度计算时才会显现，而在这个模组中几乎不存在这种计算。

手雷 爆炸特效未同步
检查机器人的手榴弹可能的多次爆炸

为什么无法piton钉玩家 玩家拖拽(blockTags与玩家拖拽冲突)和生物索敌冲突(hitMask无法索敌Creature,修改hitMask可以让玩家在生物上钉piton)
修改hitMask添加生物层 + PitonRaycast 全替换为检测是否为生物层 是:额外判断是否为远程玩家 否: 执行原逻辑

DEN_Teeth进入处决有问题 仅控制镜头+手部 身体不变

DEN_VentThing
1. 解决索敌
2. 解决抓住后所有权转移
3. 注视后缩回问题
4. 抓住后手部对象位置需要偏移

索敌: 仅索敌

DEN_Turret
DEN_EngravedDoor(忽略)
DEN_Teeth.Awake AIC_Teeth_Chase.KillPlayerAnimation
ENV_BearTrap
DEN_Face.Start .Damage.HitShift
DEN_Hunter.TrackPlayerPosition .Start .TargetCollisionCheck
DEN_Mother.Damage 
DEN_VentThing.SetTarget
DEN_Remains_Active
DEN_RatKing
只索敌主玩家

岩钉爱好者可用拔出自动钻头, 拔出后其他玩家没有删除对应攀爬物 HandholdModule_GrantItemOnRelease

生物同步模块生物激活关闭先经过合并消除后再进行身份注册

仅有吐射动画,没有射击物

僵尸索敌坐标错误

HUNTER在场景切换后ID不一致(记录hunter生命周期触发) TEETH无法同步 NEST中部分生物的ID无法一致(僵尸)

所有者管理生物过长时间没有动作,建议重新裁决新所有者

借鉴 https://github.com/MirrorNetworking/Mirror/blob/master/Assets/Mirror/Core/NetworkWriter.cs 改进DataWriter显示重载
比如使用*(T*)ptr = value; 直接写入内存

可能重构AnimatorSyncFeature为检测Animator状态机参数而不是拦截IL

复活时攀爬物同步/场景物品同步

地图同步机制

重进指令 如果种子相同不刷新地图 仅同步

Noita和星际拓荒是怎么实现的盗版

切分MPCore

大厅可以用大厅码加入

lobbyrestart指令

Item携带模块数据进行序列化发送

剪刀跟随物

连接判断循环/完整玩家数据发送可能有卡顿

支持Lua自定义命令

修改死亡物品掉落 尝试同步

玩家离开时 所属物品销毁同步

玩家手持物品销毁同步

压缩玩家ID ulong->short 创建玩家ID字典类,数据储存在steamLobbyData中
分配规则??? 时间戳+(steamId hash)去除大部分冲突+LobbyData进行二次校验来进行偏移
LP组件使用压缩ID,RP中使用压缩ID+自定义玩家名字

重构捷径同步 Patch_WorldLoader.GenerateLevels_GenParams_Off

修复玩家手持磁盘,部分新道具的姿势

使用WKLib构建部分UI

玩家ID TMP组件变为UI显示

换个UI

UI_LobbyListPane.RefreshLobbyList换成对象池

重构NameTag为RPContainer进行挂载

他人想法:
游乐场模式击杀统计排行榜

Lua
修改mod标准格式为
Main.lua
PerkModule/
ItemModule/
Script/

PerkModule ItemModule变成不可读

可以修改AI队伍
API:生成投射物

