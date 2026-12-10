using System;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility.Raii;
using Dalamud.Interface.Windowing;
using ThoseDamnMods.Models;
using ThoseDamnMods.Services;
using ThoseDamnMods.Services.Analysis;
using ThoseDamnMods.Services.Glamourer;
using ThoseDamnMods.Services.Organise;
using ThoseDamnMods.Services.Penumbra;
using ThoseDamnMods.Windows.Tabs;

namespace ThoseDamnMods.Windows;

/// <summary>The plugin's window: what state things are in, then somewhere to go.</summary>
//
// Seven tabs, led by one that says what to do. The eight it replaced were each named after the
// thing it computed - Unused, Leftovers, Changes - which only reads as a menu if you already know
// what the plugin does. The four that were all about reclaiming space are now one tab with those
// four as views inside it, because choosing between them is a second question, not the first one.
public sealed class MainWindow : Window
{
    private enum Tab
    {
        Home,
        AllMods,
        Space,
        Organise,
        Outfits,
        Changes,
        Problems,
    }

    private readonly AnalysisEngine engine;
    private readonly PenumbraIpc penumbra;
    private readonly HomeTab home;
    private readonly OverviewTab overview;
    private readonly SpaceTab space;
    private readonly UnusedTab unused;
    private readonly QueueTab queue;
    private readonly LeftoversTab leftovers;
    private readonly OrganiseTab organise;
    private readonly DesignsTab designs;
    private readonly ChangesTab changes;
    private readonly ProblemsTab problems;
    private readonly DesignChecker checker;

    private Tab? pendingTab;

    public MainWindow(
        AnalysisEngine engine,
        PenumbraIpc penumbra,
        Organiser organiser,
        Cleaner cleaner,
        Restorer restorer,
        FileSweeper sweeper,
        Services.Llm.TagStore tags,
        DesignChecker checker)
        : base("Those Damn Mods###TdmdMain")
    {
        this.engine = engine;
        this.penumbra = penumbra;
        this.checker = checker;

        overview = new OverviewTab(engine, penumbra, tags);
        unused = new UnusedTab(engine, penumbra, cleaner, restorer);

        // The queue ranks what to clear out; the Not-in-use tab is what acts. Wiring one to the
        // other is what makes the ranked list usable rather than advisory.
        queue = new QueueTab(engine, penumbra, directories =>
        {
            unused.Tick(directories);
            Go(Destination.NotInUse);
        });
        leftovers = new LeftoversTab(engine, penumbra, sweeper);
        organise = new OrganiseTab(engine, organiser);
        designs = new DesignsTab(engine, checker);
        changes = new ChangesTab(engine, penumbra);
        problems = new ProblemsTab(engine);

        space = new SpaceTab(
            engine, queue, unused, new DuplicatesTab(engine, penumbra), leftovers);

        home = new HomeTab(engine, queue, checker, Go);

        SizeConstraints = new WindowSizeConstraints
        {
            MinimumSize = new Vector2(760, 440),
            MaximumSize = new Vector2(4000, 3000),
        };

        Size = new Vector2(1060, 660);
        SizeCondition = ImGuiCond.FirstUseEver;
    }

    // ------------------------------------------------------------------ going places

    /// <summary>Opens the window at one particular thing. The only way anything navigates.</summary>
    public void Go(Destination where)
    {
        IsOpen = true;

        if (SpaceTab.Holds(where))
        {
            pendingTab = Tab.Space;
            space.Request(where);
            return;
        }

        pendingTab = where switch
        {
            Destination.AllMods => Tab.AllMods,
            Destination.SortIntoFolders => Tab.Organise,
            Destination.Outfits => Tab.Outfits,
            Destination.SinceLastScan => Tab.Changes,
            Destination.Problems => Tab.Problems,
            _ => Tab.Home,
        };
    }

    /// <summary>
    /// Tells the tabs their held state is out of date, after something was applied.
    /// </summary>
    //
    // The Organise tab re-reads the snapshot list; the others forget their ticks, because the mods
    // they referred to have just moved and leaving the boxes ticked would invite a second action on
    // a library that is no longer the one the ticks were made against.
    public void Invalidate()
    {
        organise.Invalidate();
        unused.Invalidate();
        leftovers.Invalidate();
        queue.Invalidate();
        checker.Invalidate();
    }

    // ------------------------------------------------------------------ drawing

