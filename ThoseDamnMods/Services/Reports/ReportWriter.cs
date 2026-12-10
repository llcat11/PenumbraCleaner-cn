using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using ThoseDamnMods.Models;
using ThoseDamnMods.Services.Analysis;

namespace ThoseDamnMods.Services.Reports;

/// <summary>Turns a snapshot into markdown to read or CSV to open in a spreadsheet.</summary>
//
// Pure: snapshot in, string out, so the exact output is tested rather than eyeballed.
public static class ReportWriter
{
    /// <summary>A summary to read, with the counts and the lists that need acting on.</summary>
    public static string Markdown(AnalysisSnapshot snapshot)
    {
        var sb = new StringBuilder();

        sb.AppendLine("# Penumbra 模组库报告");
        sb.AppendLine();
        sb.AppendLine($"生成时间 {snapshot.TakenAt.ToLocalTime():yyyy-MM-dd HH:mm}  ");
        sb.AppendLine($"模组目录：`{snapshot.ModRoot}`");
        sb.AppendLine();

        sb.AppendLine("## 概要");
        sb.AppendLine();
        sb.AppendLine($"- **{snapshot.Mods.Count}** 个模组，磁盘占用 **{Format.Bytes(snapshot.TotalSizeOnDisk)}**");
        sb.AppendLine($"- **{snapshot.Collections.Count}** 个收藏集");

        var usage = snapshot.Usage;

        sb.AppendLine($"- **{usage.DisabledEverywhere}** 个模组在所有收藏集中都已关闭"
                    + $"（{Format.Bytes(usage.DisabledBytes)}）");

        if (usage.OnlyInUnassigned > 0)
            sb.AppendLine($"- 另有 **{usage.OnlyInUnassigned}** 个仅在未分配给任何人的收藏集中启用"
                        + $"（{Format.Bytes(usage.UnassignedBytes)}）");

        if (!snapshot.CollectionFiles.Read)
            sb.AppendLine($"- 收藏集分配不可用，因此无法归入第二层判定："
                        + $"{snapshot.CollectionFiles.Note}");

        if (snapshot.JunkFolders.Count > 0)
            sb.AppendLine($"- 模组目录中有 **{snapshot.JunkFolders.Count}** 个文件夹"
                        + "不是模组，Penumbra 会忽略它们");

        if (snapshot.ModsWithProblems > 0)
            sb.AppendLine($"- **{snapshot.ModsWithProblems}** 个模组无法完整读取");

        if (!snapshot.HasImportDates)
            sb.AppendLine($"- 导入日期不可用：{snapshot.ImportDateNote}");

        var duplicates = snapshot.Duplicates;

        if (duplicates.GroupCount > 0)
            sb.AppendLine($"- **{duplicates.GroupCount}** 组副本，未保留项共占用"
                        + $" **{Format.Bytes(duplicates.ReclaimableBytes)}**");

        sb.AppendLine();

        AppendCategories(sb, snapshot);
        AppendAuthors(sb, snapshot);
        AppendAges(sb, snapshot);
        AppendCollections(sb, snapshot);
        AppendUnused(sb, snapshot, UnusedTier.DisabledEverywhere,
            "在所有收藏集中都已关闭",
            "Penumbra 报告这些模组未在任何收藏集中启用。按大小降序排列。"
            + "这里没有改动任何内容。");
        AppendUnused(sb, snapshot, UnusedTier.OnlyInUnassigned,
            "已启用，但仅在无人使用的位置",
            "已启用，但仅在未分配给任何人的收藏集中，且没有已分配的"
            + "收藏集继承自它，因此游戏永远不会加载。未分配的收藏集"
            + "也可能只是你切换角色时使用的，请仔细阅读原因。");
        AppendDuplicates(sb, snapshot);
        AppendJunk(sb, snapshot);
        AppendProblems(sb, snapshot);

        return sb.ToString();
    }

