using System;
using System.Collections.Generic;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Utility.Raii;
using ThoseDamnMods.Models;
using ThoseDamnMods.Services;
using ThoseDamnMods.Services.Analysis;
using ThoseDamnMods.Services.Penumbra;
using ThoseDamnMods.Services.Reports;

namespace ThoseDamnMods.Windows.Tabs;

/// <summary>The whole library in one sortable, filterable table.</summary>
//
// Useful on its own, before any of the cleanup features exist: Penumbra's own window cannot show
// author, size, type and which collections use a mod side by side, and cannot sort by any of them.
public sealed class OverviewTab
{
    private readonly AnalysisEngine engine;
    private readonly PenumbraIpc penumbra;

    /// <summary>This plugin's own tags, which are not Penumbra's and are labelled as such.</summary>
    private readonly Services.Llm.TagStore tags;

    private string filter = "";
    private int categoryFilter;
    private int usageFilter;
    private int ageFilter;
    private int sourceFilter;

    // The bands actually present in this library, so the menu never offers "This week" to someone
    // who has imported nothing in a year. Rebuilt when the snapshot changes.
    private AnalysisSnapshot? agesOf;
    private AgeBucket[] ageChoices = [];
    private string[] ageLabels = ["任意时间"];

    /// <summary>A sort the buttons asked for, applied inside the table where ImGui allows it.</summary>
    //
    // Routed through the table's own sort specification rather than straight into our comparison,
    // so the header arrow agrees with what the rows are doing. Two places deciding the sort order
    // is how a table ends up showing an arrow on one column while sorted by another.
    private int? pendingSort;
    private bool pendingAscending;

    // Re-sorting 854 rows every frame would be wasteful, so the sorted view is cached and rebuilt
    // only when ImGui says the sort specification changed, or the filters do.
    private List<ModRecord> view = [];
    private AnalysisSnapshot? viewOf;
    private string viewFilter = "";
    private int viewCategory = -1;
    private int viewUsage = -1;
    private int viewAge = -1;
    private int viewSource = -1;
    private bool resort = true;

    // Read from ImGui inside the table and kept here. TableGetSortSpecs is only valid between
    // Begin and End, and the filtered view is rebuilt from inside that scope for the same reason.
    private int sortColumn;
    private bool sortAscending = true;

    /// <summary>Which column the Added dates are in, named so the sort buttons agree with it.</summary>
    //
    // A constant rather than a literal because two columns have been inserted to its left since it
    // was written, and the sort buttons, the comparison and the dateless-rows rule all have to
    // agree about which column it is.
    private const int AddedColumn = 8;

    /// <summary>How hard a mod would be to replace, as a filter.</summary>
    //
    // "Gone for good" is the one worth having. It is the only filter in the plugin that answers a
    // question about consequences rather than about state: these are the mods where nothing in the
    // library records where they came from, so deleting one is the end of it.
    private static readonly string[] SourceOptions =
    [
        "任意来源",
        "无法找回",
        "无链接，仅有作者",
        "有网站",
        "由插件管理",
    ];

    private static readonly string[] UsageOptions =
    [
        "任意使用状态",
        "使用中",
        "未使用",
        "在所有收藏集中已关闭",
        "仅在无人使用的位置",
        "有问题",
        "位于默认路径",
    ];

    public OverviewTab(
        AnalysisEngine engine, PenumbraIpc penumbra, Services.Llm.TagStore tags)
    {
        this.engine = engine;
        this.penumbra = penumbra;
        this.tags = tags;
    }

    public void Draw()
    {
        var snapshot = engine.Current;

        if (snapshot is null)
        {
            ImGui.Spacing();
            UiHelpers.TextColoured(UiHelpers.Muted,
                "请先点击上方的“扫描模组库”。扫描不会改动任何内容，只会读取。");
            return;
        }

        UiHelpers.Explainer(
            "你拥有的每个模组都在这一张表里。可以按任意列排序、按类型或状态筛选，"
            + "右键点击行可在 Penumbra 中打开。这里不会改动任何内容。");

        DrawControls(snapshot);
        DrawTable(snapshot);
    }

    // ------------------------------------------------------------------ controls

