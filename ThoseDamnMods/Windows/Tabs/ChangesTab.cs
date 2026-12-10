using System;
using System.Collections.Generic;
using System.Numerics;
using System.Threading.Tasks;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility.Raii;
using ThoseDamnMods.Models;
using ThoseDamnMods.Services.Analysis;
using ThoseDamnMods.Services.Penumbra;

namespace ThoseDamnMods.Windows.Tabs;

/// <summary>What has happened to the library since an earlier scan.</summary>
//
// The one question none of the other tabs can answer. Penumbra records when a mod arrived but
// nothing records that one went from 1.4 to 1.5, that one stopped being enabled anywhere, or that
// one is simply gone - and with a plugin updating mods in the background, those are exactly the
// changes nobody made on purpose and nobody saw happen.
public sealed class ChangesTab
{
    private readonly AnalysisEngine engine;
    private readonly PenumbraIpc penumbra;

    /// <summary>Which recorded scan to compare against. Zero means the one before this.</summary>
    private int against;

    private List<ScanLedger> ledgers = [];
    private string[] ledgerLabels = ["上一次扫描"];
    private AnalysisSnapshot? listedFor;

    /// <summary>A comparison against an older scan, worked out off the draw thread.</summary>
    //
    // Reading a ledger is file IO and this is drawn on the framework thread, so a pick other than
    // the default is loaded on a task and collected on a later frame. The default costs nothing
    // because the scan already worked it out.
    private ScanDiff? chosen;
    private Task<ScanDiff>? loading;

    private readonly bool[] show = new bool[Enum.GetValues<LibraryChange>().Length];

    public ChangesTab(AnalysisEngine engine, PenumbraIpc penumbra)
    {
        this.engine = engine;
        this.penumbra = penumbra;

        Array.Fill(show, true);
    }

    public void Draw()
    {
        var snapshot = engine.Current;

        if (snapshot is null)
        {
            ImGui.Spacing();
            UiHelpers.TextColoured(UiHelpers.Muted,
                "请先点击上方的“扫描模组库”。每次扫描都会被记录，从第二次开始，"
                + "这个标签页就会告诉你期间发生了什么。");
            return;
        }

        UiHelpers.Explainer(
            "与上次扫描相比有哪些变化：新增、移除、重命名、重新归档、"
            + "启用或关闭、收藏状态变化、大小变化。也可以选择更早的扫描进行对比。");

        Collect();
        BuildList(snapshot);
        DrawPicker(snapshot);

        var diff = against == 0 ? snapshot.Changes : chosen;

        if (loading is not null && !loading.IsCompleted)
        {
            UiHelpers.TextColoured(UiHelpers.Muted, "正在读取该次扫描……");
            return;
        }

        if (diff is null)
        {
            UiHelpers.TextColoured(UiHelpers.Muted, "请选择要对比的扫描记录。");
            return;
        }

        if (!diff.Usable)
        {
            ImGui.Spacing();
            UiHelpers.TextColoured(UiHelpers.Muted, diff.Unavailable + "。");

            if (diff.Unavailable.Contains("更早的扫描"))
                UiHelpers.TextColoured(UiHelpers.Muted,
                    "之后再扫描一次，这个标签页就有内容可对比了。");

            return;
        }

        DrawSummary(diff);
        DrawFilters(diff);
        DrawTable(diff, snapshot);
    }

    // ------------------------------------------------------------------ picking what to compare

    /// <summary>Picks up a finished background read.</summary>
    private void Collect()
    {
        if (loading is null || !loading.IsCompleted) return;

        // A faulted read is reported as a refusal rather than thrown, because the only thing that
        // can have gone wrong is a file that will not open, and the tab can say so.
        chosen = loading.IsCompletedSuccessfully
            ? loading.Result
            : ScanDiff.Refuse("无法读取那次记录的扫描");

        loading = null;
    }

    private void BuildList(AnalysisSnapshot snapshot)
    {
        if (ReferenceEquals(listedFor, snapshot)) return;

        listedFor = snapshot;

        // Only scans older than this one. The current scan is in the folder too by now, and
        // offering it would mean comparing a scan with itself.
        ledgers = [];

        foreach (var ledger in ScanLedgers.All())
            if (ledger.TakenAt < snapshot.TakenAt)
                ledgers.Add(ledger);

        var labels = new List<string> { "上一次扫描" };

        foreach (var ledger in ledgers)
            labels.Add($"{ledger.TakenAt.ToLocalTime():yyyy年M月d日 HH:mm} "
                     + $"（{ledger.Mods.Count} 个模组）");

        ledgerLabels = labels.ToArray();

        if (against >= ledgerLabels.Length) against = 0;
    }

    private void DrawPicker(AnalysisSnapshot snapshot)
    {
        ImGui.TextUnformatted("对比基准");
        ImGui.SameLine();
        ImGui.SetNextItemWidth(300);

        if (ImGui.Combo("###against", ref against, ledgerLabels, ledgerLabels.Length))
            Pick(snapshot);

        ImGui.SameLine();
        UiHelpers.HelpMarker(
            "每次扫描都会记录成一份简短的账本 —— 名称、作者、版本、大小，"
            + "以及哪些收藏集启用了它。最多保留三十份，所以如果每隔几天扫描一次，"
            + "大约可以回溯两个月。这里不会改动任何内容。");

        if (ledgers.Count == 0)
            UiHelpers.TextColoured(UiHelpers.Muted,
                "目前只记录了这一次扫描。");
    }

    private void Pick(AnalysisSnapshot snapshot)
    {
        chosen = null;
        loading = null;

        if (against == 0) return;

        var index = against - 1;

        if (index < 0 || index >= ledgers.Count)
        {
            against = 0;
            return;
        }

        var file = ledgers[index].FileName;
        var now = ScanLedgers.From(
            snapshot.Mods, snapshot.ModRoot, snapshot.Collections.Count, snapshot.TakenAt);

        loading = Task.Run(() => ScanDiffer.Compare(ScanLedgers.Load(file), now));
    }

