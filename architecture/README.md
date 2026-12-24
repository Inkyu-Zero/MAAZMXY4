# 项目结构与执行链路

本目录保存 MAAZMXY4 的维护者结构说明，与 `agent/`、`frontend/`、`native/` 等实现目录分开。本文描述当前源码的职责、依赖和数据流；具体行为以对应实现、实例参数及测试为准，不代表已发布客户端的能力清单。

最近结构核对：2026-11-16。主线任务、竞技场、盒子倍速、游戏管理、脚本工作台与资源生成共同复用既有宿主和 Maa；性能优化调查中的拟议方案不属于当前架构。

## 1. 如何查阅与维护

- 定位入口或改动跨越多个模块时，先看第 2～4 节；涉及执行时序、协议和所有权时看第 5～7 节。
- 修改目录、模块职责、进程/协议、资源生成、数据归属或构建入口时，同步更新本文对应表格和 Mermaid 图，并与实现一同提交。
- 文件移动后更新相对链接；生成资源变化时，沿“源输入 → 生成器 → 运行读取者 → 同步/打包”复核，不只修最终 JSON。
- 用当前实现核对图中的箭头。进程创建、请求通信、数据依赖和构建复制不是同一种关系，勿混写为直接函数调用。
- 不在这里记录个人路径、账号、录制、调试日志、机器采样、临时构建目录或未执行计划。工作区布局和研究证据另在本地保存。
- 文档变更检查内容、链接和 Mermaid 语法；实现变更按第 9 节选择对应验证。本文不额外授权实机操作、安装或发布。

## 2. 源码目录地图

```text
MAAZMXY4/
├─ architecture/                  项目结构、链路及维护入口（本文）
├─ assets/
│  ├─ interface.json              项目版本、任务、选项、控制器、资源及 Agent 配置
│  └─ resource/base/
│     ├─ pipeline/                Maa 任务与识别/动作节点，部分由工具生成
│     ├─ image/                   模板图片
│     ├─ model/ocr/               OCR 模型与字典
│     └─ default_pipeline.json    项目识别默认值
├─ agent/
│  ├─ main.py                     Maa Agent 入口
│  ├─ navigation/                 有界导航、同帧识别与关卡视野恢复
│  ├─ script_studio/              纯录制模型、Windows 输入采样
│  ├─ script_studio_service.py    JSON Lines 脚本工作服务
│  ├─ script_task.py              单轮状态、导航、回放衔接、返回与计次
│  ├─ battle_player.py            Maa 自定义战斗回放动作
│  ├─ recording_playback.py       共享时间线与输入清理
│  ├─ script_playback.py          通用纯输入回放
│  ├─ battle_outcomes.py          战斗结果/浮窗监测
│  ├─ box_speed_native.py         倍速切换与恢复的纯输入服务端
│  ├─ jzld/                      炼丹棋盘识别及决策
│  ├─ data/                      运行时导航、答题与百科等数据
│  └─ recordings/                经许可分发的默认模板及清单
├─ frontend/
│  ├─ upstream.json              固定宿主源码、哈希、覆盖层和补丁顺序
│  ├─ patches/                   接入固定 MFAAvalonia 的精确补丁
│  ├─ ScriptStudio/               按宿主项目布局组织的 C# / Avalonia 覆盖层
│  └─ tests/                     前端策略、协议和 headless 检查
├─ native/background_mouse_guard/  后台鼠标保护原生模块
├─ tools/
│  ├─ navigation_library.json     导航声明源
│  ├─ build_navigation.py         编译导航声明
│  ├─ build_script_tasks.py       生成共享脚本任务及扩展任务
│  ├─ mainline_tasks.py           主线与旧预设的公共定义
│  ├─ arena_tasks.py              竞技场配置生成
│  ├─ research/                  公开素材/数据提取与来源记录
│  ├─ launcher/                  Windows 启动器源码
│  ├─ installer/                 安装策略、依赖与盒子清单
│  └─ build_*.py / build_*.ps1    前端、原生模块、客户端和安装器构建
├─ tests/                        Python 逻辑、资源、原生内存控制器、Agent IPC 检查
├─ docs/zh_cn/                   使用、兼容迁移、设计和版本说明
└─ .github/workflows/            自动检查与构建入口
```

树中只列主要目录。`config/`、根 `recordings/`、根 `resource/`、`runtimes/`、`debug/`、`.runtime-cache/`、`dist/` 等通常属于运行副本、用户数据或构建产物；不能把本机恰好存在的目录当作规范源码。

## 3. 外部组件与运行进程

```mermaid
flowchart TB
    Launcher["Windows 启动器"] -->|启动| Host["MFAAvalonia 宿主进程\n任务队列 / 页面 / 实例设置"]
    Host -->|原生绑定| Maa["宿主内 MaaFramework\nTasker / Resource / Controller / Vision"]
    Host -->|创建并管理| Agent["Python Maa Agent\nagent/main.py"]
    Host -->|按用途创建并管理| Studio["Python 脚本服务\nscript_studio_service.py"]
    Maa <-->|Agent IPC 和自定义回调| Agent
    Host <-->|stdin/stdout JSON Lines| Studio
    Host -->|游戏管理的受控启动 / 重连| Box["外部造梦盒子进程\nAIR / 游戏窗口"]
    Maa <-->|Win32 截图与后台输入| Box
    Studio -->|纯输入回放或倍速专用控制器| Box
    InputGuard["后台鼠标保护原生模块"] -.->|保护持权会话| Box
```