    private void DrawControls(AnalysisSnapshot snapshot)
    {
        ImGui.SetNextItemWidth(220);

        if (ImGui.InputTextWithHint("###filter", "名称、作者或文件夹", ref filter, 128))
            resort = true;

        ImGui.SameLine();
        ImGui.SetNextItemWidth(150);

        var categories = CategoryNames();

        if (ImGui.Combo("###category", ref categoryFilter, categories, categories.Length))
            resort = true;

        ImGui.SameLine();
        ImGui.SetNextItemWidth(190);

        if (ImGui.Combo("###usage", ref usageFilter, UsageOptions, UsageOptions.Length))
            resort = true;

        ImGui.SameLine();
        ImGui.SetNextItemWidth(170);

        if (ImGui.Combo("###source", ref sourceFilter, SourceOptions, SourceOptions.Length))
            resort = true;

        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("每个模组的来源，读取自 meta.json 的 website 字段。"
                           + "“永久丢失”指既没有网站也没有作者的那些："
                           + "你的模组库中没有任何记录表明从哪里可以重新获取它们。");

        ImGui.SameLine();

        DrawAgeControls(snapshot);

        ImGui.SameLine();

        if (ImGui.Button("导出"))
            Export(snapshot);

        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("把每个模组的 markdown 摘要和 CSV 写入插件的配置文件夹，"
                           + "并在聊天栏显示路径。");

        ImGui.SameLine();
        UiHelpers.TextColoured(UiHelpers.Muted, $"显示 {view.Count} / {snapshot.Mods.Count}");
    }

