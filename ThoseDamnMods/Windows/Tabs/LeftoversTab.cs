using System;
using System.Collections.Generic;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Utility.Raii;
using ThoseDamnMods.Models;
using ThoseDamnMods.Services.Analysis;
using ThoseDamnMods.Services.Organise;
using ThoseDamnMods.Services.Penumbra;

namespace ThoseDamnMods.Windows.Tabs;

/// <summary>Files sitting inside mod folders that no option refers to.</summary>
//
// The gap this tab exists to show: every other size in the plugin is the total of the files a mod's
// options point at, because that is what the library reader walks. A mod folder can hold the
// author's layered .psd beside the .tex it was flattened into, the original download .zip, and
// textures some option used to use and no longer does - and none of it shows up anywhere else.
//
// Two of the four kinds are offered for clearing out and two never are. Penumbra's own .bak files
// are the only surviving copy of a mod as it was before a format change, and the preview image is
// what the mod looks like in Penumbra's list.
public sealed class LeftoversTab
{
    private readonly AnalysisEngine engine;
    private readonly PenumbraIpc penumbra;
    private readonly FileSweeper sweeper;

    private string filter = "";
    private bool includeSource = true;
    private bool includeUnreferenced;
    private string typedCount = "";

    /// <summary>The mods ticked for clearing out, by folder name.</summary>
    private readonly HashSet<string> chosen = new(StringComparer.OrdinalIgnoreCase);

    public LeftoversTab(AnalysisEngine engine, PenumbraIpc penumbra, FileSweeper sweeper)
    {
        this.engine = engine;
        this.penumbra = penumbra;
        this.sweeper = sweeper;
    }

    public void Invalidate()
    {
        chosen.Clear();
        typedCount = "";
    }

    public void Draw()
    {
        var snapshot = engine.Current;

        if (snapshot is null)
        {
            ImGui.Spacing();
            UiHelpers.TextColoured(UiHelpers.Muted,
                "请先点击上方的“扫描模组库”。");
            return;
        }

        UiHelpers.Explainer(
            "模组文件夹里没有任何选项会加载的文件：源素材、多余贴图、残留文件。"
            + "删除它们不会改变任何模组的外观，因为从未有东西加载过它们。");

        var report = snapshot.Orphans;

        if (!report.Ran)
        {
            ImGui.Spacing();
            UiHelpers.TextColoured(UiHelpers.Muted,
                "扫描没有运行 —— " + report.Note + "。");

            UiHelpers.TextColoured(UiHelpers.Muted,
                "请在设置里重新开启“查找没有被引用的文件”并再次扫描。"
                + "不遍历文件夹就无法判断是否有残留文件，而仅仅因为没检查就报告“未发现”会更糟。");

            return;
        }

        DrawSummary(snapshot, report);
        DrawControls(report);
        DrawTable(report);
        DrawSweep(snapshot, report);
    }

    // ------------------------------------------------------------------ summary

    private static void DrawSummary(AnalysisSnapshot snapshot, OrphanReport report)
    {
        ImGui.Spacing();

        var spare = report.FolderBytes - report.ReferencedBytes;

        ImGui.TextUnformatted(
            $"模组文件夹共 {Format.Bytes(report.FolderBytes)}，"
            + $"分布在 {report.FolderFiles:N0} 个文件中。");

        UiHelpers.TextColoured(UiHelpers.Muted,
            $"其中 {Format.Bytes(report.ReferencedBytes)} 是模组选项实际引用的文件 —— "
            + "也就是本插件其他页面显示的数值。");

        if (spare <= 0)
        {
            UiHelpers.TextColoured(UiHelpers.Good,
                "每个文件夹里的每个文件都被引用了。没有需要清理的内容。");
            return;
        }

        UiHelpers.TextColoured(UiHelpers.Warn,
            $"另有 {Format.Bytes(spare)} 没有被任何东西引用，"
            + $"分布在 {snapshot.Mods.Count} 个模组中的 {report.ModsWithOrphans} 个里。");

        UiHelpers.TextColoured(UiHelpers.Muted,
            $"其中 {Format.Bytes(report.ReclaimableBytes)}、共 {report.ReclaimableCount:N0} 个文件"
            + "可以安全清除 —— 其余是 Penumbra 自己的备份和预览图，不会动它们。");
    }