- [启动器](../tools/launcher/Program.cs)的正常路径直接启动同目录 `MFAAvalonia.exe`，不是通过旧更新器启动。
- MFAAvalonia 完整宿主源码来自[固定清单](../frontend/upstream.json)，本仓库保存覆盖层及补丁，不是另一份完整前端源码。
- MaaFramework 提供控制器、资源、Pipeline、识别和 Agent 传输；不要把 Maa、MFAAvalonia 和本项目资源版本合成一个版本号。
- [Maa Agent](../agent/main.py)与[脚本服务](../agent/script_studio_service.py)是两种进程职责/协议，不可互换启动参数。脚本服务可有多个所有者，并非进程名相同就可以合并或清理。
- 盒子/AIR 是外部运行组件，其来源及摘要由[盒子清单](../tools/installer/box.json)固定。本仓库不维护完整游戏引擎源码。

## 4. 主要模块职责

| 层面 | 主要入口 | 职责与边界 |
| --- | --- | --- |
| 公共配置 | [assets/interface.json](../assets/interface.json) | 当前任务、选项、默认加入策略、控制器、Agent 和资源路径；实例已保存参数在执行时覆盖 |
| 宿主接入 | [frontend/patches](../frontend/patches)、[frontend/upstream.json](../frontend/upstream.json) | 注册页面、任务入口、设备/实例生命周期、纯输入路径及手动升级策略 |
| 任务计划 | [ScriptTaskExecution.cs](../frontend/ScriptStudio/Services/ScriptTaskExecution.cs)、[TaskScriptPlan.cs](../frontend/ScriptStudio/Services/TaskScriptPlan.cs) | 查询能力和绑定、合成当前实例覆盖参数，交回既有宿主执行 |
| 目录发现 | [task_catalog.py](../agent/task_catalog.py) | 从 interface、导入定义、实例任务和 Pipeline 发现执行能力；无 UI 副本白名单 |
| 单轮任务 | [script_task.py](../agent/script_task.py) | 固定录制修订、导航、进关、回放、失败重试、返回核验和完成状态 |
| 导航 | [catalog.py](../agent/navigation/catalog.py)、[runtime.py](../agent/navigation/runtime.py)、[stage_view.py](../agent/navigation/stage_view.py) | 目标/短流程优先、相关候选、有界返回/中转；操作后帧失效，不做全库轮扫或最短路径搜索 |
| 保护识别 | [recognition.py](../agent/navigation/recognition.py)、[battle_ui.py](../agent/battle_ui.py)、[battle_outcomes.py](../agent/battle_outcomes.py) | 同帧浮窗判定、付费/复活/结果处理及歧义停止 |
| 回放 | [battle_player.py](../agent/battle_player.py)、[recording_playback.py](../agent/recording_playback.py) | 接入 Maa 动作、按绝对时间调度，停止和失败时释放持有的输入 |
| 停止查询 | [task_control.py](../agent/task_control.py) | 当前动作/上下文内复用远端停止状态，等待时最短间隔 50ms；输入、结束和异常交接边界强制刷新，已取消则保持取消 |
| 通用播放 | [GenericScriptPlayback.cs](../frontend/ScriptStudio/Services/GenericScriptPlayback.cs)、[script_playback.py](../agent/script_playback.py) | 宿主拥有重复次数；播放阶段纯输入，不另做识图/导航/自动重启 |
| 倍速 | [NativeBoxSpeedSession.cs](../frontend/ScriptStudio/Services/NativeBoxSpeedSession.cs)、[box_speed_native.py](../agent/box_speed_native.py) | 每队列任务持有纯输入倍率会话，切换/恢复各发两次按键；不截图或 OCR 验证，回放时同步时钟 |
| 原生历史 | [NativeTaskHistory.cs](../frontend/ScriptStudio/Services/NativeTaskHistory.cs) | 按 Tasker 保护任务/停止的完整等待区间；空闲且结果已消费时调用现有 ClearCache，活动任务内不清空 |
| 配置保存 | [配置层](../frontend/ScriptStudio/Configuration)、[队列保存](../frontend/ScriptStudio/ViewModels/Pages/TaskQueueViewModel.Persistence.cs) | 按文件串行合并，写入成功后发布生效值。队列保留待重试的选项和历史记录 |
| 游戏管理 | [GameManagementService.cs](../frontend/ScriptStudio/Services/GameManagementService.cs)、[GameManagementPolicy.cs](../frontend/ScriptStudio/Services/GameManagementPolicy.cs) | 按实例管理明确目标进程、失败/内存/定时维护；在允许的任务边界恢复 |
| 恢复 | [TaskRecovery.cs](../frontend/ScriptStudio/Services/TaskRecovery.cs)、[game_management_login.py](../agent/game_management_login.py) | 预算、身份、窗口重绑、登录/已有存档核对及原轮继续，不递归重启 |
| 工作台 | [Views/Pages](../frontend/ScriptStudio/Views/Pages)、[ViewModels/Pages](../frontend/ScriptStudio/ViewModels/Pages)、[ScriptTimeline.cs](../frontend/ScriptStudio/Controls/ScriptTimeline.cs) | 脚本库、录制、时间轴和交互；页面不拥有第二个游戏任务调度器 |
| 编辑/采样 | [model.py](../agent/script_studio/model.py)、[capture.py](../agent/script_studio/capture.py) | 模型校验与编辑；钩子采样、焦点暂停和草稿。采样不发送游戏输入 |
| 用户库 | [recording_store.py](../agent/recording_store.py)、[script_library.py](../agent/script_library.py)、[recording_folders.py](../agent/recording_folders.py) | 模板首次入库、修订/锁/路径保护、绑定、分组、备份和原子写入 |
| 迁移 | [task_asset_sync.py](../agent/task_asset_sync.py)、[task_instance_migration.py](../agent/task_instance_migration.py)、[legacy_script_bindings.py](../agent/legacy_script_bindings.py)、[PersonalTransfer.cs](../frontend/ScriptStudio/Services/PersonalTransfer.cs) | 公共任务兼容迁移、旧绑定、个人 ZIP 预览/导入与回滚 |
| 专项任务 | [adventure.py](../agent/adventure.py)、[adventure_logic.py](../agent/adventure_logic.py)、[jzld_action.py](../agent/jzld_action.py)、[jzld](../agent/jzld) | 大冒险读题/决策、炼丹识图/决策；复用已有控制器和资源 |
| 百科/说明 | [GameDatabaseCatalog.cs](../frontend/ScriptStudio/Services/GameDatabaseCatalog.cs)、[PageTourHost.cs](../frontend/ScriptStudio/Services/PageTourHost.cs) | 离线知识数据及页面说明，不借展示行为连接游戏或启动任务 |
| 窗口/输入 | [window_geometry.py](../agent/window_geometry.py)、[mouse_input.py](../agent/mouse_input.py)、[background_mouse_guard](../native/background_mouse_guard) | 窗口身份/坐标租约、后台输入与所有者释放 |
| 日志清理 | [LogCleanup.cs](../frontend/ScriptStudio/Services/LogCleanup.cs)、[LogCleanupView.cs](../frontend/ScriptStudio/Views/UserControls/LogCleanupView.cs) | 性能设置中的手动清理；预览后确认，仅处理固定日志目录中的普通 `.log` 文件，保留占用/变化文件及用户数据 |
| 日志窗口 | [LogRetention.cs](../frontend/ScriptStudio/Services/LogRetention.cs)、[GlobalConfiguration.LogRetention.cs](../frontend/ScriptStudio/Configuration/GlobalConfiguration.LogRetention.cs)、[rolling_log.py](../agent/rolling_log.py) | 全局设置默认开启，可即时切换并持久化；宿主维护 `debug` / `logs` 合计 64 MiB 目标，文件通知增量计量、最旧关闭块优先回收；前端/Python 以 4 MiB 分块，Maa 保留原生分块 |

