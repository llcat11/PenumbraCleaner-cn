using System;
using System.Linq;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Utility.Raii;
using Dalamud.Interface.Windowing;
using ThoseDamnMods.Models;
using ThoseDamnMods.Services;
using ThoseDamnMods.Services.Analysis;
using ThoseDamnMods.Services.Penumbra;

namespace ThoseDamnMods.Windows;

/// <summary>Settings: paths, how hard a scan works, and what the probe established.</summary>
public sealed class ConfigWindow : Window
{
    private readonly PenumbraPaths paths;
    private readonly AnalysisEngine engine;
    private readonly Services.Llm.Tagger tagger;
    private readonly Services.Llm.TagStore tags;
    private readonly Services.Llm.LlmClient llm;

    /// <summary>The result of the last "test it" press, which runs off the draw thread.</summary>
    private System.Threading.Tasks.Task<(bool Ok, string Why)>? testing;
    private string testResult = "";
    private bool testOk;

    private string protecting = "";
    private string guarding = "";

    public ConfigWindow(
        PenumbraPaths paths,
        AnalysisEngine engine,
        Services.Llm.Tagger tagger,
        Services.Llm.TagStore tags,
        Services.Llm.LlmClient llm)
        : base("Those Damn Mods - 设置###TdmdConfig")
    {
        this.paths = paths;
        this.engine = engine;
        this.tagger = tagger;
        this.tags = tags;
        this.llm = llm;

        SizeConstraints = new WindowSizeConstraints
        {
            MinimumSize = new Vector2(480, 320),
            MaximumSize = new Vector2(1200, 1600),
        };
    }