    /// <summary>
    /// The three detectors' findings, each said with the confidence it has earned.
    /// </summary>
    //
    // The keeper is marked and the reasoning is printed, because this file is what somebody reads
    // away from the plugin - possibly before deleting something - and a list of folder names with
    // no indication of which was compared how would be worse than no report at all.
    private static void AppendDuplicates(StringBuilder sb, AnalysisSnapshot snapshot)
    {
        var report = snapshot.Duplicates;

        if (report.GroupCount == 0)
        {
            sb.AppendLine("## 副本");
            sb.AppendLine();
            sb.AppendLine("这里没有任何内容看起来是其他内容的副本。");
            sb.AppendLine();

            return;
        }

        sb.AppendLine("## 副本");
        sb.AppendLine();

        sb.AppendLine(report.FilesHashed == 0
            ? "未读取任何文件即完成查找：没有内容同时共享文件集合和大小向量，"
            + "因此无需比较字节。"
            : $"读取了 {report.FilesHashed} 个文件，共 {Format.Bytes(report.BytesHashed)}"
            + (report.FromCache > 0
                ? $"，其中 {report.FromCache} 个模组直接使用了缓存。"
                : "."));

        if (report.Incomplete > 0)
            sb.AppendLine($"{report.Incomplete} 个模组因部分文件无法读取而被排除在所有比较之外。"
                        + "");

        sb.AppendLine();

        AppendGroups(sb, "逐字节相同的文件", report.Identical,
            "比较覆盖每个组的所有选项，并纳入文件替换和元数据修改。"
            + "这是关于内容的结论。");

        AppendGroups(sb, "旧版本", report.Superseded,
            "按名称和作者匹配。仅比较了版本标签，因此文件可能在"
            + "版本号未体现的方面存在差异。");

        AppendGroups(sb, "已被覆盖", report.Redundant,
            "在所有收藏集中都已关闭，且它们改动的每个游戏路径也由一个已启用、"
            + "且改动更多的模组改动。路径子集并不能证明"
            + "字节完全一致。");
    }

    private static void AppendGroups(
        StringBuilder sb, string heading, List<DuplicateGroup> groups, string caveat)
    {
        if (groups.Count == 0) return;

        sb.AppendLine($"### {heading} ({groups.Count})");
        sb.AppendLine();
        sb.AppendLine(caveat);
        sb.AppendLine();

        foreach (var group in groups)
        {
            sb.AppendLine($"**{Format.MarkdownCell(group.Key)}** —— "
                        + $"未保留项共 {Format.Bytes(group.ReclaimableBytes)}"
                        + (group.Confidence == ContentConfidence.DifferentContent
                            ? "  ·  共有文件大小不同，因此内容并不相同"
                            : ""));

            sb.AppendLine();

            foreach (var member in group.Members)
                sb.AppendLine($"- {(member.Keeper ? "**保留**" : "副本")} "
                            + $"`{Format.MarkdownCell(member.Directory)}` — "
                            + $"{Format.Bytes(member.SizeOnDisk)}, "
                            + (member.EnabledInCount > 0
                                ? $"在 {member.EnabledInCount} 个收藏集中启用"
                                : "未在任何地方启用")
                            + $" —— {Format.MarkdownCell(member.Note)}");

            sb.AppendLine();
        }
    }

    private static void AppendCategories(StringBuilder sb, AnalysisSnapshot snapshot)
    {
        var counts = new Dictionary<string, int>(StringComparer.Ordinal);
        var sizes = new Dictionary<string, long>(StringComparer.Ordinal);

        foreach (var mod in snapshot.Mods)
        {
            var label = Categoriser.Label(mod.Category);

            counts[label] = counts.GetValueOrDefault(label) + 1;
            sizes[label] = sizes.GetValueOrDefault(label) + mod.Disk.SizeOnDisk;
        }

        sb.AppendLine("## 按类型");
        sb.AppendLine();
        sb.AppendLine("| 类型 | 模组数 | 大小 |");
        sb.AppendLine("|---|---:|---:|");

        foreach (var pair in Ranked(counts))
            sb.AppendLine($"| {Format.MarkdownCell(pair.Key)} | {pair.Value} "
                        + $"| {Format.Bytes(sizes.GetValueOrDefault(pair.Key))} |");

        sb.AppendLine();
    }

    private static void AppendAuthors(StringBuilder sb, AnalysisSnapshot snapshot)
    {
        var counts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

        foreach (var mod in snapshot.Mods)
        {
            var author = string.IsNullOrWhiteSpace(mod.Author) ? "（无作者）" : mod.Author;

            counts[author] = counts.GetValueOrDefault(author) + 1;
        }

        sb.AppendLine($"## 按作者（共 {counts.Count} 位）");
        sb.AppendLine();
        sb.AppendLine("模组数量最多的二十位。");
        sb.AppendLine();
        sb.AppendLine("| 作者 | 模组数 |");
        sb.AppendLine("|---|---:|");

        var shown = 0;

        foreach (var pair in Ranked(counts))
        {
            if (shown++ >= 20) break;

            sb.AppendLine($"| {Format.MarkdownCell(pair.Key)} | {pair.Value} |");
        }

        sb.AppendLine();
    }