## 5. 任务、录制与恢复链路

### 5.1 普通任务

```mermaid
sequenceDiagram
    participant Q as 宿主任务队列
    participant P as ScriptTaskExecution
    participant S as 脚本服务/任务目录
    participant M as Maa Tasker
    participant A as Python Agent
    participant G as 目标游戏窗口
    Q->>P: 当前任务、实例参数和取消令牌
    P->>S: execution_plan
    S-->>P: 能力、绑定、录制修订和恢复配置
    P->>S: 关闭只读计划服务
    alt 未绑定
        P-->>Q: 正常停止，不计成功
    else 绑定有效
        P->>M: 按执行模式合成 Pipeline 覆盖
        M->>A: 自定义单轮/回放动作
        A->>M: 同帧识别、后台输入及任务结果请求
        M->>G: 受控截图/输入
        G-->>M: 图像与执行结果
        M-->>A: 识别/动作结果
        A-->>M: 单轮状态、返回或失败路线
        M-->>P: 任务结果
        Note over P,M: 状态已复制且 Tasker 空闲后清理历史；活动等待仍持有保护
        P-->>Q: 交回结果，由所属流程计次/清理
    end
```

绑定的 `pipeline` 模式只替换回放段，`replace` 模式明确替代整任务；允许的恢复边界不同。普通单轮先固定脚本哈希，失败重试仍属于同一轮，目标和返回确认后才计次；不以“回放时间走完”普遍替代任务成功。

竞技场从普通地图顶部固定区域的展开箭头进入活动菜单，再按当前帧的竞技场图标匹配框进入对手列表；菜单已展开时直接使用，世界地图经南瞻部洲中转，不绕行须弥山。入口沿用同帧识别、浮窗保护和点击后核验，图标的颜色条件相对匹配框取样以适应缩放。已经位于旧版须弥山日常菜单时仍可使用原有入口。

```mermaid
flowchart LR
    World["世界地图"] --> Map["南瞻部洲 / 当前普通地图"]
    Map -->|顶部展开箭头| Menu["活动菜单"]
    Menu -->|竞技场图标| Arena["对手列表"]
    Arena -->|当前实例选择| Round["共享战斗单轮"]
```