    public override void Draw()
    {
        var config = Plugin.Config;

        UiHelpers.SectionHeader("行为");

        var dryRun = config.DryRun;

        if (ImGui.Checkbox("演练模式", ref dryRun))
        {
            config.DryRun = dryRun;
            config.Save();
        }

        UiHelpers.HelpMarker("完整走一遍流程并给出报告，但不会向 Penumbra 发送任何改动。默认开启。");

        var chat = config.ReportToChat;

        if (ImGui.Checkbox("扫描完成后在聊天窗口输出一行", ref chat))
        {
            config.ReportToChat = chat;
            config.Save();
        }

        var inherited = config.InheritedCountsAsEnabled;

        if (ImGui.Checkbox("通过继承启用的模组视为已使用", ref inherited))
        {
            config.InheritedCountsAsEnabled = inherited;
            config.Save();
        }

        UiHelpers.HelpMarker("默认开启，因为继承也是真实使用：在基础收藏集中启用、且你的角色收藏集继承自它的模组，"
                           + "同样处于使用状态。关闭后只统计直接启用的模组。"
                           + "无论开关如何，判断都由 Penumbra 自己完成 —— 读取收藏集时会把该设置传给它，"
                           + "因此下次扫描才会生效。");

        UiHelpers.SectionHeader("扫描");

        var budget = config.FrameBudgetMs;

        if (ImGui.SliderFloat("每帧耗时（毫秒）", ref budget, 0.5f, 8f, "%.1f ms"))
        {
            config.FrameBudgetMs = budget;
            config.MarkDirty();
        }

        UiHelpers.HelpMarker("每帧允许扫描向 Penumbra 提问的时间。60 帧下每帧约 16 毫秒，所以 2 毫秒几乎无感。"
                           + "调高会更快完成，但会消耗帧率。");

        var parallel = config.MaxParallelism;

        if (ImGui.SliderInt("同时读取的文件数", ref parallel, 1, 16))
        {
            config.MaxParallelism = parallel;
            config.MarkDirty();
        }

        UiHelpers.HelpMarker("默认值 4 是刻意选择的。读取是在游戏渲染时进行的，用满所有核心会因内存带宽拖慢帧率，"
                           + "而 4 个读取线程已经足以让高速磁盘保持忙碌。");

        DrawCache();
        DrawDuplicates();
        DrawCleanup();
        DrawTagging();
        DrawAppearance();

        UiHelpers.SectionHeader("Penumbra 的位置");

        var configDir = paths.ConfigDir;

        if (configDir is null)
        {
            UiHelpers.TextColoured(UiHelpers.Bad, "找不到 Penumbra 的配置文件夹。");

            ImGui.TextUnformatted("已查找以下位置：");

            foreach (var candidate in paths.Candidates())
                UiHelpers.TextColoured(UiHelpers.Muted, "    " + candidate);
        }
        else
        {
            UiHelpers.TextColoured(UiHelpers.Good, configDir);
        }

        var over = config.PenumbraConfigDirOverride;

        ImGui.SetNextItemWidth(420);

        if (ImGui.InputTextWithHint("###override", "如果上面的文件夹不对，可在此覆盖", ref over, 512))
        {
            config.PenumbraConfigDirOverride = over;
            config.MarkDirty();
        }

        UiHelpers.HelpMarker("仅在非常规安装时需要。必须是包含 config/penumbra.json 的文件夹。");

        var modRoot = paths.ModDirectoryFromConfig();

        ImGui.TextUnformatted("模组目录：");
        ImGui.SameLine();
        UiHelpers.Cell(modRoot);

        UiHelpers.SectionHeader("探测已确认的行为");

        var settle = config.SettleApiAutomatically;

        if (ImGui.Checkbox("扫描后自动确认这些行为", ref settle))
        {
            config.SettleApiAutomatically = settle;
            config.Save();
        }

        UiHelpers.HelpMarker(
            "以下都是 Penumbra 没有写进文档、也无法从源码中读出的行为。若交给插件自动确认，"
            + "它会在每次会话首次扫描后逐项检查。\n\n"
            + "其中一项检查会短暂改动一样东西：在一个没有分配、也没有被继承的收藏集里关闭某个模组，"
            + "读取变动结果，然后立刻恢复 —— 只有恢复成功并验证通过才会记录结论。其余检查都只读。\n\n"
            + "关闭此项后，插件会保持只读，直到你自己运行 \"/tdmods trysetmod\"，效果完全相同。");

        ImGui.Spacing();

        ImGui.TextUnformatted("TrySetMod 的标志表示：");
        ImGui.SameLine();

        if (config.TrySetModMeaning == Models.TrySetModMeaning.Unknown)
            UiHelpers.TextColoured(UiHelpers.Warn, "尚未确认");
        else
            UiHelpers.TextColoured(UiHelpers.Good, config.TrySetModMeaning.ToString());

        ImGui.TextUnformatted("SetModPath 参数顺序：");
        ImGui.SameLine();

        if (config.SetModPathArgOrderConfirmed)
            UiHelpers.TextColoured(UiHelpers.Good, "已确认");
        else
            UiHelpers.TextColoured(UiHelpers.Warn, "未确认");

        ImGui.TextUnformatted("Penumbra API：");
        ImGui.SameLine();

        UiHelpers.Cell(config.HasProbed
            ? $"v{config.ProbedApiBreaking}.{config.ProbedApiFeatures}"
            : null);

        ImGui.Spacing();
        UiHelpers.TextColoured(UiHelpers.Muted,
            "运行 \"/tdmods probe\" 来确认这些行为。"
            + "在前两项都确认之前，不会向 Penumbra 发送任何改动。");
    }

    // ------------------------------------------------------------------ the cache

    /// <summary>
    /// What the cache saved, and the one button that throws it away.
    /// </summary>
    //
    // Worth showing rather than hiding, because the hit count is the whole reason a rescan of a
    // hundred-and-forty-gigabyte library takes seconds. A miss is a mod whose meta.json or files
    // changed since last time, so a run of nothing but misses is itself informative.
    private void DrawCache()
    {
        var (hits, misses) = engine.CacheUse;

        UiHelpers.SectionHeader("扫描缓存");

        if (hits + misses == 0)
            UiHelpers.TextColoured(UiHelpers.Muted, "还没有缓存 —— 请先扫描。");
        else
            ImGui.TextUnformatted($"{hits} 个模组复用了上次扫描的缓存，{misses} 个重新读取。");

        UiHelpers.HelpMarker("每个模组都会记录其 meta.json 的大小和时间戳、文件数量、总大小以及最新文件。"
                           + "记录匹配时，该模组不会被解析，也不会计算哈希。"
                           + "清除缓存只会多出一次较慢的扫描，别无其他代价。");

        if (ImGui.Button("清除缓存"))
        {
            engine.ClearCache();
            Svc.Chat.Print("[TDMD] 扫描缓存已清除，下次扫描将是完整的冷扫描。");
        }
    }

    // ------------------------------------------------------------------ the optional local model