    /// <summary>
    /// Filter by when a mod arrived, and sort by it in either direction.
    /// </summary>
    //
    // Both are here because they answer different questions. The bands answer "what did I import
    // and forget about two years ago", which is the question that finds mods worth cleaning up.
    // Newest and oldest answer "what did I just add", which is the one asked after an import.
    //
    // Greyed out together when Penumbra's database gave us nothing, rather than silently sorting
    // eight hundred rows that all read "-".
    private void DrawAgeControls(AnalysisSnapshot snapshot)
    {
        if (!ReferenceEquals(agesOf, snapshot)) BuildAgeOptions(snapshot);

        var usable = snapshot.HasImportDates;

        using (ImRaii.Disabled(!usable))
        {
            ImGui.SetNextItemWidth(170);

            if (ImGui.Combo("###age", ref ageFilter, ageLabels, ageLabels.Length))
                resort = true;

            ImGui.SameLine();

            if (ImGui.Button("最新")) Order(false);

            ImGui.SameLine();

            if (ImGui.Button("最旧")) Order(true);
        }

        if (!usable && ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
            ImGui.SetTooltip("Penumbra 的数据库没有提供导入日期，因此没有可供筛选或排序的依据。"
                           + "“问题”标签页有原因。");

        UiHelpers.HelpMarker(
            "把表格缩小到某个时间段内导入的模组，并按导入时间排序。"
            + "其他列也都可以排序 —— 点击列标题即可。");

        void Order(bool ascending)
        {
            pendingSort = AddedColumn;
            pendingAscending = ascending;
        }
    }

    /// <summary>The bands this library actually has mods in, with how many are in each.</summary>
    private void BuildAgeOptions(AnalysisSnapshot snapshot)
    {
        var tally = AgeBuckets.Tally(snapshot.Mods);

        ageChoices = new AgeBucket[tally.Count];

        var labels = new string[tally.Count + 1];
        labels[0] = "任意时间";

        for (var i = 0; i < tally.Count; i++)
        {
            ageChoices[i] = tally[i].Key;
            labels[i + 1] = $"{AgeBuckets.Label(tally[i].Key)}  \u00b7  {tally[i].Value}";
        }

        ageLabels = labels;
        agesOf = snapshot;

        // A band that has gone away between scans would otherwise leave the menu pointing at a
        // different band than the one it is showing the name of.
        if (ageFilter > tally.Count) ageFilter = 0;

        resort = true;
    }

    private static string[] CategoryNames()
    {
        var names = new List<string> { "任意类型" };

        foreach (var value in Enum.GetValues<ModCategory>())
            names.Add(Categoriser.Label(value));

        return names.ToArray();
    }

    // ------------------------------------------------------------------ the table

    private void DrawTable(AnalysisSnapshot snapshot)
    {
        const ImGuiTableFlags flags =
            ImGuiTableFlags.Borders | ImGuiTableFlags.RowBg | ImGuiTableFlags.Sortable
            | ImGuiTableFlags.ScrollY | ImGuiTableFlags.Resizable | ImGuiTableFlags.SizingStretchProp;

        using var table = ImRaii.Table("###mods", 10, flags, new Vector2(0, -1));
        if (!table) return;

        ImGui.TableSetupScrollFreeze(0, 1);

        // The star is first and fixed-width so that sorting on it groups every favourite at one
        // end of the table, which is the whole reason it is a column rather than a glyph tucked
        // in beside the name.
        ImGui.TableSetupColumn("###fav", ImGuiTableColumnFlags.WidthFixed, 22f);
        ImGui.TableSetupColumn("模组", ImGuiTableColumnFlags.WidthStretch, 2.4f);
        ImGui.TableSetupColumn("作者", ImGuiTableColumnFlags.WidthStretch, 1.5f);
        ImGui.TableSetupColumn("版本", ImGuiTableColumnFlags.WidthStretch, 0.5f);
        ImGui.TableSetupColumn("类型", ImGuiTableColumnFlags.WidthStretch, 1.1f);
        ImGui.TableSetupColumn("来源", ImGuiTableColumnFlags.WidthStretch, 1.1f);
        ImGui.TableSetupColumn("大小", ImGuiTableColumnFlags.WidthStretch, 0.6f);
        ImGui.TableSetupColumn("启用", ImGuiTableColumnFlags.WidthStretch, 0.5f);
        ImGui.TableSetupColumn("导入", ImGuiTableColumnFlags.WidthStretch, 0.7f);
        ImGui.TableSetupColumn("Penumbra 中的文件夹", ImGuiTableColumnFlags.WidthStretch, 1.8f);
        ImGui.TableHeadersRow();

        ApplyPendingSort();
        ReadSortSpecs();
        Rebuild(snapshot);

        // Only the rows actually on screen are drawn. At 854 rows that is the difference between a
        // smooth window and a stuttering one.
        var clipper = new ImGuiListClipper();
        clipper.Begin(view.Count, ImGui.GetTextLineHeightWithSpacing());

        while (clipper.Step())
            for (var i = clipper.DisplayStart; i < clipper.DisplayEnd; i++)
                DrawRow(view[i], snapshot);

        clipper.End();
    }

    private void DrawRow(ModRecord mod, AnalysisSnapshot snapshot)
    {
        ImGui.TableNextRow();

        ImGui.TableNextColumn();

        if (mod.Favourite)
        {
            UiHelpers.Icon(FontAwesomeIcon.Star, UiHelpers.Warn);

            if (ImGui.IsItemHovered())
                ImGui.SetTooltip(Plugin.Config.ProtectFavourites
                    ? "已在 Penumbra 中收藏，因此清理功能永远不会提供它。"
                    : "已在 Penumbra 中收藏。设置中已配置为忽略收藏。");
        }

        ImGui.TableNextColumn();

        var incomplete = mod.Disk.Completeness != Completeness.Complete;

        if (incomplete) UiHelpers.TextColoured(UiHelpers.Warn, mod.Name);
        else ImGui.TextUnformatted(mod.Name);

        if (ImGui.IsItemHovered()) DrawRowTooltip(mod, snapshot);

        // Penumbra can focus its own window on a mod, which saves hunting for it in a tree of
        // eight hundred.
        if (ImGui.IsItemClicked(ImGuiMouseButton.Right))
        {
            penumbra.OpenModInPenumbra(mod.Directory);
        }

        ImGui.TableNextColumn();
        UiHelpers.Cell(mod.Author);

        ImGui.TableNextColumn();
        UiHelpers.Cell(mod.Disk.Meta.Version);

        ImGui.TableNextColumn();
        UiHelpers.Cell(mod.Subcategory.Length > 0
            ? Categoriser.Label(mod.Category) + " / " + mod.Subcategory
            : Categoriser.Label(mod.Category));

        ImGui.TableNextColumn();

        var provenance = mod.Provenance;

        var sourceColour = provenance.Recoverability switch
        {
            Recoverability.Managed => UiHelpers.Good,
            Recoverability.Linked => UiHelpers.Muted,
            Recoverability.Findable => UiHelpers.Warn,
            _ => UiHelpers.Bad,
        };

        UiHelpers.TextColoured(sourceColour, provenance.Source.Length > 0
            ? provenance.Source
            : ProvenanceReader.Label(provenance.Recoverability));

        if (ImGui.IsItemHovered()) ImGui.SetTooltip(provenance.Why);

        ImGui.TableNextColumn();
        UiHelpers.SizeCell(mod.Disk.SizeOnDisk);

        ImGui.TableNextColumn();

        var used = mod.EnabledInCount;

        // Amber rather than green for a mod that is switched on only in a collection nothing is
        // assigned to. The count alone would read as healthy when the game never loads it.
        var colour = mod.Usage switch
        {
            UnusedTier.Used => UiHelpers.Good,
            UnusedTier.OnlyInUnassigned => UiHelpers.Warn,
            _ => UiHelpers.Muted,
        };

        UiHelpers.TextColoured(colour,
            used == 0 ? "无" : $"{used}/{snapshot.Collections.Count}");

        if (ImGui.IsItemHovered() && mod.UsageReason.Length > 0)
            ImGui.SetTooltip(mod.UsageReason);

        ImGui.TableNextColumn();

        if (snapshot.HasImportDates || mod.Added is not null) UiHelpers.Cell(Format.Date(mod.Added));
        else UiHelpers.TextColoured(UiHelpers.Muted, "—");

        ImGui.TableNextColumn();

        if (mod.Ipc.FullDefault) UiHelpers.TextColoured(UiHelpers.Muted, "（未归档）");
        else UiHelpers.Cell(mod.Ipc.SortPath);
    }

    /// <summary>The whole row, expanded. An instance method because it reads our tags.</summary>
    private void DrawRowTooltip(ModRecord mod, AnalysisSnapshot snapshot)
    {
        using var tooltip = ImRaii.Tooltip();

        ImGui.PushTextWrapPos(ImGui.GetFontSize() * 30f);

        ImGui.TextUnformatted(mod.Name);
        UiHelpers.TextColoured(UiHelpers.Muted, "文件夹：" + mod.Directory);

        if (mod.Disk.Meta.Description.Length > 0)
        {
            ImGui.Separator();
            ImGui.TextUnformatted(Trim(mod.Disk.Meta.Description, 400));
        }

        ImGui.Separator();

        ImGui.TextUnformatted($"{mod.Disk.FileCount} 个文件，"
                            + $"{mod.Disk.GamePaths.Count} 条游戏路径，"
                            + $"{mod.Disk.Groups.Count} 个选项组");

        var penumbraTags = mod.Tags;

        if (penumbraTags.Count > 0)
            ImGui.TextUnformatted("标签：" + string.Join(", ", penumbraTags));

        // Kept visibly apart from Penumbra's own. These were worked out by a local model and live
        // in this plugin's file; presenting them as though Penumbra held them would be a lie
        // about where they came from.
        var ours = tags.For(mod.Directory);

        if (ours.Count > 0)
        {
            UiHelpers.TextColoured(UiHelpers.Accent, "本插件标签：" + string.Join(", ", ours));

            var entry = tags.Entry(mod.Directory);

            if (entry is not null && entry.Model.Length > 0)
                UiHelpers.TextColoured(UiHelpers.Muted,
                    $"    由 {entry.Model} 建议"
                    + (entry.WrittenAt is { } at ? $"，{at.ToLocalTime():yyyy年M月d日}" : ""));
        }

        ImGui.Separator();
        UiHelpers.TextColoured(UiHelpers.Muted, mod.Provenance.Why);

        if (mod.Disk.Meta.Website.Length > 0)
            UiHelpers.TextColoured(UiHelpers.Muted, mod.Disk.Meta.Website);

        if (mod.Favourite || mod.Note.Length > 0)
        {
            ImGui.Separator();

            if (mod.Favourite)
                UiHelpers.TextColoured(UiHelpers.Warn, "已在 Penumbra 中收藏");

            if (mod.Note.Length > 0)
                ImGui.TextUnformatted("备注：" + Trim(mod.Note, 300));
        }

        if (mod.Ipc.Collections.Count > 0)
        {
            ImGui.Separator();

            var shown = 0;

            foreach (var state in mod.Ipc.Collections)
            {
                if (!state.Enabled) continue;

                if (shown++ >= 8)
                {
                    UiHelpers.TextColoured(UiHelpers.Muted, "……还有更多");
                    break;
                }

                var note = state.Inherited ? "（继承）" : "";

                UiHelpers.TextColoured(UiHelpers.Good,
                    $"在 {state.CollectionName}{note} 中启用，优先级 {state.Priority}");
            }

            if (shown == 0)
                UiHelpers.TextColoured(UiHelpers.Muted,
                    $"在 {snapshot.Collections.Count} 个收藏集中均未启用");
        }

        if (mod.Disk.Completeness != Completeness.Complete)
        {
            ImGui.Separator();
            UiHelpers.TextColoured(UiHelpers.Warn,
                $"读取该模组时出现 {mod.Disk.Problems.Count} 个问题 —— 详见“问题”标签页");
        }

        UiHelpers.TextColoured(UiHelpers.Muted, "右键点击可在 Penumbra 中打开");

        ImGui.PopTextWrapPos();
    }

    private static string Trim(string text, int max) =>
        text.Length <= max ? text : text[..max] + "…";

    // ------------------------------------------------------------------ filter and sort

    private void Rebuild(AnalysisSnapshot snapshot)
    {
        var changed = resort
                      || !ReferenceEquals(viewOf, snapshot)
                      || viewFilter != filter
                      || viewCategory != categoryFilter
                      || viewUsage != usageFilter
                      || viewAge != ageFilter
                      || viewSource != sourceFilter;

        if (!changed) return;

        viewOf = snapshot;
        viewFilter = filter;
        viewCategory = categoryFilter;
        viewUsage = usageFilter;
        viewAge = ageFilter;
        viewSource = sourceFilter;
        resort = false;

        view = new List<ModRecord>(snapshot.Mods.Count);

        foreach (var mod in snapshot.Mods)
            if (Matches(mod)) view.Add(mod);

        Sort();
    }

    private bool Matches(ModRecord mod)
    {
        if (categoryFilter > 0 && (int)mod.Category != categoryFilter - 1) return false;

        if (ageFilter > 0 && ageFilter <= ageChoices.Length
            && mod.Age != ageChoices[ageFilter - 1]) return false;

        // "In service" is the usage verdict rather than a count of enabled collections: a mod
        // enabled only in a collection assigned to nobody is switched on and still not in service.
        switch (usageFilter)
        {
            case 1 when mod.Usage != UnusedTier.Used: return false;
            case 2 when mod.Usage == UnusedTier.Used: return false;
            case 3 when mod.Usage != UnusedTier.DisabledEverywhere: return false;
            case 4 when mod.Usage != UnusedTier.OnlyInUnassigned: return false;
            case 5 when mod.Disk.Completeness == Completeness.Complete: return false;
            case 6 when !mod.Ipc.FullDefault: return false;
        }

        switch (sourceFilter)
        {
            case 1 when mod.Provenance.Recoverability != Recoverability.Gone: return false;
            case 2 when mod.Provenance.Recoverability != Recoverability.Findable: return false;
            case 3 when mod.Provenance.Recoverability != Recoverability.Linked: return false;
            case 4 when mod.Provenance.Recoverability != Recoverability.Managed: return false;
        }

        if (filter.Length == 0) return true;

        // Tags and the note are searched as well as the names. They are the user's own words for
        // what a mod is, so typing one of them and getting nothing back would be the search
        // ignoring the most deliberate thing in the library.
        if (Contains(mod.Name) || Contains(mod.Author) || Contains(mod.Directory)
            || Contains(mod.Note) || Contains(mod.Provenance.Source))
            return true;

        foreach (var tag in mod.Tags)
            if (Contains(tag)) return true;

        foreach (var tag in tags.For(mod.Directory))
            if (Contains(tag)) return true;

        return false;

        bool Contains(string value) =>
            value.Contains(filter, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Hands a sort the buttons asked for to the table. Only valid inside it, and before the read.
    /// </summary>
    //
    // Before ReadSortSpecs on purpose: this marks the specification dirty, so the read below picks
    // it up through exactly the same path as a click on the header, and the arrow lands on the
    // Added column. Nothing here sorts anything itself.
    private void ApplyPendingSort()
    {
        if (pendingSort is null) return;

        // ImGuiP rather than ImGui: setting a sort direction from code is part of imgui's internal
        // surface. Worth it for one reason - it is the same path a header click takes, so there is
        // one sort state instead of two, and the arrow cannot end up on a different column than
        // the rows are ordered by. If a future Dalamud drops it the build fails, which is the
        // failure worth having rather than a method missing at draw time.
        ImGuiP.TableSetColumnSortDirection(
            pendingSort.Value,
            pendingAscending ? ImGuiSortDirection.Ascending : ImGuiSortDirection.Descending,
            false);

        pendingSort = null;
    }

    /// <summary>
    /// Picks up a click on a column header. Only valid inside the table.
    /// </summary>
    private void ReadSortSpecs()
    {
        var specs = ImGui.TableGetSortSpecs();

        if (!specs.SpecsDirty) return;

        if (specs.SpecsCount > 0)
        {
            sortColumn = specs.Specs[0].ColumnIndex;
            sortAscending = specs.Specs[0].SortDirection != ImGuiSortDirection.Descending;
        }
        else
        {
            sortColumn = 0;
            sortAscending = true;
        }

        resort = true;
        specs.SpecsDirty = false;
    }

    /// <summary>Sorts by whichever column was last clicked.</summary>
    private void Sort()
    {
        var column = sortColumn;
        var ascending = sortAscending;

        Comparison<ModRecord> comparison = column switch
        {
            // Descending on the star puts favourites at the top, which is what clicking a column
            // of stars is asking for, so the bool is compared the other way round.
            0 => (a, b) => b.Favourite.CompareTo(a.Favourite),
            2 => (a, b) => Text(a.Author, b.Author),
            3 => (a, b) => Text(a.Disk.Meta.Version, b.Disk.Meta.Version),
            4 => (a, b) => Text(Categoriser.Label(a.Category) + a.Subcategory,
                                Categoriser.Label(b.Category) + b.Subcategory),

            // By how replaceable the mod is first, then by source name, so the column groups into
            // "gone for good", "findable", "linked" and "managed" blocks rather than alphabetically
            // across all four.
            5 => (a, b) =>
            {
                var order = b.Provenance.Recoverability.CompareTo(a.Provenance.Recoverability);

                return order != 0 ? order : Text(a.Provenance.Source, b.Provenance.Source);
            },
            6 => (a, b) => a.Disk.SizeOnDisk.CompareTo(b.Disk.SizeOnDisk),
            7 => (a, b) => a.EnabledInCount.CompareTo(b.EnabledInCount),
            AddedColumn => (a, b) => Nullable.Compare(a.Added, b.Added),
            9 => (a, b) => Text(a.Ipc.SortPath, b.Ipc.SortPath),
            _ => (a, b) => Text(a.Name, b.Name),
        };

        view.Sort((a, b) =>
        {
            // A mod with no date belongs at the bottom whichever way the column is pointing, so
            // this is decided before the direction is applied. Treating "no date" as 1970 would
            // bury the genuinely oldest mods under every dash in the library.
            if (column == AddedColumn)
            {
                if (a.Added is null && b.Added is null) return Text(a.Directory, b.Directory);
                if (a.Added is null) return 1;
                if (b.Added is null) return -1;
            }

            var result = comparison(a, b);

            // A stable tie-break on the folder name, which is unique, so equal rows do not shuffle
            // about between frames.
            if (result == 0) return Text(a.Directory, b.Directory);

            return ascending ? result : -result;
        });

        static int Text(string a, string b) => string.Compare(a, b, StringComparison.OrdinalIgnoreCase);
    }

    // ------------------------------------------------------------------ export

    private static void Export(AnalysisSnapshot snapshot)
    {
        var stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss");
        var dir = Storage.EnsureDir("reports");

        var markdown = System.IO.Path.Combine(dir, $"mods-{stamp}.md");
        var csv = System.IO.Path.Combine(dir, $"mods-{stamp}.csv");

        var wroteMarkdown = Storage.WriteAtomic(markdown, ReportWriter.Markdown(snapshot));
        var wroteCsv = Storage.WriteAtomic(csv, ReportWriter.Csv(snapshot));

        if (wroteMarkdown && wroteCsv) Svc.Chat.Print($"[TDMD] 已导出到 {dir}");
        else Svc.Chat.PrintError("[TDMD] 无法写入报告。详情见日志。");
    }
}