竞技场使用共享单轮流程。回放结束时若仍是战斗画面，最多再观察 4 秒。任务根据结算标题区分胜负，识别返回按钮后回到对手列表。胜利并核验返回后才计次，战败沿用本轮重试设置。主线旧预设复用公共入口定义，同时保留原任务标识与绑定。

### 5.2 编辑、录制与通用播放

```mermaid
flowchart LR
    Page["工作台页面"] --> Session["文档会话与选区"] --> Client["ScriptStudioClient"]
    Service --> Cache["按文件和内容摘要缓存元数据"]
    Client <-->|JSON Lines 请求/响应| Service["StudioService"]
    Service --> Model["RecordingDocument\n校验 / 编辑 / 撤销 / 序列化"]
    Service --> Capture["CaptureSession\n钩子入队 / 焦点 / 暂停"]
    Service --> Store["录制库\n修订 / 锁 / 原子写入"]
    Capture -->|停止后导入草稿| Model
    Model -->|显式保存| Store
    Queue["宿主通用播放任务"] --> Client
    Service --> Playback["PlaybackJob / 共享时间线"]
    Playback -->|持有输入权| Window["已选游戏窗口"]
```

服务先串行匹配请求与响应 ID，业务校验失败保留草稿；断线结束本次会话，不让旧响应污染新会话。录制失焦暂停，与后台回放是不同规则。通用播放的截图暂停不禁止独立的倍速切换确认阶段。

脚本工具通过 `view=editor` 请求精简响应，保留默认协议供其他调用方使用。列表每次核对文件内容摘要，缓存只存有界元数据，绑定和可执行性按当前快照计算。保存已有脚本后用 `saved_item` 更新单行，新文件或旧服务走完整刷新。队列中的绑定状态仅供查看，运行计划仍读取当前绑定。

### 5.3 失败重试与恢复

```mermaid
flowchart TD
    Run["当前轮执行"] --> Result{"任务结果"}
    Result -->|目标及返回已确认| Count["由所属流程计次"]
    Result -->|允许的失败| Retry{"本轮重试政策"}
    Retry -->|继续重试| Run
    Retry -->|耗尽或确认无法继续| Enabled{"独立恢复是否启用"}
    Enabled -->|否| Stop["停止，在任务日志显示原因与处理建议"]
    Enabled -->|是且预算允许| Recover["显示恢复原因 / 核验进程 / 重启并绑定窗口"]
    Recover --> Login["核验指定的已有存档及选填名称 / 加载就绪"]
    Login -->|成功| Run
    Login -->|失败| Stop
    Result -->|取消、阻断、歧义、身份或录制变化| Stop
    Count --> Maintenance["有待执行维护时，在允许边界处理"]
    Maintenance --> Next["进入下一轮或结束"]
```

挂机的无限刷取/重试与有限的进程恢复预算分属不同机制；挂机不自动开启重启。游戏管理的内存采样只负责请求维护，不能另起输入循环。恢复失败不会再次递归恢复。

[导航生成器](../tools/build_navigation.py)按资源库的 `fixed_probe_margin` 给固定单图模板及其配套色点留出搜索余量。短边为 720 时，水平余量随离左边缘的距离增加。相对定位、排序匹配、心法选中底色、付费确认和关卡地标沿用各自的条件。点击使用当帧的模板匹配框。录制、回放和窗口恢复分别保留初始尺寸，限制物理与归一化的累计偏差。

战前心法沿用任务设置节点的 `mind_method_mode` 和 `mind_method_slot`。宿主队列重复与游戏管理分轮执行各自传递续轮信息，原生任务用入口命中次数区分首轮。Agent 在进关前复用导航访问背包，按用户选定的按钮切换并核对选中底色，再继续原任务。

前端核对本轮状态文件的运行标识和实例标识后，读取 Agent 提供的错误原因与说明。任务日志在自动恢复前显示警告，在最终停止时显示错误、处理建议和求助截图提示。窗口适配失败时显示实测尺寸和目标尺寸。导航定位失败时使用最后一帧判断是否需要提示宽高比偏差。求助截图由用户自行提供。

### 5.4 生存大冒险与策略资产

[自动答题说明](../docs/zh_cn/生存大冒险-使用说明.md)介绍两条路径的使用条件。选项 `生存大冒险答题策略` 由当前实例保存。`assets/interface.json` 中的两项选择把 `strategy` 写到 `生存大冒险_初始化` 的 `custom_action_param`。旧实例缺项按 `dp` 处理。启动前按此选项加载所需模型，接管现有对局时从同一节点读取覆盖参数和游戏管理检查点。

```mermaid
flowchart TD
    UI["任务设置 · 答题策略"] --> I["生存大冒险_初始化 的实例参数"]
    I --> E["大地图、菜单或卡片入口"]
    I --> T["接管当前题目"]
    E --> A["adventure.py 初始化当局账本"]
    T --> A
    A --> Q["识别事件、题号、六维和历史"]
    Q --> C{"实例选择"}
    C -->|dp| DP["adventure_logic.py 动态规划"]
    C -->|rl| RL["adventure_policy.py 确定性推理"]
    DP <--> M["按角色保存的 DP 表"]
    Source["离线训练产物 best.zip 和配套元数据"] --> Export["tools/export_adventure_policy.py"]
    Export --> NPZ["agent/data/adventure_baseline.npz"]
    NPZ --> RL
    DP --> R["Decision 决策及选项框"]
    RL --> R
    R --> P["现有答题与结算流程"]
    P -->|下一题| Q
    P -->|确认整局结算| F["游戏管理检查点"]
```

