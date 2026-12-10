using System;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility.Raii;
using ThoseDamnMods.Models;
using ThoseDamnMods.Services.Analysis;
using ThoseDamnMods.Services.Glamourer;

namespace ThoseDamnMods.Windows.Tabs;

/// <summary>The first thing you see: what state the library is in, and what to do about it.</summary>
//
// This tab exists because the rest of the window did not answer the only question someone opening
// it actually has, which is "so what do I do now". Eight tabs of tables each answered a question
// you had to already know to ask. So the figures go at the top in plain words, and under them one
// card per thing worth doing, each saying what it found and taking you straight there.
//
// Nothing here computes anything of its own. Every number is read off the snapshot the scan already
// built, which is what keeps a tab drawn sixty times a second honest and cheap.
public sealed class HomeTab
{
    private readonly AnalysisEngine engine;
    private readonly QueueTab queue;
    private readonly DesignChecker designs;
    private readonly Action<Destination> go;

    public HomeTab(
        AnalysisEngine engine, QueueTab queue, DesignChecker designs, Action<Destination> go)
    {
        this.engine = engine;
        this.queue = queue;
        this.designs = designs;
        this.go = go;
    }

    public void Draw()
    {
        var snapshot = engine.Current;

        if (snapshot is null)
        {
            DrawFirstRun();
            return;
        }

        DrawFigures(snapshot);

        ImGui.Spacing();
        UiHelpers.SectionHeader("值得处理");

        var any = false;

        any |= DrawSpaceCard(snapshot);
        any |= DrawDuplicatesCard(snapshot);
        any |= DrawSpareFilesCard(snapshot);
        any |= DrawTidyCard(snapshot);
        any |= DrawOutfitsCard();
        any |= DrawProblemsCard(snapshot);

        if (!any)
            UiHelpers.TextColoured(UiHelpers.Good,
                "没有需要处理的项目。你的模组库状况良好。");

        ImGui.Spacing();
        UiHelpers.SectionHeader("其他功能");

        DrawLink(Destination.AllMods,
            "浏览所有模组",
            "整个模组库汇总成一张可排序的表格：作者、类型、大小、获取时间、"
            + "以及哪些收藏集在使用它。");

        DrawLink(Destination.SinceLastScan,
            "查看变动",
            "自上次扫描以来的变化：新增、移除、重命名、被启用或被关闭的模组。");
    }

    // ------------------------------------------------------------------ first run

    private void DrawFirstRun()
    {
        UiHelpers.Explainer(
            "本插件会读取你的 Penumbra 模组库，回答 Penumbra 自己的窗口无法回答的问题："
            + "哪些模组没有任何收藏集在用、哪些互为副本、空间都花在了哪里，"
            + "以及你的哪些 Glamourer 幻化设计实际显示效果会出问题。");

        ImGui.Spacing();

        if (ImGui.Button("扫描模组库", new Vector2(180, 0))) engine.Start(full: true);

        ImGui.SameLine();
        UiHelpers.TextColoured(UiHelpers.Muted,
            "会读取每个模组文件夹一次，不会改动任何内容。");

        ImGui.Spacing();
        UiHelpers.TextColoured(UiHelpers.Muted,
            "几百个模组的库首次扫描需要一两分钟，之后只需几秒。"
            + "扫描期间你可以继续游戏。");
    }

    // ------------------------------------------------------------------ the figures

    private static void DrawFigures(AnalysisSnapshot snapshot)
    {
        UiHelpers.Figure($"{snapshot.Mods.Count}", "个模组", Vector4.One);

        ImGui.SameLine(0, 40);
        UiHelpers.Figure(Format.Bytes(snapshot.TotalSizeOnDisk), "占用磁盘", Vector4.One);

        ImGui.SameLine(0, 40);

        var idle = snapshot.Usage.NotInService;

        UiHelpers.Figure($"{idle}", "未使用",
            idle == 0 ? UiHelpers.Good : UiHelpers.Warn);

        ImGui.SameLine(0, 40);
        UiHelpers.Figure($"{snapshot.Collections.Count}", "个收藏集", Vector4.One);

        ImGui.SameLine(0, 40);
        UiHelpers.Figure(Format.Ago(snapshot.TakenAt), "上次扫描", UiHelpers.Muted);
    }

    // ------------------------------------------------------------------ the cards

