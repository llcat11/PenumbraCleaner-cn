using System;
using System.Collections.Generic;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility.Raii;
using ThoseDamnMods.Models;
using ThoseDamnMods.Services.Analysis;
using ThoseDamnMods.Services.Penumbra;

namespace ThoseDamnMods.Windows.Tabs;

/// <summary>One ranked list of what to clear out first, and why.</summary>
//
// Every signal here existed already, spread across five other tabs: in service or not, a duplicate
// lying about, how old, how big, starred, and whether it could be downloaded again. What did not
// exist was the join, so deciding what to remove meant holding all of it in your head at once.
//
// The list is ordered by confidence against size, which is deliberately not either one alone. A
// gigabyte that might still be wanted and ten megabytes nobody could want should both come below a
// gigabyte nothing has touched in two years.
public sealed class QueueTab
{
    private readonly AnalysisEngine engine;
    private readonly PenumbraIpc penumbra;

    /// <summary>Hands this list to the tab that can act on it, already ticked.</summary>
    //
    // Without this the tab was advice with no way to take it: a list headed "safe to delete" and
    // no delete in it, leaving the reader to find the same mods again by hand somewhere else.
    private readonly Action<IReadOnlyList<string>> putAside;

    private string filter = "";
    private int minimum = Triage.FairlySure;
    private bool hideUnrecoverable = true;

    private TriageQueue? queue;
    private AnalysisSnapshot? builtFor;

    public QueueTab(
        AnalysisEngine engine, PenumbraIpc penumbra, Action<IReadOnlyList<string>> putAside)
    {
        this.engine = engine;
        this.penumbra = penumbra;
        this.putAside = putAside;
    }

    /// <summary>The mods on this list that have cleared the confidence slider, in order.</summary>
    private List<string> Shown()
    {
        var directories = new List<string>();

        if (queue is null) return directories;

        foreach (var entry in queue.Entries)
        {
            if (entry.Confidence < minimum) continue;
            if (hideUnrecoverable && entry.Recoverability == Recoverability.Gone) continue;

            directories.Add(entry.Directory);
        }

        return directories;
    }

    public void Invalidate() => builtFor = null;

    /// <summary>
    /// How many mods have cleared the "probably spare" line, for the tab label.
    ///
    /// Builds the queue if it has not been built for this snapshot yet, so the label is right on
    /// the first frame rather than reading zero until the tab is opened. Scoring the library is
    /// one pass over the records and is cached per snapshot, so asking costs nothing after that.
    /// </summary>
    public int SureCount()
    {
        var snapshot = engine.Current;

        if (snapshot is null) return 0;

        // Draws nothing, and must not. This is called while the tab bar above is being built, to
        // put a count in a tab's label, so anything drawn here lands at whatever cursor position
        // the tab bar happens to be at — on top of the window's own contents.
        Build(snapshot);

        return queue?.CountAtLeast(Triage.FairlySure) ?? 0;
    }

    public void Draw()
    {
        var snapshot = engine.Current;

        if (snapshot is null)
        {
            ImGui.Spacing();
            UiHelpers.TextColoured(UiHelpers.Muted, "请先点击上方的“扫描模组库”。");
            return;
        }

        UiHelpers.Explainer(
            "没有任何收藏集在用的模组，且可以重新下载，按体积和确定程度排序，最确定的排在最前。"
            + "每一行都会说明它为什么在这里、有多确定。删除需要两步确认，而且总是先做备份。");

        Build(snapshot);

        if (queue is null) return;

        DrawSummary(snapshot, queue);
        DrawControls();
        DrawTable(queue);
    }

    /// <summary>Scores the library once per snapshot rather than once per frame.</summary>
    private void Build(AnalysisSnapshot snapshot)
    {
        if (ReferenceEquals(builtFor, snapshot) && queue is not null) return;

        builtFor = snapshot;

        queue = Triage.Build(
            snapshot,
            Protection.Set(
                Plugin.Config.ProtectedMods, snapshot.Mods, Plugin.Config.ProtectFavourites),
            new HashSet<string>(Plugin.Config.ProtectedFolders, StringComparer.OrdinalIgnoreCase));
    }

    // ------------------------------------------------------------------ summary