    private void DrawControls(OrphanReport report)
    {
        ImGui.Spacing();
        ImGui.SetNextItemWidth(220);
        ImGui.InputTextWithHint("###leftoverfilter", "模组或文件名", ref filter, 128);

        ImGui.SameLine();

        if (ImGui.SmallButton("全选###allleftovers"))
            foreach (var mod in report.Mods)
                if (Eligible(mod) > 0) chosen.Add(mod.Directory);

        ImGui.SameLine();

        if (ImGui.SmallButton("全不选###noleftovers")) chosen.Clear();

        ImGui.SameLine();
        UiHelpers.TextColoured(UiHelpers.Muted,
            $"已勾选 {chosen.Count} 个模组，{Format.Bytes(ChosenBytes(report))}");

        ImGui.Spacing();

        if (ImGui.Checkbox("游戏无法加载的文件", ref includeSource)) typedCount = "";

        UiHelpers.HelpMarker(
            "作者留下的工作文件：.psd、.blend、散落的 .png、原始下载的 .zip、说明文件。"
            + "游戏只读取 .tex 和 .mdl，从不读取这些，因此从未被加载过。"
            + "空间通常都花在这里。");

        ImGui.SameLine();

        if (ImGui.Checkbox("没有任何东西指向的游戏资源", ref includeUnreferenced))
            typedCount = "";

        UiHelpers.HelpMarker(
            "格式正确、但该模组的任何选项都没有引用的贴图和模型 —— 通常是旧版本遗留的。"
            + "默认关闭：手动修改过 meta.json 的模组可能以本插件无法跟踪的方式引用文件，"
            + "而这类文件正是会受影响的部分。");
    }

    // ------------------------------------------------------------------ the rows

    private void DrawTable(OrphanReport report)
    {
        ImGui.Spacing();

        using var child = ImRaii.Child("###leftoverlist", new Vector2(0, -170), true);
        if (!child) return;

        foreach (var mod in report.Mods)
        {
            if (!Shown(mod)) continue;

            var eligible = Eligible(mod);
            var ticked = chosen.Contains(mod.Directory);

            using (ImRaii.Disabled(eligible == 0))
            {
                if (ImGui.Checkbox($"###tick{mod.Directory}", ref ticked))
                {
                    if (ticked) chosen.Add(mod.Directory);
                    else chosen.Remove(mod.Directory);
                }
            }

            ImGui.SameLine();

            var header = $"{mod.Name} — {Format.Bytes(EligibleBytes(mod))} / "
                       + $"{Format.Bytes(mod.FolderBytes)}###node{mod.Directory}";

            using var node = ImRaii.TreeNode(header, ImGuiTreeNodeFlags.SpanAvailWidth);

            if (ImGui.IsItemClicked(ImGuiMouseButton.Right))
                penumbra.OpenModInPenumbra(mod.Directory);

            if (mod.Problem.Length > 0)
            {
                ImGui.SameLine();
                UiHelpers.TextColoured(UiHelpers.Warn, " — " + mod.Problem);
            }

            if (!node) continue;

            DrawFiles(mod);
        }
    }

    private void DrawFiles(ModOrphans mod)
    {
        const ImGuiTableFlags flags =
            ImGuiTableFlags.Borders | ImGuiTableFlags.RowBg | ImGuiTableFlags.SizingStretchProp;

        using var table = ImRaii.Table($"###files{mod.Directory}", 3, flags);
        if (!table) return;

        ImGui.TableSetupColumn("文件", ImGuiTableColumnFlags.WidthStretch, 3f);
        ImGui.TableSetupColumn("类型", ImGuiTableColumnFlags.WidthStretch, 1.1f);
        ImGui.TableSetupColumn("大小", ImGuiTableColumnFlags.WidthStretch, 0.7f);

        var shown = 0;

        foreach (var file in mod.Files)
        {
            // A mod with a thousand leftover files would make this table the whole window. The
            // total above the node is the honest number; this is a sample of what is in it.
            if (shown++ >= 60)
            {
                ImGui.TableNextRow();
                ImGui.TableNextColumn();
                UiHelpers.TextColoured(UiHelpers.Muted,
                    $"……还有 {mod.Files.Count - 60} 个");
                break;
            }

            ImGui.TableNextRow();
            ImGui.TableNextColumn();

            var keeps = file.Kind is OrphanKind.PenumbraBackup or OrphanKind.Preview;

            if (keeps) UiHelpers.TextColoured(UiHelpers.Muted, file.Relative);
            else UiHelpers.Cell(file.Relative);

            ImGui.TableNextColumn();

            UiHelpers.TextColoured(
                keeps ? UiHelpers.Good : UiHelpers.Warn, OrphanRules.Label(file.Kind));

            if (ImGui.IsItemHovered()) ImGui.SetTooltip(OrphanRules.Why(file.Kind));

            ImGui.TableNextColumn();
            UiHelpers.SizeCell(file.Bytes);
        }
    }

    // ------------------------------------------------------------------ clearing out