    /// <summary>
    /// The optional local-model tagging: where it lives, and the button that runs it.
    /// </summary>
    //
    // Entirely optional, off by default, and the only thing in this plugin that speaks to anything
    // over a network. Two facts are stated plainly in the UI rather than buried here, because both
    // would otherwise surprise someone:
    //
    //   - the tags are this plugin's own, not Penumbra's. Penumbra's V5 API has no call that writes
    //     a mod tag, a local tag or a note, which was checked against the installed
    //     Penumbra.Api.dll. Writing them would mean editing meta.json inside the mod directory or
    //     writing into Penumbra's database behind its back, and this plugin does neither.
    //
    //   - what is sent is a mod's name, author, description and a sample of the game paths it
    //     changes. That describes a library, so it goes to a loopback address and nowhere else
    //     unless the user lifts that limit themselves.
    private void DrawTagging()
    {
        var config = Plugin.Config;

        UiHelpers.SectionHeader("使用本地模型打标签（可选）");

        var enabled = config.LlmEnabled;

        if (ImGui.Checkbox("使用本地模型推荐标签", ref enabled))
        {
            config.LlmEnabled = enabled;
            config.MarkDirty();
        }

        UiHelpers.HelpMarker(
            "默认关闭，其他功能也不需要它。若本机运行着模型 —— Ollama、LM Studio、"
            + "llama.cpp 的服务器，或任何具有相同 HTTP 形式的服务 —— 插件会逐个模组遍历库，"
            + "根据名称、描述、类型以及它改动的游戏路径，为每个模组推荐若干标签。");

        if (!config.LlmEnabled)
        {
            if (tags.Count > 0)
                UiHelpers.TextColoured(UiHelpers.Muted,
                    $"已有 {tags.Count} 个模组带有之前运行产生的标签。它们仍会显示在“概览”中，"
                    + "关闭此功能不会丢弃任何东西。");

            return;
        }

        UiHelpers.TextColoured(UiHelpers.Muted,
            "这些标签属于本插件自己。Penumbra 的 API 没有写入标签或备注的调用，"
            + "因此标签保存在本插件自己的文件中，并显示在本插件自己的表格里 —— "
            + "它们不会出现在 Penumbra 中，也不会修改你模组文件夹里的任何内容。");

        ImGui.Spacing();

        var endpoint = config.LlmEndpoint;

        ImGui.SetNextItemWidth(360);

        if (ImGui.InputTextWithHint("接口地址###llmendpoint", "http://localhost:11434",
                ref endpoint, 400))
        {
            config.LlmEndpoint = endpoint;
            config.MarkDirty();
            testResult = "";
        }

        UiHelpers.HelpMarker(
            "只填主机和端口就够了 —— 插件会按下面选择的风格补全路径。"
            + "Ollama 通常是 http://localhost:11434，LM Studio 通常是 http://localhost:1234。"
            + "如果填写完整路径，则完全按原样使用。");

        var model = config.LlmModel;

        ImGui.SetNextItemWidth(360);

        if (ImGui.InputTextWithHint("模型###llmmodel", "qwen2.5:7b", ref model, 200))
        {
            config.LlmModel = model;
            config.MarkDirty();
            testResult = "";
        }

        UiHelpers.HelpMarker(
            "填写你的服务器识别该模型所用的名称。这个小任务用一个小型 instruct 模型就足够了："
            + "它只负责打标签，不需要写作能力。");

        var style = (int)config.LlmApiStyle;

        ImGui.SetNextItemWidth(360);

        if (ImGui.Combo("API 风格###llmstyle", ref style,
                ["Ollama（/api/chat）", "OpenAI 兼容（/v1/chat/completions）"], 2))
        {
            config.LlmApiStyle = (Services.Llm.LlmApiStyle)style;
            config.MarkDirty();
            testResult = "";
        }

        DrawRemoteToggle(config);
        DrawTestButton(config);
        DrawRunControls(config);
    }