    private static void DrawSummary(AnalysisSnapshot snapshot, TriageQueue queue)
    {
        ImGui.Spacing();

        if (queue.Entries.Count == 0)
        {
            UiHelpers.TextColoured(UiHelpers.Good,
                "这个模组库里没有评分达到可清理标准的模组。每个模组要么正在使用、"
                + "要么受到保护，要么位于其他插件的文件夹中。");
            return;
        }

        var sure = queue.CountAtLeast(Triage.FairlySure);
        var sureBytes = queue.BytesAtLeast(Triage.FairlySure);

        ImGui.TextUnformatted(
            $"{queue.Entries.Count} 个模组被评为可能多余，共占用 {Format.Bytes(queue.TotalBytes)}。");

        UiHelpers.TextColoured(sure > 0 ? UiHelpers.Warn : UiHelpers.Muted,
            $"其中 {sure} 个至少达到“很可能多余”，占用 {Format.Bytes(sureBytes)}。");

        UiHelpers.TextColoured(UiHelpers.Muted,
            $"已排除：{queue.SkippedInService} 个正在使用，{queue.SkippedProtected} 个受保护或已收藏，"
            + $" {queue.SkippedGuardedFolder} 个位于其他插件的文件夹中。");

        if (!snapshot.HasImportDates)
            UiHelpers.TextColoured(UiHelpers.Muted,
                "Penumbra 的日期不可用，所以时间因素没有计入这些评分 —— 详见“问题”标签页。");
    }

    private void DrawControls()
    {
        ImGui.Spacing();
        ImGui.SetNextItemWidth(200);
        ImGui.InputTextWithHint("###queuefilter", "名称或作者", ref filter, 128);

        ImGui.SameLine();
        ImGui.SetNextItemWidth(220);
        ImGui.SliderInt("###confidence", ref minimum, 0, 100, "至少 %d 分");

        UiHelpers.HelpMarker(
            "评分是扫描发现的各种信号之和：在所有收藏集里都关闭记 45 分，"
            + "别处有字节级相同的副本记 35 分，超过两年未改动记 20 分，等等 —— "
            + "带备注的模组会扣分，没有记录来源的模组扣得更多。"
            + "任何单一信号都不会让评分达到 70 分，这是有意为之。");

        ImGui.SameLine();
        ImGui.Checkbox("隐藏没有来源的模组", ref hideUnrecoverable);

        UiHelpers.HelpMarker(
            "没有记录网站和作者的模组无法重新下载。这类模组默认隐藏，"
            + "因为这个列表的重点是容易处理的部分。");

        DrawTheWayOut();
    }

    /// <summary>Turns the list into something you can act on, in one press.</summary>
    //
    // This tab is named for deleting and could not delete, which is most of why getting rid of a
    // mod was hard to find: the ranked list said which ones to clear out, and then left the reader
    // to go and find those same mods by hand in another tab. The button hands the list over
    // already ticked, so the reading and the doing are one motion.
    private void DrawTheWayOut()
    {
        var shown = Shown();

        ImGui.Spacing();

        if (shown.Count == 0)
        {
            UiHelpers.TextColoured(UiHelpers.Muted,
                "没有任何项目超过分数线。把滑块往下拖可以看到确定性较低的项目。");

            return;
        }

        if (ImGui.Button($"搁置这 {shown.Count} 个"))
            putAside(shown);

        ImGui.SameLine();

        UiHelpers.TextColoured(UiHelpers.Muted,
            "—— 会在“未使用”里勾选它们，随后关闭并归档。"
            + "这不会删除任何东西，一个按钮就能还原。");

        UiHelpers.HelpMarker(
            "彻底清理一个模组需要两步，这是第一步。它会在所有收藏集里关闭该模组，"
            + $"并把它归入 \"{Plugin.Config.UnusedPrefix}/\" 下，仍保留在磁盘上。"
            + "只有经过这一步的模组才会出现在删除按钮中 —— 并且删除前会先完整备份为 zip。");
    }

    // ------------------------------------------------------------------ the rows