    private void DrawSweep(AnalysisSnapshot snapshot, OrphanReport report)
    {
        ImGui.Separator();

        if (sweeper.IsSweeping)
        {
            var fraction = sweeper.Total > 0 ? (float)sweeper.Done / sweeper.Total : 0f;

            ImGui.ProgressBar(fraction, new Vector2(280, 0), $"{sweeper.Done}/{sweeper.Total}");
            ImGui.SameLine();

            if (ImGui.Button("停止###stopsweep")) sweeper.Cancel();

            return;
        }

        if (sweeper.LastResult.Length > 0)
            UiHelpers.TextColoured(
                sweeper.LastWasTrouble ? UiHelpers.Warn : UiHelpers.Good, sweeper.LastResult);

        if (!includeSource && !includeUnreferenced)
        {
            UiHelpers.TextColoured(UiHelpers.Muted,
                "上面两种类型都没有勾选，因此没有可清理的内容。");
            return;
        }

        var picked = Picked(report);

        if (picked.Count == 0)
        {
            UiHelpers.TextColoured(UiHelpers.Muted,
                "请在上方勾选一个模组以清理其残留文件。");
            return;
        }

        var bytes = ChosenBytes(report);
        var files = ChosenFiles(report);

        UiHelpers.TextColoured(UiHelpers.Warn,
            $"{picked.Count} 个模组中共 {files:N0} 个文件，{Format.Bytes(bytes)}。");

        // This is the first thing in the plugin that writes inside Penumbra's mod directory, so it
        // says so, in those words, rather than describing it as tidying up.
        UiHelpers.TextColoured(UiHelpers.Muted,
            "这会从 Penumbra 的模组文件夹内部删除文件 —— 本插件中唯一会这样做的地方。"
            + "与删除操作一样，会先把每个模组打包成 .pmp，因此在删除任何一个文件之前，"
            + "当前整个文件夹都会进入一个 zip 备份。之后会请求 Penumbra 重新读取每个模组。");

        UiHelpers.TextColoured(UiHelpers.Muted, "    zip 位于 " + FileSweeper.BackupFolder());

        var needsTyping = picked.Count > 5;
        var typed = !needsTyping
                    || (int.TryParse(typedCount, out var number) && number == picked.Count);

        if (needsTyping)
        {
            ImGui.SetNextItemWidth(80);
            ImGui.InputTextWithHint("###sweepcount", picked.Count.ToString(), ref typedCount, 8);

            ImGui.SameLine();
            UiHelpers.TextColoured(typed ? UiHelpers.Good : UiHelpers.Muted,
                typed
                    ? "—— 数字正确，按钮已可用。"
                    : $"—— 请输入 {picked.Count} 以确认要处理全部模组。");
        }

        using (ImRaii.Disabled(!typed || penumbra.State != PenumbraState.Ready))
        {
            if (UiHelpers.DangerTextButton(
                    $"从 {picked.Count} 个模组中清除 {files:N0} 个文件",
                    $"从 {picked.Count} 个模组文件夹内删除 {files:N0} 个文件，"
                    + Format.Bytes(bytes)))
            {
                sweeper.Start(picked, snapshot.Mods, snapshot.ModRoot, Kinds());
                typedCount = "";
            }
        }

        if (Plugin.Config.DryRun)
        {
            ImGui.SameLine();
            UiHelpers.TextColoured(UiHelpers.Warn,
                "试运行已开启，因此只会报告，不会删除");
        }
    }

    // ------------------------------------------------------------------ what is ticked

    private HashSet<OrphanKind> Kinds()
    {
        var kinds = new HashSet<OrphanKind>();

        if (includeSource) kinds.Add(OrphanKind.SourceMaterial);
        if (includeUnreferenced) kinds.Add(OrphanKind.Unreferenced);

        return kinds;
    }

    private List<ModOrphans> Picked(OrphanReport report)
    {
        var picked = new List<ModOrphans>();

        foreach (var mod in report.Mods)
            if (chosen.Contains(mod.Directory) && Eligible(mod) > 0) picked.Add(mod);

        return picked;
    }

    /// <summary>How many of a mod's files the two ticks above would actually remove.</summary>
    private int Eligible(ModOrphans mod)
    {
        var n = 0;

        foreach (var file in mod.Files)
            if (Wanted(file.Kind)) n++;

        return n;
    }

    private long EligibleBytes(ModOrphans mod)
    {
        long bytes = 0;

        foreach (var file in mod.Files)
            if (Wanted(file.Kind)) bytes += file.Bytes;

        return bytes;
    }

    private bool Wanted(OrphanKind kind) =>
        (kind == OrphanKind.SourceMaterial && includeSource)
        || (kind == OrphanKind.Unreferenced && includeUnreferenced);

    private long ChosenBytes(OrphanReport report)
    {
        long bytes = 0;

        foreach (var mod in report.Mods)
            if (chosen.Contains(mod.Directory)) bytes += EligibleBytes(mod);

        return bytes;
    }

    private int ChosenFiles(OrphanReport report)
    {
        var n = 0;

        foreach (var mod in report.Mods)
            if (chosen.Contains(mod.Directory)) n += Eligible(mod);

        return n;
    }

    private bool Shown(ModOrphans mod)
    {
        if (filter.Length == 0) return true;

        if (mod.Name.Contains(filter, StringComparison.OrdinalIgnoreCase)
            || mod.Directory.Contains(filter, StringComparison.OrdinalIgnoreCase))
            return true;

        foreach (var file in mod.Files)
            if (file.Relative.Contains(filter, StringComparison.OrdinalIgnoreCase))
                return true;

        return false;
    }
}