- [adventure.py](../agent/adventure.py) 在同一局复用题库和识别布局。重复题沿用上次选择，不累加两次收益。中途接管使用当前画面和后续已答历史。两条路径均沿用现有结算识别，游戏管理在整局结算后才执行计划维护。
- [adventure_logic.py](../agent/adventure_logic.py) 在内存中按题号和已抽事件集合分组，组内以六维为键，共享相同分值。180 万状态上限内优先保留计算成本高的开局分支。`debug/exact_cache/` 的 v4 文件逐组存取，兼容 v3 单表。常规新增至少 2 万状态或迁移旧格式时在结算后尝试写回。发生裁剪时，已有表只在开局分支未丢失且覆盖增长时更新。较小的裁剪表不能覆盖完整表。旧版已裁剪且计数偏低的 v3 文件允许按实际条目迁移。发布前复核文件修订，持锁原子替换。
- [导出工具](../tools/export_adventure_policy.py) 读取 SurvivalRL baseline 的最佳检查点及训练元数据，核对题目、门槛、收益、角色和网络形状，只导出推理所需的数组。当前模型来自 1,000 万步、`single_score`、`all41`，非健康属性下限为零。原检查点 SHA-256 为 `40846ead98bf9d8a1166f0a21114e725e933b2f673ca1f6d2d5baa9c29c96621`。训练项目、优化器和 PyTorch 均不进入客户端。
- [adventure_policy.py](../agent/adventure_policy.py) 仅在选择 PPO 时校验文件 SHA-256 和规则摘要，使用 NumPy 计算 295 维输入、两个 128 单元隐藏层和 4 个动作分值。开始冒险前无法载入模型会停止并提示改用 DP。模型更新时同步 `MODEL_SHA256`、`RULES_SHA256` 和基准样例，使用 [自检工具](../tools/check_adventure.py) 比较 `assets/data/` 与 `agent/data/` 下的两份 JSON。
- [任务资源迁移](../agent/task_asset_sync.py) 核对策略文件后计划模型、题库、界面特征、任务选项及各实例数据的更新。完整客户端由 [build_release.py](../tools/build_release.py) 额外核对实现和资源版次。安装后的目录不依赖训练工程。

### 5.5 任务进度与脚本界面

```mermaid
sequenceDiagram
    participant Q as 宿主队列
    participant R as TaskRunReporter
    participant M as Maa 任务
    participant A as Python Agent
    Q->>R: 绑定处理器、队列行和 RunId
    Q->>M: 追加任务
    M-->>Q: 原生任务 JobId
    Q->>R: 关联 JobId
    M->>A: 任务回调
    A-->>R: task_progress 阶段、轮次标识与原因码
    R-->>Q: 更新当前行，忽略过期通知
    M-->>Q: 任务结果或检查点
    Q->>R: 结束本轮展示订阅
```

[TaskRunFeedback.cs](../frontend/ScriptStudio/Services/TaskRunFeedback.cs) 只负责展示。`script_task.py` 输出的可选通知只传受限字段。原生任务的多轮共用一个任务 ID，通过独立轮次标识去重。托管任务由游戏管理在核实检查点后更新计数。宿主允许失败后继续时只计成功的迭代。[队列反馈控件](../frontend/ScriptStudio/Views/UserControls/RunFeedbackView.cs) 只复制预定义原因和建议，不拼接原始日志、窗口标题或文件路径。

任务计划按 `name` 和 `entry` 筛选目标，再合并实例选项。完整脚本目录查询保留全部任务。录制首轮完整解析，后续在输入前复核绑定、模式、文件名与内容摘要。恢复不能换用新修订。

[设置分组](../frontend/ScriptStudio/Helper/TaskOptionSections.cs) 集中处理顺序、折叠摘要和窄窗口布局，持久化选项标识保持不变。[绑定选择器](../frontend/ScriptStudio/Views/Pages/ScriptStudioView.Bindings.cs) 用任务 ID 保存筛选外的选择，向脚本服务传入目录 ID 集合。录制租约只允许所属进程和当前回调释放。[时间轴索引](../frontend/ScriptStudio/Controls/TimelineIndex.cs) 按时间范围定位候选，再纳入跨视口长按和拖动中的事件。

### 5.6 配置保存与恢复

```mermaid
flowchart LR
    Form["游戏管理草稿"] --> Change["本次修改的字段"]
    Batch["任务、选项与历史"] --> Change
    Change --> Lock["按路径串行并核对修订"]
    Lock -->|读取失败或同字段冲突| Keep["保留原件，提示处理"]
    Lock -->|合并不同字段| Temp["同目录临时文件"]
    Temp -->|原子替换成功| Applied["发布生效值"]
    Temp -->|失败| Keep
```