    public override void Draw()
    {
        DrawHeader();

        using var tabs = ImRaii.TabBar("###TdmdTabs");
        if (!tabs) return;

        DrawTab(Tab.Home, "从这里开始", home.Draw);
        DrawTab(Tab.AllMods, "全部模组", overview.Draw);
        DrawTab(Tab.Space, SpaceLabel(), space.Draw);
        DrawTab(Tab.Organise, "整理进文件夹", organise.Draw);
        DrawTab(Tab.Outfits, OutfitsLabel(), designs.Draw);
        DrawTab(Tab.Changes, ChangesLabel(), changes.Draw);
        DrawTab(Tab.Problems, ProblemsLabel(), problems.Draw);
    }

    private string SpaceLabel()
    {
        var bytes = engine.Current?.Usage.ReclaimableBytes ?? 0;

        return bytes == 0 ? "释放空间" : $"释放空间 ({Format.Bytes(bytes)})";
    }

    private string OutfitsLabel()
    {
        var troubled = checker.TroubledCount();

        return troubled == 0 ? "幻化设计" : $"幻化设计 ({troubled})";
    }

    private string ChangesLabel()
    {
        var diff = engine.Current?.Changes;

        // Unusable covers both "no earlier scan yet" and a ledger that cannot be compared, and
        // neither is worth a count in a tab label.
        if (diff is null || !diff.Usable || diff.Rows.Count == 0) return "扫描变动";

        return $"扫描变动 ({diff.Rows.Count})";
    }

    private string ProblemsLabel()
    {
        var count = engine.Current?.Problems.Count ?? 0;

        return count == 0 ? "问题" : $"问题 ({count})";
    }

    /// <summary>
    /// Draws one tab, honouring a pending request to focus it.
    ///
    /// The deferred flag is what lets a command select a tab: ImGui only accepts SetSelected while
    /// the tab item is being submitted, so the request has to survive until the next draw.
    /// </summary>
    private void DrawTab(Tab tab, string label, Action body)
    {
        var flags = pendingTab == tab ? ImGuiTabItemFlags.SetSelected : ImGuiTabItemFlags.None;

        using var item = ImRaii.TabItem($"{label}###tab{tab}", flags);

        if (pendingTab == tab) pendingTab = null;

        if (!item) return;

        using var child = ImRaii.Child($"###body{tab}", Vector2.Zero, false);

        if (child) body();
    }

    // ------------------------------------------------------------------ header

    private void DrawHeader()
    {
        var state = penumbra.State;

        if (state != PenumbraState.Ready)
        {
            UiHelpers.TextColoured(UiHelpers.Bad, penumbra.StateDescription);

            if (state == PenumbraState.LoadedButDisabled)
                UiHelpers.TextColoured(UiHelpers.Muted,
                    "这里的一切仍然能正确读取；只有收藏集设置看起来是空的。");

            ImGui.Separator();
            return;
        }

        var snapshot = engine.Current;
        var progress = engine.Progress;

        if (engine.IsRunning) DrawRunning(progress);
        else DrawIdle(snapshot);

        if (engine.Stale)
            UiHelpers.TextColoured(UiHelpers.Warn,
                "Penumbra 的模组文件夹变了。请重新扫描后再相信下面的任何内容。");

        if (progress.Stage == AnalysisStage.Failed && progress.Label.Length > 0)
            UiHelpers.TextColoured(UiHelpers.Bad, "上次扫描失败：" + progress.Label);

        if (!Plugin.Config.ProbeSatisfied) DrawBlocked();

        ImGui.Separator();
    }

    /// <summary>Says plainly that nothing will be changed yet, and what would unblock it.</summary>
    //
    // Worded as a limit on the plugin rather than as a fact about Penumbra's API. The old wording
    // said two API details were unconfirmed, which is true and told the reader nothing about what
    // they could or could not do.
    private static void DrawBlocked()
    {
        var auto = Plugin.Config.SettleApiAutomatically;

        UiHelpers.TextColoured(UiHelpers.Warn, auto
            ? "在首次扫描完成前是只读的，扫描结束后会自动确认这一点。"
            : "只读模式：本插件不会打开或关闭任何东西。");

        UiHelpers.HelpMarker(
            "Penumbra 没有说明它的某个调用表示的是“启用”还是“继承”，"
            + "如果理解反了，关闭一个模组反而会让它保持开启。"
            + "所以在与实际运行的游戏核对之前，什么都不会发送。\n\n"
            + (auto
                ? "扫描结束后会自动核对：在一个没有任何收藏集引用的收藏集里，"
                + "把一个模组关闭一瞬间再立刻恢复原状，除非恢复成功否则不会记录任何结果。"
                + "如果没有可用的闲置收藏集，这里会说明并保持只读。"
                : "自动核对在设置里被关掉了，所以会一直保持这种状态。"
                + "可以手动运行一次 \"/tdmods trysetmod\"。")
            + "\n\n在此期间，这里的其他功能都能正常使用。");
    }