    private void DrawTable(TriageQueue queue)
    {
        ImGui.Spacing();

        const ImGuiTableFlags flags =
            ImGuiTableFlags.Borders | ImGuiTableFlags.RowBg | ImGuiTableFlags.ScrollY
            | ImGuiTableFlags.Resizable | ImGuiTableFlags.SizingStretchProp;

        using var table = ImRaii.Table("###queue", 5, flags, new Vector2(0, -1));
        if (!table) return;

        ImGui.TableSetupScrollFreeze(0, 1);
        ImGui.TableSetupColumn("确定程度", ImGuiTableColumnFlags.WidthStretch, 1f);
        ImGui.TableSetupColumn("模组", ImGuiTableColumnFlags.WidthStretch, 2.2f);
        ImGui.TableSetupColumn("大小", ImGuiTableColumnFlags.WidthStretch, 0.6f);
        ImGui.TableSetupColumn("列出原因", ImGuiTableColumnFlags.WidthStretch, 3.2f);
        ImGui.TableSetupColumn("找回方式", ImGuiTableColumnFlags.WidthStretch, 1.2f);
        ImGui.TableHeadersRow();

        var shown = 0;

        foreach (var entry in queue.Entries)
        {
            if (entry.Confidence < minimum) continue;
            if (hideUnrecoverable && entry.Recoverability == Recoverability.Gone) continue;
            if (!Matches(entry)) continue;

            // The list is ranked, so the interesting rows are at the top and a cap costs nothing
            // but keeps the table responsive on a library this size.
            if (shown++ >= 400)
            {
                ImGui.TableNextRow();
                ImGui.TableNextColumn();
                UiHelpers.TextColoured(UiHelpers.Muted, "……更多内容在下方截断处");
                break;
            }

            DrawRow(entry);
        }

        if (shown == 0)
        {
            ImGui.TableNextRow();
            ImGui.TableNextColumn();
            UiHelpers.TextColoured(UiHelpers.Muted, "没有符合筛选条件的项目。");
        }
    }

    private void DrawRow(TriageEntry entry)
    {
        ImGui.TableNextRow();
        ImGui.TableNextColumn();

        var colour = entry.Confidence switch
        {
            >= 85 => UiHelpers.Warn,
            >= Triage.FairlySure => UiHelpers.Warn,
            >= 45 => UiHelpers.Muted,
            _ => UiHelpers.Muted,
        };

        UiHelpers.TextColoured(colour, Triage.Band(entry.Confidence));

        if (ImGui.IsItemHovered())
            ImGui.SetTooltip($"评分 {entry.Confidence} / 100");

        ImGui.TableNextColumn();
        UiHelpers.Cell(entry.Name);

        if (ImGui.IsItemClicked(ImGuiMouseButton.Right))
            penumbra.OpenModInPenumbra(entry.Directory);

        if (ImGui.IsItemHovered()) DrawTooltip(entry);

        ImGui.TableNextColumn();
        UiHelpers.SizeCell(entry.Bytes);

        ImGui.TableNextColumn();
        UiHelpers.Cell(entry.Headline);

        ImGui.TableNextColumn();

        var recovery = entry.Recoverability switch
        {
            Recoverability.Managed => UiHelpers.Good,
            Recoverability.Linked => UiHelpers.Muted,
            Recoverability.Findable => UiHelpers.Warn,
            _ => UiHelpers.Bad,
        };

        UiHelpers.TextColoured(recovery, ProvenanceReader.Label(entry.Recoverability));
    }

    private static void DrawTooltip(TriageEntry entry)
    {
        using var tooltip = ImRaii.Tooltip();

        ImGui.PushTextWrapPos(ImGui.GetFontSize() * 28f);

        ImGui.TextUnformatted(entry.Name);
        UiHelpers.TextColoured(UiHelpers.Muted, "文件夹：" + entry.Directory);

        if (entry.Author.Length > 0)
            UiHelpers.TextColoured(UiHelpers.Muted, "作者：" + entry.Author);

        UiHelpers.TextColoured(UiHelpers.Muted, entry.SortPath.Length > 0
            ? "归档于 " + entry.SortPath
            : "未归档");

        ImGui.Separator();

        // Every reason, with what it contributed. The negatives read as caveats because they are
        // sorted last and shown with their sign.
        foreach (var reason in entry.Reasons)
            UiHelpers.TextColoured(
                reason.Weight >= 0 ? UiHelpers.Warn : UiHelpers.Good,
                $"{(reason.Weight >= 0 ? "+" : "")}{reason.Weight}  {reason.Text}");

        ImGui.Separator();
        UiHelpers.TextColoured(UiHelpers.Muted,
            $"评分 {entry.Confidence} / 100 —— {Triage.Band(entry.Confidence)}");

        UiHelpers.TextColoured(UiHelpers.Muted,
            "这里只是展示，不会选中或执行任何操作。"
            + "要关闭模组并归档，请使用“未使用”标签页，该操作可以撤销。");

        ImGui.PopTextWrapPos();
    }

    private bool Matches(TriageEntry entry)
    {
        if (filter.Length == 0) return true;

        return entry.Name.Contains(filter, StringComparison.OrdinalIgnoreCase)
               || entry.Author.Contains(filter, StringComparison.OrdinalIgnoreCase)
               || entry.Directory.Contains(filter, StringComparison.OrdinalIgnoreCase);
    }
}