    // ------------------------------------------------------------------ summary and filters

    private static void DrawSummary(ScanDiff diff)
    {
        ImGui.Spacing();

        var span = diff.To - diff.From;
        var howLong = span.TotalDays >= 1
            ? $"{span.TotalDays:0.#} 天"
            : span.TotalHours >= 1
                ? $"{span.TotalHours:0.#} 小时"
                : $"{span.TotalMinutes:0} 分钟";

        ImGui.TextUnformatted(
            $"{diff.From.ToLocalTime():M月d日 HH:mm} → {diff.To.ToLocalTime():M月d日 HH:mm}，"
            + $"相隔 {howLong}。");

        if (diff.Rows.Count == 0)
        {
            UiHelpers.TextColoured(UiHelpers.Good,
                $"没有任何变化。两次扫描都是同样的 {diff.ToCount} 个模组、同样的版本、"
                + "同样的收藏集。");
            return;
        }

        var counts = new List<string>();

        foreach (var kind in Enum.GetValues<LibraryChange>())
        {
            var n = diff.Count(kind);

            if (n > 0) counts.Add($"{n} {ScanDiffer.Label(kind)}");
        }

        ImGui.TextUnformatted(string.Join(" · ", counts));

        var delta = diff.BytesDelta;
        var modDelta = diff.ToCount - diff.FromCount;

        var sizeText = delta == 0
            ? "磁盘占用没有净变化"
            : delta > 0
                ? $"磁盘占用增加 {Format.Bytes(delta)}"
                : $"磁盘占用减少 {Format.Bytes(-delta)}";

        var countText = modDelta == 0
            ? $"仍为 {diff.ToCount} 个模组"
            : $"{diff.FromCount} → {diff.ToCount} 个模组";

        UiHelpers.TextColoured(delta > 0 ? UiHelpers.Warn : UiHelpers.Muted,
            countText + "，" + sizeText + "。");
    }

    private void DrawFilters(ScanDiff diff)
    {
        ImGui.Spacing();

        var first = true;

        foreach (var kind in Enum.GetValues<LibraryChange>())
        {
            var n = diff.Count(kind);

            if (n == 0) continue;

            if (!first) ImGui.SameLine();

            first = false;

            var ticked = show[(int)kind];

            if (ImGui.Checkbox($"{ScanDiffer.Label(kind)} ({n})###show{kind}", ref ticked))
                show[(int)kind] = ticked;
        }

        if (first)
            UiHelpers.TextColoured(UiHelpers.Muted, "没有可筛选的项目。");
    }

    // ------------------------------------------------------------------ the rows

    private void DrawTable(ScanDiff diff, AnalysisSnapshot snapshot)
    {
        ImGui.Spacing();

        const ImGuiTableFlags flags =
            ImGuiTableFlags.Borders | ImGuiTableFlags.RowBg | ImGuiTableFlags.ScrollY
            | ImGuiTableFlags.Resizable | ImGuiTableFlags.SizingStretchProp;

        using var table = ImRaii.Table("###changes", 4, flags, new Vector2(0, -1));
        if (!table) return;

        ImGui.TableSetupScrollFreeze(0, 1);
        ImGui.TableSetupColumn("类型", ImGuiTableColumnFlags.WidthStretch, 0.8f);
        ImGui.TableSetupColumn("模组", ImGuiTableColumnFlags.WidthStretch, 2.2f);
        ImGui.TableSetupColumn("详情", ImGuiTableColumnFlags.WidthStretch, 3f);
        ImGui.TableSetupColumn("大小", ImGuiTableColumnFlags.WidthStretch, 0.7f);
        ImGui.TableHeadersRow();

        foreach (var row in diff.Rows)
        {
            if (!show[(int)row.Kind]) continue;

            ImGui.TableNextRow();
            ImGui.TableNextColumn();

            UiHelpers.TextColoured(Colour(row.Kind), ScanDiffer.Label(row.Kind));

            ImGui.TableNextColumn();
            UiHelpers.Cell(row.Name);

            // A removed mod is not in the current library, so there is nothing for Penumbra to
            // open and the right-click is left off those rows rather than failing quietly.
            if (row.Kind != LibraryChange.Removed
                && ImGui.IsItemClicked(ImGuiMouseButton.Right))
                penumbra.OpenModInPenumbra(row.Directory);

            if (ImGui.IsItemHovered())
                ImGui.SetTooltip(row.Kind == LibraryChange.Removed
                    ? "文件夹：" + row.Directory
                    : "文件夹：" + row.Directory + "\n右键点击可在 Penumbra 中打开");

            ImGui.TableNextColumn();
            UiHelpers.Cell(row.Detail);

            ImGui.TableNextColumn();

            if (row.Bytes == 0) UiHelpers.TextColoured(UiHelpers.Muted, "—");
            else
                UiHelpers.TextColoured(row.Bytes > 0 ? UiHelpers.Warn : UiHelpers.Good,
                    (row.Bytes > 0 ? "+" : "-") + Format.Bytes(Math.Abs(row.Bytes)));
        }
    }

    private static Vector4 Colour(LibraryChange kind) => kind switch
    {
        LibraryChange.Removed => UiHelpers.Bad,
        LibraryChange.Added => UiHelpers.Good,
        LibraryChange.SwitchedOff => UiHelpers.Warn,
        LibraryChange.SwitchedOn => UiHelpers.Good,
        LibraryChange.Starred => UiHelpers.Warn,
        _ => UiHelpers.Muted,
    };
}