[配置文件操作](../frontend/ScriptStudio/Configuration/ConfigurationFiles.cs)在目标目录的 `.maazmxy4-rollback/` 保留每个文件上一个版本的 `.previous`。旧实例迁移写入目标后才归档原文件，归档以 `.legacy` 结尾。手动导出的个人配置 ZIP 独立管理。

## 6. 协议与所有权

| 对象 | 所有者/协作方式 | 生命周期约束 |
| --- | --- | --- |
| 宿主任务队列与重复 | MFAAvalonia 的任务执行层 | 普通原生任务与通用播放的计次归属由执行模式决定，避免双重计次 |
| Maa 自定义回调 | Resource 绑定的 Agent 通道 | 正向回调和反向 context/controller 请求保持配对；共享请求覆盖等待/读取的完整串行区间 |
| 脚本服务进程 | 创建该 ScriptStudioClient 的页面或任务服务 | 只读计划返回后立即退出；编辑、播放、倍速服务保留各自草稿/输入/恢复所有权，不批量关闭同名进程 |
| 游戏进程/窗口 | 明确选择或已保存身份验证的管理会话 | 不取枚举首项；重启后核对新 PID、路径、窗口和指定的已有存档；账号与角色名称按字段选填 |
| 输入权 | 当前回放/任务及其租约 | 录制仅采样；监测不夺输入权；取消/异常仍补释放按键和鼠标 |
| 当前帧与点击框 | 一次观察及控制器会话 | 当前帧内复用；输入、移动、重连后失效；使用新帧的目标框 |
| 洲地图地标 | 导航生成器读取地标裁片位置和地图滚动轴 | 将布局约束编译为同帧局部识别，未命中时回退到原范围；地标仅用于核对地图 |
| 预览 | 宿主截图控制器及显示订阅 | Win32 共享控制器；旧连接代次的帧不可回填；暂停显示不等于暂停任务 |
| 倍速 | NativeBoxSpeedSession | 同一任务的多轮复用；恢复操作完成后发布完成；仅持有后台输入控制器，不加载截图资源或 OCR 模型 |
| Maa 查询历史 | NativeTaskHistory 与 Tasker 所有者 | 任务/停止从派发到 Wait 完成持有租约；清理与新租约互斥，取消仍在运行时跳过，下一空闲边界再处理 |
| 库文件/绑定/分组 | 库锁、修订哈希、原子发布实现 | 保存保留未知字段；同名和并发变化不能覆盖；坏索引诊断而非重置 |

[截图测速](../frontend/ScriptStudio/Services/ScreencapBenchmark.cs) 只复用同一控制器、进程、可见窗口、尺寸和截图方式下 60 秒内有效的耗时。连接变化、失败或目标失效时重新测量。纯回放不创建截图控制器。`agent/view_scale.py` 使用原生控制器句柄区分连接，复用初帧已经满足的 720 短边设置。读取到加载画面后，`enter_stage` 逐步降低轮询频率，保留暂停、遮挡和停止处理。

## 7. 数据、生成与运行副本

普通日志索引跳过固定状态目录 `debug/task-runs/` 和 `debug/game-management/`。[LogHistory.cs](../frontend/ScriptStudio/Services/LogHistory.cs) 仅在用户请求时统计记录、截图和策略缓存。历史记录清理独立预览，只处理可确认已结束且早于指定保留期的状态文件，删除前核对文件身份和摘要。

日志由宿主 `LoggerHelper` 根据全局 `appsettings.json` 的 `LogRetention.Enabled` 启停一个保留服务，缺项默认开启，所有实例与 Agent 共用该数据目录预算。设置在日志器启动时读取，早于普通实例配置初始化；关闭时不创建监听器或回收任务，运行中关闭则取消并等待旧所有者完成，重新开启先核算积累的日志。设置保存复用宿主写锁、保留未知字段并原子替换，旧内容留唯一备份；设置读取只发生在启动，切换更新内存状态，不进入日志追加路径。手动清空与基础写入、分块仍独立可用。

启用时，每次文件变更进入去重队列，200ms 内合并更新；启动、目录结构变化或通知溢出时才重建全量索引。无日志变化且没有超限占用块待重试时，服务不轮询磁盘。当前未封块文件不强行截断，权限或占用导致无法回收时允许超过目标。

```mermaid
flowchart LR
    Writers["前端 / Agent / Maa 日志"] --> Files["debug 与 logs 的 .log 文件"]
    Setting["全局开关：默认开启，持久保存"] --> Enabled{"启用滚动刷新？"}
    Enabled -->|是| Events["文件变更通知"]
    Enabled -->|否| Off["停止自动监听与回收"]
    Files --> Enabled
    Events --> Queue["路径归一化与去重队列"]
    Queue --> Index["增量更新总字节与时间索引"]
    Index --> Budget{"超过 64 MiB？"}
    Budget -->|否| Wait["等待下一次变更"]
    Budget -->|是| Oldest["最旧已关闭块优先"]
    Oldest --> Safe["同一文件句柄核验与删除"]
    Safe --> Index
```