    /// <summary>How the library spreads over time, which says whether the dates are worth trusting.</summary>
    private static void AppendAges(StringBuilder sb, AnalysisSnapshot snapshot)
    {
        if (!snapshot.HasImportDates)
        {
            sb.AppendLine("## 按时间");
            sb.AppendLine();
            sb.AppendLine($"不可用：{snapshot.ImportDateNote}。");
            sb.AppendLine();
            return;
        }

        sb.AppendLine("## 按时间");
        sb.AppendLine();
        sb.AppendLine("依据 Penumbra 自己的导入日期；若没有，则回退到模组文件最后"
                    + "修改的时间。");
        sb.AppendLine();
        sb.AppendLine("| 时间 | 模组数 |");
        sb.AppendLine("|---|---:|");

        foreach (var pair in AgeBuckets.Tally(snapshot.Mods))
            sb.AppendLine($"| {AgeBuckets.Label(pair.Key)} | {pair.Value} |");

        sb.AppendLine();
    }

    /// <summary>Which collections the game loads, which it ignores, and what each holds.</summary>
    private static void AppendCollections(StringBuilder sb, AnalysisSnapshot snapshot)
    {
        if (!snapshot.CollectionFiles.Read) return;

        sb.AppendLine($"## 收藏集（{snapshot.CollectionFiles.Collections.Count}）");
        sb.AppendLine();
        sb.AppendLine("未分配给任何人的收藏集不起作用，无论其中启用了多少"
                    + "模组。下方第二层未使用判定正是基于这一点。");
        sb.AppendLine();
        sb.AppendLine("| 收藏集 | 使用状态 | 启用模组数 |");
        sb.AppendLine("|---|---|---:|");

        foreach (var pair in snapshot.CollectionFiles.Collections)
        {
            var use = snapshot.CollectionReach.GetValueOrDefault(pair.Key, CollectionUse.Unassigned);

            var state = use switch
            {
                CollectionUse.Assigned => "已分配",
                CollectionUse.InheritedByAssigned => "被已分配的收藏集继承",
                CollectionUse.SelectedInPenumbra => "在 Penumbra 中打开，但未分配给任何人",
                _ => "无人使用",
            };

            var name = snapshot.Collections.GetValueOrDefault(pair.Key, "");

            if (name.Length == 0) name = pair.Value.Name;

            sb.AppendLine($"| {Format.MarkdownCell(name)} | {state} "
                        + $"| {pair.Value.EnabledMods.Count} |");
        }

        sb.AppendLine();
    }

    private static void AppendUnused(
        StringBuilder sb,
        AnalysisSnapshot snapshot,
        UnusedTier tier,
        string heading,
        string explanation)
    {
        var unused = new List<ModRecord>();

        foreach (var mod in snapshot.Mods)
            if (mod.Usage == tier) unused.Add(mod);

        if (unused.Count == 0) return;

        unused.Sort((a, b) => b.Disk.SizeOnDisk.CompareTo(a.Disk.SizeOnDisk));

        long reclaimable = 0;

        foreach (var mod in unused) reclaimable += mod.Disk.SizeOnDisk;

        sb.AppendLine($"## {heading}（{unused.Count} 个模组，{Format.Bytes(reclaimable)}）");
        sb.AppendLine();
        sb.AppendLine(explanation);
        sb.AppendLine();
        sb.AppendLine("| 模组 | 作者 | 类型 | 添加时间 | 大小 | 原因 | 文件夹 |");
        sb.AppendLine("|---|---|---|---|---:|---|---|");

        foreach (var mod in unused)
            sb.AppendLine($"| {Format.MarkdownCell(mod.Name)} "
                        + $"| {Format.MarkdownCell(mod.Author)} "
                        + $"| {Format.MarkdownCell(Describe(mod))} "
                        + $"| {Format.Date(mod.Added)} "
                        + $"| {Format.Bytes(mod.Disk.SizeOnDisk)} "
                        + $"| {Format.MarkdownCell(mod.UsageReason)} "
                        + $"| `{Format.MarkdownCell(mod.Directory)}` |");

        sb.AppendLine();
    }

    private static void AppendJunk(StringBuilder sb, AnalysisSnapshot snapshot)
    {
        if (snapshot.JunkFolders.Count == 0) return;

        sb.AppendLine($"## 非模组文件夹（{snapshot.JunkFolders.Count}）");
        sb.AppendLine();
        sb.AppendLine("模组目录中没有 `meta.json` 的文件夹。Penumbra 会完全忽略它们，"
                    + "因此它们只是占用空间而毫无作用。");
        sb.AppendLine();

        foreach (var folder in snapshot.JunkFolders)
            sb.AppendLine($"- `{Format.MarkdownCell(folder)}`");

        sb.AppendLine();
    }