    private void DrawRemoteToggle(Services.Configuration config)
    {
        var refusal = Services.Llm.LlmClient.Refuse(
            config.LlmEndpoint, config.LlmModel, config.LlmAllowRemote);

        var remote = config.LlmAllowRemote;

        if (ImGui.Checkbox("允许使用非本机接口", ref remote))
        {
            config.LlmAllowRemote = remote;
            config.MarkDirty();
            testResult = "";
        }

        UiHelpers.HelpMarker(
            "除非你确定需要，否则不要开启。打标签会发送每个模组的名称、作者、描述，"
            + "以及它改动的部分游戏路径 —— 这基本勾勒出了你的模组库，"
            + "包括其中你可能不希望发送给别人机器的内容。关闭此项时，只会使用 localhost、"
            + "127.0.0.1 和 ::1，其他地址一律拒绝并说明原因。");

        if (config.LlmAllowRemote)
            UiHelpers.TextColoured(UiHelpers.Warn,
                "模组名称和描述将被发送到上方填写的任何主机。");

        if (refusal.Length > 0)
            UiHelpers.TextColoured(UiHelpers.Bad, "暂不可用：" + refusal + "。");
    }

    private void DrawTestButton(Services.Configuration config)
    {
        // Collected here rather than awaited. The draw thread never blocks on a model that may
        // take a minute to answer, so the press starts a task and a later frame picks it up.
        if (testing is not null && testing.IsCompleted)
        {
            if (testing.IsCompletedSuccessfully)
            {
                (testOk, testResult) = testing.Result;
            }
            else
            {
                testOk = false;
                testResult = "测试抛出异常：" + (testing.Exception?.Message ?? "未知");
            }

            testing = null;
        }

        using (ImRaii.Disabled(testing is not null))
        {
            if (ImGui.Button(testing is null ? "测试" : "测试中…"))
            {
                testResult = "";

                testing = llm.TestAsync(
                    config.LlmEndpoint, config.LlmModel, config.LlmApiStyle,
                    config.LlmAllowRemote, System.Threading.CancellationToken.None);
            }
        }

        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("发送一条与你的模组库无关的短消息，"
                           + "仅用于验证接口地址和模型名称是否正确。");

        if (testResult.Length == 0) return;

        ImGui.SameLine();
        UiHelpers.TextColoured(testOk ? UiHelpers.Good : UiHelpers.Bad, testResult);
    }

    private void DrawRunControls(Services.Configuration config)
    {
        ImGui.Spacing();

        var snapshot = engine.Current;

        if (snapshot is null)
        {
            UiHelpers.TextColoured(UiHelpers.Muted,
                "请先扫描模组库 —— 在此之前没有可打标签的内容。");
            return;
        }

        if (tagger.IsRunning)
        {
            var fraction = tagger.Total > 0 ? (float)tagger.Done / tagger.Total : 0f;

            ImGui.ProgressBar(fraction, new Vector2(280, 0), $"{tagger.Done}/{tagger.Total}");

            ImGui.SameLine();

            if (ImGui.Button("停止###stoptagging")) tagger.Stop();

            if (tagger.Current.Length > 0)
                UiHelpers.TextColoured(UiHelpers.Muted, "正在询问 " + tagger.Current);

            UiHelpers.TextColoured(UiHelpers.Muted,
                "每次只处理一个模组，避免模型和游戏争抢 GPU。"
                + "可以随时停止，之后再继续；已完成的部分都会保存。");

            return;
        }

        ImGui.TextUnformatted($"{snapshot.Mods.Count} 个模组中有 {tags.Count} 个已有标签。");

        if (ImGui.Button("为还没有标签的模组打标签"))
            tagger.Start(snapshot.Mods, false);

        ImGui.SameLine();

        if (ImGui.Button("重新为全部模组打标签"))
            tagger.Start(snapshot.Mods, true);

        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("重新询问每个模组，包括已有标签的。更换模型后值得执行一次。");

        if (tags.Count > 0)
        {
            ImGui.SameLine();

            if (UiHelpers.DangerTextButton("丢弃所有标签", "删除本插件生成的全部标签"))
                tags.Clear();
        }

        if (tagger.LastResult.Length > 0)
            UiHelpers.TextColoured(
                tagger.LastWasTrouble ? UiHelpers.Warn : UiHelpers.Good, tagger.LastResult);
    }

    // ------------------------------------------------------------------ duplicates