```mermaid
flowchart LR
    Nav["tools/navigation_library.json"] --> GenNav["build_navigation.py"]
    GenNav --> NavPipe["assets/resource/base/pipeline/navigation.json"]
    GenNav --> Routines["agent/data/navigation/routines.json"]
    Source["公开素材 / 数据来源与哈希"] --> Research["tools/research 提取工具"]
    Research --> Images["assets/resource/base/image"]
    Research --> Data["agent/data"]
    Profiles["任务 profiles / 模板 / 主线数据"] --> GenTask["build_script_tasks.py\n及 bounty / mainline / arena 生成器"]
    GenTask --> TaskPipe["assets/resource/base/pipeline"]
    GenTask --> Interface["assets/interface.json"]
    TaskPipe --> Package["受控同步 / 完整包构建"]
    NavPipe --> Package
    Interface --> Package
    Images --> Package
    Data --> Package
    Routines --> Package
    Package --> Runtime["运行根 interface.json / resource / agent"]
```

生成器的具体输出以代码为准；并非 `pipeline/` 下每一个文件都能由同一个生成器重建。[build_navigation.py](../tools/build_navigation.py)、[build_script_tasks.py](../tools/build_script_tasks.py)、[mainline_tasks.py](../tools/mainline_tasks.py)、[arena_tasks.py](../tools/arena_tasks.py)是主要入口。

| 数据 | 规范位置 | 运行/交付边界 |
| --- | --- | --- |
| 公共任务定义、模板、模型 | `assets/interface.json`、`assets/resource/base/` | 打包后成为根 `interface.json`、`resource/base/`；单改源码不会自动更新已安装副本 |
| Agent、导航/百科/答题数据 | `agent/`、`agent/data/` | 随包分发；不能把用户库放进 Agent |
| 默认录制模板 | `agent/recordings/manifest.json` 及获准模板 | 首次入用户库；不覆盖用户编辑，不复活用户删除项 |
| 用户录制、绑定、文件夹 | 运行根 `recordings/` | 私人数据；不提交/打包；分组索引不改变脚本内容/哈希 |
| 实例设置与布局 | 运行根 `config/`、相应布局文件 | 迁移保留已有设置和未知字段；UI展示不改长期任务设置 |
| 草稿、恢复、备份 | 对应服务和迁移模块管理的位置 | 先校验/备份，再原子写入；失败可回滚 |
| 日志与运行状态 | 运行根 `debug/` 等 | 调查证据，默认不作为公共资产 |

[任务同步命令](../tools/sync_task_assets.py)和[安装程序](../tools/installer/install_support.py)共用 [task_asset_sync.py](../agent/task_asset_sync.py) 的迁移计划。[sync_to_runtime.py](../tools/sync_to_runtime.py) 仅同步答题资源。

```mermaid
flowchart LR
    Interface["旧接口 + 新任务定义 + 退役清单"] --> Plan["prepare_task_assets"]
    Queue["原实例和历史标记"] --> Merge["task_instance_migration.py"]
    Plan --> Merge
    Queue --> Legacy["legacy_script_bindings.py"]
    Plan --> Legacy
    Merge --> Changes["按文件列出差异"]
    Legacy --> Changes
    Changes --> CLI["同步命令预演或备份后写入"]
    Changes --> Installer["安装程序暂存个人配置差异"]
```

- 队列按名称和入口匹配。入口变更时只迁移可确定的旧入口及其删除标记。同一入口的多行任务分别保留。新旧入口共存时沿用新入口的设置。
- 刷取次数输入与原生轮数分别保存。选项排序变化时按候选名称定位，改名时可按唯一标签匹配。旧脚本选择从原实例读取，已有绑定优先。
- [迁移回归](../tests/test_task_asset_sync.py)覆盖缺省字段、多实例、旧选项转换和并发写入。[安装回归](../tests/test_installer.py)核对安装路径及配置暂存。

## 8. 构建与交付链

```mermaid
flowchart TD
    Manifest["frontend/upstream.json\n固定归档与哈希"] --> Prepare["build_frontend.ps1\n校验 / 按序补丁 / 复制覆盖层"]
    Patches["frontend/patches 单步或同文件有序多步"] --> Prepare
    Overlay["frontend/ScriptStudio"] --> Prepare
    Prepare --> Frontend["前端程序 + 依赖 + 构建记录"]
    LauncherSource["tools/launcher"] --> LauncherBuild["build_launcher.ps1"]
    NativeSource["native/background_mouse_guard"] --> NativeBuild["build_mouse_guard.ps1"]
    Frontend --> Bundle["build_release.py --client"]
    LauncherBuild --> Bundle
    NativeBuild --> Bundle
    Resources["规范资源与Agent"] --> Bundle
    Python["固定Python运行时及动态依赖"] --> Bundle
    Box["固定官方盒子ZIP与清单"] --> Bundle
    Bundle --> Zip["完整客户端ZIP"]
    Zip --> Verify["build_release.py --verify-client\n依赖与内容校验"]
    Zip --> Installer["build_installer.py\n安装EXE"]
    Verify --> Delivery["按当次范围验收、安装或发布"]
    Installer --> Delivery
```

前端构建输出不等于完整客户端。`build_frontend.ps1 -Install` 只处理其管理的前端文件，不代替资源同步。源码提交、构建、安装和远端发布分别记录；通用 MFA 自动更新保持禁用，当前完整客户端采用手动升级。