    private static void AppendProblems(StringBuilder sb, AnalysisSnapshot snapshot)
    {
        if (snapshot.Problems.Count == 0) return;

        sb.AppendLine($"## 问题（{snapshot.Problems.Count}）");
        sb.AppendLine();
        sb.AppendLine("| 模组 | 文件 | 问题 |");
        sb.AppendLine("|---|---|---|");

        var shown = 0;

        foreach (var problem in snapshot.Problems)
        {
            if (shown++ >= 200)
            {
                sb.AppendLine($"| … | … | 还有 {snapshot.Problems.Count - 200} 项 |");
                break;
            }

            sb.AppendLine($"| `{Format.MarkdownCell(problem.ModDirectory)}` "
                        + $"| `{Format.MarkdownCell(problem.File)}` "
                        + $"| {Format.MarkdownCell(problem.Message)} |");
        }

        sb.AppendLine();
    }

    /// <summary>One row per mod, with everything, for sorting and filtering elsewhere.</summary>
    public static string Csv(AnalysisSnapshot snapshot)
    {
        var sb = new StringBuilder();

        sb.AppendLine("Folder,Name,Author,Version,Type,Subtype,Added,AddedIsImportDate,Age,"
                    + "Usage,UsageReason,SizeBytes,Files,GamePaths,Groups,EnabledInCollections,"
                    + "TotalCollections,SortPath,AtDefaultPath,DefaultName,Completeness,Website,"
                    + "Tags,CopyOf,CopyKind");

        // Which mod each copy would be kept in favour of, so the spreadsheet can be sorted by it
        // without having to read the markdown alongside.
        var copies = new Dictionary<string, (string Keeper, DuplicateKind Kind)>(
            StringComparer.OrdinalIgnoreCase);

        foreach (var group in snapshot.Duplicates.All())
        {
            if (group.Members.Count == 0) continue;

            var keeper = group.Members[0].Directory;

            foreach (var member in group.Members)
                if (!member.Keeper)
                    copies.TryAdd(member.Directory, (keeper, group.Kind));
        }

        foreach (var mod in snapshot.Mods)
        {
            sb.Append(Format.Csv(mod.Directory)).Append(',');
            sb.Append(Format.Csv(mod.Name)).Append(',');
            sb.Append(Format.Csv(mod.Author)).Append(',');
            sb.Append(Format.Csv(mod.Disk.Meta.Version)).Append(',');
            sb.Append(Format.Csv(Categoriser.Label(mod.Category))).Append(',');
            sb.Append(Format.Csv(mod.Subcategory)).Append(',');
            sb.Append(Format.Csv(mod.Added?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) ?? ""))
              .Append(',');
            sb.Append(mod.AddedIsImportDate ? "yes" : "no").Append(',');
            sb.Append(Format.Csv(AgeBuckets.Label(mod.Age))).Append(',');
            sb.Append(Format.Csv(mod.Usage.ToString())).Append(',');
            sb.Append(Format.Csv(mod.UsageReason)).Append(',');
            sb.Append(mod.Disk.SizeOnDisk.ToString(CultureInfo.InvariantCulture)).Append(',');
            sb.Append(mod.Disk.FileCount.ToString(CultureInfo.InvariantCulture)).Append(',');
            sb.Append(mod.Disk.GamePaths.Count.ToString(CultureInfo.InvariantCulture)).Append(',');
            sb.Append(mod.Disk.Groups.Count.ToString(CultureInfo.InvariantCulture)).Append(',');
            sb.Append(mod.EnabledInCount.ToString(CultureInfo.InvariantCulture)).Append(',');
            sb.Append(snapshot.Collections.Count.ToString(CultureInfo.InvariantCulture)).Append(',');
            sb.Append(Format.Csv(mod.Ipc.SortPath)).Append(',');
            sb.Append(mod.Ipc.FullDefault ? "yes" : "no").Append(',');
            sb.Append(mod.Ipc.NameDefault ? "yes" : "no").Append(',');
            sb.Append(Format.Csv(mod.Disk.Completeness.ToString())).Append(',');
            sb.Append(Format.Csv(mod.Disk.Meta.Website)).Append(',');
            sb.Append(Format.Csv(string.Join("; ", mod.Disk.Meta.ModTags))).Append(',');

            var copy = copies.TryGetValue(mod.Directory, out var of)
                ? (of.Keeper, of.Kind.ToString())
                : ("", "");

            sb.Append(Format.Csv(copy.Item1)).Append(',');
            sb.Append(Format.Csv(copy.Item2));
            sb.AppendLine();
        }

        return sb.ToString();
    }

    private static string Describe(ModRecord mod) =>
        mod.Subcategory.Length > 0
            ? Categoriser.Label(mod.Category) + " / " + mod.Subcategory
            : Categoriser.Label(mod.Category);

    private static List<KeyValuePair<string, int>> Ranked(Dictionary<string, int> counts)
    {
        var ranked = new List<KeyValuePair<string, int>>(counts);

        ranked.Sort((a, b) => b.Value != a.Value
            ? b.Value.CompareTo(a.Value)
            : string.CompareOrdinal(a.Key, b.Key));

        return ranked;
    }
}
