using System;
using System.Collections.Generic;
using Avalonia.Controls;
using MFAAvalonia.Views.UserControls;

namespace MFAAvalonia.Services;

public static class PageTourCatalog
{
    public static IReadOnlyList<(string Id, string Label)> Pages { get; } = new[]
    {
        ("task_page", "任务页介绍"), ("script_library", "脚本绑定与录制"), ("game_database", "游戏百科"),
        ("timeline_editor", "时间轴编辑"), ("version_transfer", "备份与升级")
    };

    public static IReadOnlyList<TutorialStep> Steps(string page, Func<string, Control?> find,
        Func<Action, Control>? beginBinding = null, Action? endBinding = null, Func<object?, bool>? ownsBindingInput = null)
    {
        TutorialStep Step(string id, string title, string text, TipPlacement placement = TipPlacement.Bottom) => new()
        {
            Id = id, Title = title, Description = text, FindTarget = () => find(id), PreferredPlacement = placement,
            BeginExercise = id == "binding" ? beginBinding : null, EndExercise = id == "binding" ? endBinding : null,
            OwnsExerciseInput = id == "binding" ? ownsBindingInput : null
        };

        return page switch
        {
            "task_page" => new[]
            {
                Step("welcome", "认识小助手", "先了解任务设置，再用示例练习**绑定脚本**，最后看看游戏百科。全程**无需打开游戏**，完成后助手会重启并载入个人配置。"),
                Step("game_management", "启动并连接游戏", "平时点**启动并连接盒子**打开游戏。如果同时开了多个盒子，请在窗口列表里选中**要操作的窗口**。", TipPlacement.Left),
                Step("live_view", "核对角色", "在**实时视图**里核对角色和当前画面。任务运行时请保持游戏窗口可见，**不要最小化**。", TipPlacement.Left),
                Step("task_list", "添加和设置任务", "点**＋**添加任务，勾选要执行的项目。点**任务名称**打开设置，先展开**使用说明**，看看要提前准备什么。", TipPlacement.Right),
                Step("rounds", "战败后怎么处理", "在**执行方式**设置刷取次数。开启**战败后在游戏内重试**，助手会先返回地图再进关，战败不计次。选**挂机模式**会自动开启重试，刷取和重试都不限次数。", TipPlacement.Left),
                Step("run_stop", "开始与停止", "确认勾选和设置后，点**开始任务**运行。想提前结束时，点同一位置的**停止任务**。"),
                Step("logs", "遇到问题怎么办", "先在日志中查看**停止原因**。需要反馈时，点**导出日志**，选择是否附带系统信息，再保存诊断包。", TipPlacement.Top)
            },
            "script_library" => new[]
            {
                Step("library", "脚本需要自备", "这里可以管理自己录制或导入的脚本。**MAA 不提供脚本**，这条教学示例**仅供演示**，不能刷关。", TipPlacement.Bottom),
                Step("binding", "练习绑定", "点**绑定任务**，勾选**教学任务左侧的方框**，再点**确定**。"),
                Step("bound", "绑定后怎么设置", "**本次练习不会保存**。刷主线时，把自己的脚本绑定到关卡，选**仅替换回放，保留流程**。\n回到任务页点关卡名称，在**战败处理**里开启重试，战败后会先返回地图再进关。也可在**执行方式**里选**挂机模式**，不限次数地刷取和重试。"),
                Step("record_window", "从关内开始录", "这里只作介绍，**无需实际录制**。保留主线流程时，助手会自动进关，**不用录制进关**。平时先在游戏里进入关卡，再选对**游戏窗口**，设好**开始前倒计时**。", TipPlacement.Top),
                Step("record_start", "要不要录下退关操作", "点**开始录制**，在倒计时结束前切回游戏。任务设置里的**录制内容是否包含返回地图**要和脚本一致。\n只录战斗选**否**，由助手退关。\n录到返回地图选**是**，由脚本退关。", TipPlacement.Left),
                Step("record_stop", "暂停、编辑与保存", "切出游戏会自动暂停。按 **F8** 暂停或继续，继续时有 3 秒切回游戏。点**停止并编辑**或按 **F9** 进入时间轴，按 **F10** 停止并保存。", TipPlacement.Top),
                Step("record_double_discard", "放弃录制与防误触", "点**放弃本次录制**会丢弃这次操作，**不保存草稿**。担心误点，可以勾选**双击放弃本次录制**，录制区的放弃按钮就需要双击。", TipPlacement.Top)
            },
            "game_database" => new[]
            {
                Step("database_search", "搜索游戏百科", "可以搜**名称、地点或技能**。用空格组合关键词，例如**魔音幽谷 五音**。结果太多时，再按分类和子类筛选。"),
                Step("database_results", "浏览条目", "未输入关键词时，优先显示**最近发布的图鉴**。点条目查看详情，用列表上方的箭头翻页。点配方里的**材料链接**可查看获取方式，再点返回箭头回到配方。", TipPlacement.Right),
                Step("database_details", "快速查阅详情", "点顶部的**技能、属性或来源**可以直接跳转。部分 Boss 还有**行为树**，展开分支就能查看出招条件和应对方法。点**概览**回到开头。", TipPlacement.Bottom)
            },
            "timeline_editor" => new[]
            {
                Step("timeline", "调整动作", "在**时间轴**上调整动作位置和时长。", TipPlacement.Top),
                Step("inspector", "修改参数", "选中动作，修改参数后点**应用**。", TipPlacement.Left),
                Step("save_undo", "保存更改", "修改后记得**保存**。另存为新脚本需**重新绑定**。")
            },
            "version_transfer" => new[]
            {
                Step("version", "手动升级", "升级请使用**完整客户端包**。"),
                Step("export_backup", "迁移数据", "换电脑前，先**导出个人备份**。"),
                Step("import_backup", "恢复数据", "核对**恢复预览**，确认后**重启**生效。")
            },
            _ => Array.Empty<TutorialStep>()
        };
    }
}