构建过程按清单恢复受管宿主目标再组合补丁；不要直接修改生成缓存。新增目录 `architecture/` 是仓库维护文档，不是运行依赖；不要因为新增说明而扩大客户端的收集范围。操作细节见 [frontend/README.md](../frontend/README.md)、[迁移说明](../docs/zh_cn/个人配置备份与迁移.md)和[发布规范](../docs/zh_cn/更新协议与发布规范.md)。

[setup_runtime.py](../tools/setup_runtime.py) 在目标同一卷的临时目录构建 Python，先交给 [runtime_check.py](../tools/runtime_check.py) 检查包来源并运行两种模型的推理样例。验证成功后才把旧目录改名留存并切换新目录。切换失败时恢复原目录，遇到并发占用保留回退位置。`refresh_roi.py --check` 在内存比较每个坐标源的展开结果，发布校验覆盖全部声明的入口、跨文件链接、模板和录制返回路径。

## 9. 修改时的定位与验证入口

| 改动 | 先看 | 对应检查 |
| --- | --- | --- |
| 生存大冒险 | `adventure.py`、`adventure_logic.py`、`adventure_policy.py` | `test_adventure_policy.py`、`test_adventure_transport.py`、`test_game_management.py`、`tools/check_adventure.py` |
| 活动与截图复用 | `fuguo_action.py`、`voyage_action.py`、`view_scale.py` | `test_activity_lifecycle.py`、`test_runtime_efficiency.py`、`test_stage_entry_fast.py` |
| 任务参数、绑定和计次 | `task_catalog.py`、`script_task.py`、`TaskScriptPlan.cs` | `test_task_catalog.py`、`test_script_round.py`、`test_script_bindings.py`、`frontend/tests/TaskOptions/` |
| 导航/模板/关卡 | 导航库、生成器、`agent/navigation/` | navigation/mainline/arena 相关测试、生成一致性、内存控制器、Agent IPC |
| 回放/结果保护 | `recording_playback.py`、`battle_outcomes.py` | playback/outcomes/round transport 测试；模拟输入不替代人工验收 |
| 游戏管理/恢复 | GameManagement/TaskRecovery 服务 | `frontend/tests/GameManagement/`、`frontend/tests/NativeRecovery/`、game_management transport |
| 编辑/录制/库 | model、capture、store、工作台页面 | studio/model/capture/library 测试、`frontend/tests/StudioPage/`、`StudioClient/` |
| 页面说明/预览 | PageTourHost、LiveViewFrameGate、宿主补丁 | `frontend/tests/PageTours/`、`LiveView/`、焦点与生命周期检查 |
| 数据迁移 | task_asset_sync、PersonalTransfer | migration/asset_sync 测试、PersonalTransfer 与 PersonalTransferUi |
| 构建/安装 | 固定清单、build_release、installer | release/installer/bundled_box 检查与包内依赖探针；范围按当次任务确定 |

原生导航通过 `NAVIGATION_NATIVE_TESTS=1` 启用，真实 Agent IPC 通过 `MAA_AGENT_NATIVE_TESTS=1` 启用；部分语料还要求显式设置素材路径。缺少依赖/语料而跳过不能记为通过。测试使用独立目录和配置，构建及验证产物放在源码/日常客户端之外。

### 航海寻宝（2.5.3）

任务从 `航海寻宝_执行日` 进入，按执行日和导航流程到达 `航海寻宝_入口`，再调用 Agent 动作 `voyage_run`。`agent/voyage_action.py` 将当前控制器绑定的窗口句柄和进程号交给 `agent/voyage/run_zmxy4.py`，并向任务队列返回子进程结果。子进程使用 Maa FramePool 获取画面，用 `agent/voyage/weights/best.onnx` 识别船只，并读取 `agent/voyage/data/scenario.json`。重建内嵌 Python 时，`tools/setup_runtime.py` 按 `tools/voyage-requirements.txt` 安装 Windows x64 航海依赖到 `runtimes/python/voyage-site/`。航海子进程加载该目录。共享的 pywin32 和 Windows 通知组件按 `tools/windows-requirements.txt` 装入标准 site-packages，沿用上游 DLL 查找位置。

航海输出即时显示，磁盘按最多 32 行批量追加，并利用已有进程轮询刷新，退出前排空。诊断图默认关闭，`MAAZMXY4_VOYAGE_ROOM_IMAGES=1` 和 `MAAZMXY4_FUGUO_IMAGES=1` 分别启用航海换房和福果来状态图。福果来仅向绑定窗口发送按键，窗口身份变化、取消和持续缺帧都结束当轮。

## 10. 常见误读

- 运行根 `resource/` 不是规范 `assets/resource/`；安装副本不是源码树。
- `frontend/ScriptStudio/` 是覆盖层；旁边缓存中的完整 MFAAvalonia 源码是构建派生物。
- Maa Agent 和 JSON Lines 脚本服务不共享同一种协议；单纯并行请求可能错配响应。
- 页面、监测和预览不应另建任务输入所有者；控制器与进程必须按所有者释放。
- 导航图表示声明和有限候选，不是要恢复全图寻路/全库轮扫。
- 盒子渲染帧率、预览帧率、截图频率和回放倍率不是同一个速度参数。
- 既有源码、开发分支能力和正式 Release 能力不同；阅读发布说明判断用户实际可用功能。