    private void DrawDuplicates()
    {
        var config = Plugin.Config;

        UiHelpers.SectionHeader("重复模组");

        var find = config.FindDuplicates;

        if (ImGui.Checkbox("比较文件内容以找出完全相同的模组", ref find))
        {
            config.FindDuplicates = find;
            config.Save();
        }

        UiHelpers.HelpMarker("只有当两个模组已经替换完全相同的游戏路径、"
                           + "且文件大小也完全相同时，才会打开文件比较，所以没有重复项的模组库几乎零开销。"
                           + "如果在慢速或网络磁盘上，可以关闭此项：另外两种检测器完全不读文件内容，"
                           + "仍会正常工作。");

        var window = config.QuickHashWindowBytes / 1024;

        ImGui.SetNextItemWidth(220);

        if (ImGui.SliderInt("从两端各读取的字节数", ref window, 4, 1024, "%d KiB"))
        {
            config.QuickHashWindowBytes = window * 1024;
            config.MarkDirty();
        }

        UiHelpers.HelpMarker("完整读取之前的廉价判断：文件大小加上从两端各读取这么多内容。"
                           + "对大型贴图来说几乎总能一锤定音，而 64 KiB 只是一次磁盘读取。");
    }

    // ------------------------------------------------------------------ appearance

    /// <summary>
    /// The one colour the user gets to choose.
    /// </summary>
    //
    // Only the accent. Muted, warn, bad and good all carry meaning - a refusal drawn in the same
    // colour as a success is worse than no colour at all - so they are not offered.
    private static void DrawAppearance()
    {
        var config = Plugin.Config;

        UiHelpers.SectionHeader("外观");

        var accent = config.Accent;

        if (ImGui.ColorEdit4("标题颜色", ref accent, ImGuiColorEditFlags.NoInputs))
        {
            config.AccentColour = [accent.X, accent.Y, accent.Z, accent.W];
            config.MarkDirty();
        }

        ImGui.SameLine();

        if (ImGui.Button("恢复默认"))
        {
            config.AccentColour = Configuration.DefaultAccent;
            config.Save();
        }

        UiHelpers.HelpMarker("分区标题和分组名称的颜色。警告、拒绝和成功的颜色不可更改："
                           + "它们各自有明确含义，用成功的颜色显示拒绝，比完全不用颜色更糟。");
    }

    // ------------------------------------------------------------------ cleaning up

    /// <summary>Where the clean-up files things, and which mods it is never allowed to touch.</summary>
    private void DrawCleanup()
    {
        var config = Plugin.Config;

        UiHelpers.SectionHeader("清理");

        var unused = config.UnusedPrefix;

        ImGui.SetNextItemWidth(220);

        if (ImGui.InputText("未使用文件夹", ref unused, 64))
        {
            config.UnusedPrefix = unused;
            config.MarkDirty();
        }

        UiHelpers.HelpMarker("被清理的模组会归档到这个文件夹下，并保留它们原本的目录结构，"
                           + "所以恢复时只需要去掉这个前缀。修改名称不会移动已经归档的模组。");

        var multiple = config.InMultiplePrefix;

        ImGui.SetNextItemWidth(220);

        if (ImGui.InputText("共享文件夹", ref multiple, 64))
        {
            config.InMultiplePrefix = multiple;
            config.MarkDirty();
        }

        UiHelpers.HelpMarker("按收藏集整理时，被两个或更多收藏集同时启用的模组会放到这里。"
                           + "Penumbra 的目录树中一个模组只能有一个路径，所以它无法同时出现在两处。");

        var backups = config.BackupDirectory;

        ImGui.SetNextItemWidth(420);

        if (ImGui.InputTextWithHint("备份文件夹", "插件自己的配置文件夹", ref backups, 500))
        {
            config.BackupDirectory = backups.Trim();
            config.MarkDirty();
        }

        UiHelpers.HelpMarker(
            "删除任何内容之前，.pmp 文件的压缩包会先放到这里。每次删除生成一个压缩包，"
            + "以生成时刻命名，本插件永远不会清理其中的内容。"
            + "建议指向空间充足的位置：从这种规模的库中备份四十个模组就可能达到数 GB，"
            + "而默认位置在系统盘的 AppData 下。");

        ImGui.Spacing();

        var favourites = config.ProtectFavourites;

        if (ImGui.Checkbox("Penumbra 中的星标也视为永不触碰", ref favourites))
        {
            config.ProtectFavourites = favourites;
            config.MarkDirty();
        }

        UiHelpers.HelpMarker(
            "Penumbra 允许给模组加星标。开启后，带星标的模组永远不会出现在清理或删除建议中，"
            + "效果等同于在下面输入了它的文件夹名 —— 所以不必重复说明。"
            + "如果你用星标表示“稍后再看”而不是“这个很重要”，可以关闭此项。");

        ImGui.Spacing();
        ImGui.TextUnformatted($"永不触碰的模组（{config.ProtectedMods.Count}）：");

        UiHelpers.HelpMarker("清理和所有整理方案都不会碰的模组文件夹名，无论它们评分如何。"
                           + "这里指的是文件夹名，不是模组标题 —— Penumbra 用文件夹名识别模组，"
                           + "而且它不会随模组重命名而改变。");

        var remove = -1;

        for (var i = 0; i < config.ProtectedMods.Count; i++)
        {
            if (UiHelpers.IconButton(FontAwesomeIcon.Trash, $"unprotect{i}",
                    "不再保护此模组"))
                remove = i;

            ImGui.SameLine();
            UiHelpers.Cell(config.ProtectedMods[i]);
        }

        if (remove >= 0)
        {
            config.ProtectedMods.RemoveAt(remove);
            config.Save();
        }

        ImGui.SetNextItemWidth(320);
        ImGui.InputTextWithHint("###protect", "模组的文件夹名称", ref protecting, 256);

        ImGui.SameLine();

        using (ImRaii.Disabled(protecting.Trim().Length == 0))
        {
            if (ImGui.Button("保护"))
            {
                var name = protecting.Trim();

                if (!config.ProtectedMods.Contains(name, StringComparer.OrdinalIgnoreCase))
                {
                    config.ProtectedMods.Add(name);
                    config.Save();
                }

                protecting = "";
            }
        }

        DrawProtectedFolders();
    }