    private void DrawRunning(AnalysisProgress progress)
    {
        if (ImGui.Button("停止")) engine.Cancel();

        ImGui.SameLine();

        var label = progress.Total > 0
            ? $"{progress.Label}  {progress.Done}/{progress.Total}"
            : progress.Label;

        ImGui.ProgressBar(progress.Fraction, new Vector2(260, 0), label);

        ImGui.SameLine();
        UiHelpers.TextColoured(UiHelpers.Muted, Stage(progress.Stage));
    }

    /// <summary>The scan stages in words rather than in the names the code uses.</summary>
    private static string Stage(AnalysisStage stage) => stage switch
    {
        AnalysisStage.AskingPenumbra => "正在询问 Penumbra",
        AnalysisStage.ReadingDisk => "正在读取模组文件夹",
        AnalysisStage.Hashing => "正在比对文件",
        AnalysisStage.Sweeping => "正在查找多余文件",
        AnalysisStage.ReadingLocalData => "正在读取 Penumbra 的记录",
        AnalysisStage.Working => "正在计算",
        AnalysisStage.Failed => "失败",
        AnalysisStage.Cancelled => "已停止",
        AnalysisStage.Done => "完成",
        _ => "",
    };

    private void DrawIdle(AnalysisSnapshot? snapshot)
    {
        // A scan the user asks for is a scan: Penumbra re-asked, every meta.json re-read, every
        // digest recomputed. The cache exists for the rescan that follows an apply, not to make a
        // deliberate press of this button quietly cheap.
        if (ImGui.Button(snapshot is null ? "扫描模组库" : "重新扫描")) engine.Start(full: true);

        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("从头重新读取所有内容，不复用任何缓存。");

        ImGui.SameLine();

        if (snapshot is null)
        {
            UiHelpers.TextColoured(UiHelpers.Muted, "还没有扫描过。");
            return;
        }

        ImGui.TextUnformatted(
            $"{snapshot.Mods.Count} 个模组  ·  {Format.Bytes(snapshot.TotalSizeOnDisk)}  "
            + $"·  {snapshot.Collections.Count} 个收藏集  ·  扫描于 {Format.Ago(snapshot.TakenAt)}"
            + (snapshot.Took > TimeSpan.Zero ? $"，用时 {snapshot.Took.TotalSeconds:0.0} 秒" : ""));

        // The failure this plugin must never present as a result: Penumbra not answering about a
        // collection means every mod in it reads as switched off, and a mod switched off
        // everywhere is what the clean-up offers to put aside.
        if (snapshot.CollectionsRefused > 0)
        {
            UiHelpers.TextColoured(UiHelpers.Bad,
                $"{snapshot.Collections.Count} 个收藏集里有 {snapshot.CollectionsRefused} 个 "
                + "没有说明里面启用了什么。其中的模组在这里会被当成未使用，但可能并非如此。"
                + "日志里记录了 Penumbra 返回的原始答复。");

            UiHelpers.HelpMarker("那些收藏集下方的任何内容都不可信，在问题解决前不应使用清理功能。");
        }

        if (!snapshot.HasImportDates)
        {
            ImGui.SameLine();
            UiHelpers.TextColoured(UiHelpers.Muted, "·  无导入日期");
            UiHelpers.HelpMarker("导入日期保存在 Penumbra 自己的数据库里。"
                               + $"尚未读取：{snapshot.ImportDateNote}。");
        }

        ImGui.SameLine();
        UiHelpers.RightAlign(90);

        var dry = Plugin.Config.DryRun;

        using (ImRaii.PushColor(ImGuiCol.Text, dry ? UiHelpers.Good : UiHelpers.Warn))
        {
            if (ImGui.Checkbox("试运行", ref dry))
            {
                Plugin.Config.DryRun = dry;
                Plugin.Config.Save();
            }
        }

        if (ImGui.IsItemHovered())
            ImGui.SetTooltip(dry
                ? "不会向 Penumbra 发送任何内容，只报告结果。"
                : "改动会真正发送给 Penumbra。");
    }
}