    private bool DrawSpaceCard(AnalysisSnapshot snapshot)
    {
        var sure = queue.SureCount();

        if (sure == 0) return false;

        return DrawCard(Destination.SafeToDelete,
            $"{sure} 个模组看起来可以安全清理",
            "没有任何收藏集在用的模组，且可以从来处重新获取，已按体积和确定程度排序，"
            + "最大、最确定的排在最前。一个按钮就能把整个列表搁置起来 —— "
            + "关闭并归档，但仍保留在磁盘上。永久删除是单独的第二步，并且会先做好备份。",
            UiHelpers.Warn);
    }

    private bool DrawDuplicatesCard(AnalysisSnapshot snapshot)
    {
        var groups = snapshot.Duplicates.GroupCount;

        if (groups == 0) return false;

        return DrawCard(Destination.Duplicates,
            $"{groups} 组模组看起来互为副本",
            "文件相同、同一个模组的两个版本，或一个模组完全被另一个覆盖。"
            + "每组都会给出应保留哪一个以及理由。",
            UiHelpers.Warn);
    }

    private bool DrawSpareFilesCard(AnalysisSnapshot snapshot)
    {
        var orphans = snapshot.Orphans;

        if (!orphans.Ran || orphans.ReclaimableBytes == 0) return false;

        return DrawCard(Destination.SpareFiles,
            $"{Format.Bytes(orphans.ReclaimableBytes)} 的文件没有任何模组实际使用",
            "模组文件夹里遗留的 Photoshop 文件、多余贴图和残留文件，"
            + "没有任何选项会加载它们。删除它们不会改变模组的任何外观。",
            UiHelpers.Muted);
    }

    private bool DrawTidyCard(AnalysisSnapshot snapshot)
    {
        var loose = 0;

        foreach (var mod in snapshot.Mods)
            if (mod.Ipc.FullDefault) loose++;

        if (loose < 20) return false;

        return DrawCard(Destination.SortIntoFolders,
            $"{loose} 个模组从未被归档到文件夹",
            "Penumbra 的模组列表可以按作者、类型、获取时间或使用的收藏集整理进文件夹。"
            + "你可以先查看完整的移动计划，一个按钮就能全部还原。",
            UiHelpers.Muted);
    }

    private bool DrawOutfitsCard()
    {
        // Read, never started. The Glamourer check is built when its own tab is opened, and a
        // home screen that kicked off two hundred file reads to draw a card would be the wrong
        // trade entirely.
        var troubled = designs.TroubledCount();

        if (troubled == 0) return false;

        return DrawCard(Destination.Outfits,
            $"{troubled} 个 Glamourer 幻化设计可能显示不正确",
            "每一个看起来都是在与实际穿着时生效的收藏集不同的收藏集下保存的。",
            UiHelpers.Warn);
    }

    private bool DrawProblemsCard(AnalysisSnapshot snapshot)
    {
        var count = snapshot.Problems.Count;

        if (count == 0) return false;

        return DrawCard(Destination.Problems,
            $"{count} 个模组无法正常读取",
            "通常是手动修改过或损坏的文件。它们会被排除在所有比较之外，"
            + "而不是被猜测处理，因此不会被误判为副本。",
            UiHelpers.Bad);
    }

    // ------------------------------------------------------------------ card drawing

    /// <summary>One card: a coloured headline, a sentence, and a button that goes there.</summary>
    private bool DrawCard(Destination where, string headline, string body, Vector4 colour)
    {
        using var id = ImRaii.PushId((int)where);

        UiHelpers.Icon(Dalamud.Interface.FontAwesomeIcon.Circle, colour);
        ImGui.SameLine();
        UiHelpers.TextColoured(colour, headline);

        ImGui.Indent(24);

        // An absolute x, not a width, and short of the right edge so the text clears the button.
        ImGui.PushTextWrapPos(ImGui.GetCursorPosX() + ImGui.GetContentRegionAvail().X - 140);
        UiHelpers.TextColoured(UiHelpers.Muted, body);
        ImGui.PopTextWrapPos();

        if (ImGui.Button("带我去")) go(where);

        ImGui.Unindent(24);
        ImGui.Spacing();

        return true;
    }

    /// <summary>A plainer row for the things that are not findings, just places to go.</summary>
    private void DrawLink(Destination where, string label, string body)
    {
        using var id = ImRaii.PushId("link" + (int)where);

        if (ImGui.Button(label, new Vector2(180, 0))) go(where);

        ImGui.SameLine();

        ImGui.PushTextWrapPos(0f);
        UiHelpers.TextColoured(UiHelpers.Muted, body);
        ImGui.PopTextWrapPos();

        ImGui.Spacing();
    }
}