    /// <summary>
    /// Folders in Penumbra's tree that no scheme and no clean-up takes a mod out of.
    /// </summary>
    //
    // Heliosphere is here out of the box, and not as a courtesy. That folder is not the user's
    // filing: the Heliosphere plugin puts its own downloads there and finds them again by where
    // they are, so re-filing them by author would be this plugin rearranging another plugin's
    // shelves. Removing it from the list is allowed, because it is the user's library.
    private void DrawProtectedFolders()
    {
        var config = Plugin.Config;

        ImGui.Spacing();
        ImGui.TextUnformatted($"不受整理的文件夹（{config.ProtectedFolders.Count}）：");

        UiHelpers.HelpMarker(
            "Penumbra 目录树中，任何整理方案和清理都不会从中移动模组的文件夹，"
            + "连同其下所有内容。按完整文件夹名匹配，所以你自己名为“Heliosphere outfits”的文件夹仍可整理。"
            + "清理自己的文件夹始终受保护，无论是否列在这里，因此按作者整理不会悄悄撤销清理结果。");

        var remove = -1;

        for (var i = 0; i < config.ProtectedFolders.Count; i++)
        {
            if (UiHelpers.IconButton(FontAwesomeIcon.Trash, $"unguard{i}",
                    "不再忽略此文件夹"))
                remove = i;

            ImGui.SameLine();
            UiHelpers.Cell(config.ProtectedFolders[i]);
        }

        if (remove >= 0)
        {
            config.ProtectedFolders.RemoveAt(remove);
            config.Save();
        }

        ImGui.SetNextItemWidth(320);
        ImGui.InputTextWithHint("###guard", "Penumbra 目录树中的一个文件夹", ref guarding, 256);

        ImGui.SameLine();

        var folder = Normalise(guarding);

        using (ImRaii.Disabled(folder.Length == 0))
        {
            if (ImGui.Button("忽略"))
            {
                if (!config.ProtectedFolders.Contains(folder, StringComparer.OrdinalIgnoreCase))
                {
                    config.ProtectedFolders.Add(folder);
                    config.Save();
                }

                guarding = "";
            }
        }

        if (config.ProtectedFolders.Count == 0)
            UiHelpers.TextColoured(UiHelpers.Warn,
                "当前没有任何保护项。整理方案可能会移动其他插件依靠路径追踪的模组。");
    }

    /// <summary>A folder as Penumbra writes it: forward slashes, no leading or trailing one.</summary>
    //
    // Typed by hand, so a Windows-style "\Heliosphere\" is a likely thing to arrive. Stored in
    // Penumbra's own spelling instead, because that is what the segment matching compares against.
    private static string Normalise(string folder) =>
        folder.Replace('\\', '/').Trim().Trim('/');
}
