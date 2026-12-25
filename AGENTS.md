# MAAZMXY4 工程协作

适用于全仓库。开始工作时，若仓库根目录存在 `AGENTS.local.md`，先读取并遵循其中的本机约定。文件不存在时直接跳过。本地规则不提交、不打包、不发布。

以用户当次要求和当前分支实现为准。按任务阅读下表中的相关专题和对应源码，历史报告用于追溯问题。

## 按任务查阅

| 涉及的改动 | 阅读入口 | 主要源码 |
| --- | --- | --- |
| 脚本库、录制、时间轴、绑定、任务选项、迁移 | [脚本与数据](docs/zh_cn/工程协作/脚本与数据.md) | `agent/script_studio/`、`agent/task_catalog.py`、`frontend/ScriptStudio/` |
| 前端构建、窗口、预览、进程、输入延迟 | [前端与进程](docs/zh_cn/工程协作/前端与进程.md) | `frontend/upstream.json`、`frontend/patches/`、`frontend/ScriptStudio/Services/` |
| Pipeline、导航、悬赏、回放、结算、游戏恢复 | [任务与导航](docs/zh_cn/工程协作/任务与导航.md) | `assets/resource/base/`、`agent/navigation/`、`agent/battle_player.py` |
| 测试选择、原生通信、故障注入、实机验收 | [验证入口](docs/zh_cn/工程协作/验证入口.md) | `tests/`、`frontend/tests/` |
| 安装、更新、打包、发布、Git 交付 | [安装与发布](docs/zh_cn/工程协作/安装与发布.md) | `tools/`、`frontend/ScriptStudio/Services/FrontendUpdatePolicy.cs` |

## 工作方式

- 开始时用 `git rev-parse --show-toplevel`、`git status --short --branch`、`git remote -v` 确认工作树、已有改动和远端。区分源码、预览和日常客户端。
- 先兼容，再重构。按需求做小改动，跨模块分批验证。确需重构时说明原因及行为变化。无关问题单独报告。
- 复用宿主队列、控制器、脚本模型和迁移工具。任务差异由配置或 Pipeline 表达。
- 可选字段缺失时使用默认值并记录提示，保留未知字段和用户定制。按能力适配环境。校验聚焦数据损坏、越界和误操作，避免把安装记录或内部约定变成启动门槛。
- 记录异常类型和消息，异常路径也释放资源、恢复控制器设置。调整延迟或超时前后在相同设备和场景实测，记录耗时并留出余量。

## 数据与操作边界

- 公共任务和资源来自 `assets/interface.json`、`assets/resource/`，随包代码与模板在 `agent/`。根目录 `interface.json`、`resource/` 可能含用户修改。
- 保护 `recordings/`、`config/`、`appsettings.json`、`.local-migrations/` 和个人绑定。迁移先规划、校验、备份，再写入并支持回滚。个人数据、日志、缓存和预览产物留在本地。
- 实机连接与输入、替换日常客户端、推送及发布按用户授权范围执行。操作前核对目标，保留正在运行的用户任务。未知画面停止猜测性输入。
- 按改动选择验证。分别报告涉及的源码、测试、构建、安装、实机与远端结果，标明跳过项。文档改动检查引用和内容即可。

新增可复用的故障经验时，补到对应专题及回归测试。根文件保留通用规则和索引。
