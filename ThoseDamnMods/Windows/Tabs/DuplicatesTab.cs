using System;
using System.Collections.Generic;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility.Raii;
using ThoseDamnMods.Models;
using ThoseDamnMods.Services;
using ThoseDamnMods.Services.Analysis;
using ThoseDamnMods.Services.Penumbra;

namespace ThoseDamnMods.Windows.Tabs;

/// <summary>Three kinds of copy, each as a card saying what was compared and what it proves.</summary>
//
// The three detectors answer different questions and deserve different amounts of trust, so they are
// never mixed into one list. Identical file sets are a fact about bytes. Superseded versions are a
// claim by the mod's author, read off a label. Redundant-by-coverage is an inference about what one
// mod covers of another, and a path subset does not prove the content matches.
//
// So every card says which of the three it is, what was actually compared, and what that leaves
// unknown. Rows this plugin is not sure about are not pre-selected, however much space they would
// save - the whole feature is worth nothing if it talks somebody into deleting the mod that worked.
public sealed class DuplicatesTab
{
    private readonly AnalysisEngine engine;
    private readonly PenumbraIpc penumbra;

    private string filter = "";
    private bool showInUse = true;

    public DuplicatesTab(AnalysisEngine engine, PenumbraIpc penumbra)
    {
        this.engine = engine;
        this.penumbra = penumbra;
    }

    public void Draw()
    {
        var snapshot = engine.Current;

        if (snapshot is null)
        {
            UiHelpers.TextColoured(UiHelpers.Muted,
                "还没有扫描过。扫描模组库后这里就会有内容。");
            return;
        }

        UiHelpers.Explainer(
            "三种副本：同一批文件出现两次、同一个模组的两个版本，以及一个模组完全包含在另一个模组中。"
            + "每组都会指出应保留哪一个，并说明匹配的确信程度 —— 标记为“文件不同”的组永远不会预先勾选。");

        var report = snapshot.Duplicates;

        DrawSummary(report);

        ImGui.SetNextItemWidth(260);
        ImGui.InputTextWithHint("###dupefilter", "名称、作者或文件夹", ref filter, 128);

        ImGui.SameLine();
        ImGui.Checkbox("包含有内容在被使用的组", ref showInUse);

        UiHelpers.HelpMarker(
            "在收藏集中启用的副本仍然是副本，但对它操作会改变该收藏集加载的内容。"
            + "这类组会带警告显示且永不预先勾选；此选项会把它们完全隐藏。");

        ImGui.SameLine();
        UiHelpers.TextColoured(UiHelpers.Muted, "右键点击模组可在 Penumbra 中打开");

        using var child = ImRaii.Child("###dupebody", Vector2.Zero, false);

        if (!child) return;

        DrawSection(
            $"完全相同的文件 ({report.Identical.Count})",
            "每个组的每个选项都逐字节比较，并计入元数据修改。"
            + "这是关于内容的事实，而不是根据名称做出的猜测。",
            report.Identical);

        DrawSection(
            $"旧版本 ({report.Superseded.Count})",
            "按名称和作者匹配，且包含多个版本。只比较了标签 —— 文件可能在版本号未体现的地方存在差异。",
            report.Superseded);

        DrawSection(
            $"已被覆盖 ({report.Redundant.Count})",
            "在所有收藏集里都关闭，且它们改动的每条游戏路径都同时被某个已启用且改动更多的模组覆盖。"
            + "比较的是触碰的文件和文件大小，所以“已覆盖”不等于“完全相同”。",
            report.Redundant);

        if (report.GroupCount == 0)
            UiHelpers.TextColoured(UiHelpers.Good,
                "没有任何模组看起来是其他模组的副本。这是个好结果。");
    }

    // ------------------------------------------------------------------ the summary

    private void DrawSummary(DuplicateReport report)
    {
        if (!Plugin.Config.FindDuplicates)
            UiHelpers.TextColoured(UiHelpers.Warn,
                "文件内容比较已在设置中关闭，因此只显示两种无需读取文件内容的检测结果。");

        ImGui.TextUnformatted(
            $"{report.GroupCount} 组  ·  副本共占用 {Format.Bytes(report.ReclaimableBytes)}");

        ImGui.SameLine();

        UiHelpers.TextColoured(UiHelpers.Muted, report.FilesHashed == 0
            ? "·  无需读取任何文件"
            : $"·  读取了 {report.FilesHashed} 个文件，{Format.Bytes(report.BytesHashed)}");

        if (report.FromCache > 0)
        {
            ImGui.SameLine();
            UiHelpers.TextColoured(UiHelpers.Muted, $"·  {report.FromCache} 个来自缓存");

            UiHelpers.HelpMarker(
                "自上次比较以来文件未变的模组不会再次读取。这正是重新扫描很快的原因。");
        }

        if (report.Incomplete > 0)
        {
            ImGui.SameLine();
            UiHelpers.TextColoured(UiHelpers.Warn, $"·  {report.Incomplete} 个被排除");

            UiHelpers.HelpMarker(
                "这些模组有部分文件无法读取。无法得知完整文件集时，"
                + "既不能判定它是某个模组的副本，也不能判定它覆盖了别的模组，"
                + "因此会被排除在此处所有比较之外。“问题”标签页有具体原因。");
        }

        ImGui.Separator();
    }

    // ------------------------------------------------------------------ the sections

    private void DrawSection(string label, string explanation, List<DuplicateGroup> groups)
    {
        var shown = Visible(groups);

        using var header = ImRaii.TreeNode(label + "###section" + label,
            ImGuiTreeNodeFlags.DefaultOpen | ImGuiTreeNodeFlags.SpanFullWidth);

        if (!header) return;

        UiHelpers.TextColoured(UiHelpers.Muted, explanation);

        if (shown.Count == 0)
        {
            UiHelpers.TextColoured(UiHelpers.Muted, groups.Count == 0
                ? "    没有"
                : $"    {groups.Count} 组，全部被筛选条件隐藏");

            return;
        }

        foreach (var group in shown) DrawGroup(group);
    }

    private List<DuplicateGroup> Visible(List<DuplicateGroup> groups)
    {
        var shown = new List<DuplicateGroup>();

        foreach (var group in groups)
        {
            if (!showInUse && group.TouchesSomethingInUse) continue;
            if (!Matches(group)) continue;

            shown.Add(group);
        }

        return shown;
    }

    private bool Matches(DuplicateGroup group)
    {
        if (filter.Length == 0) return true;

        foreach (var member in group.Members)
            if (Has(member.Name) || Has(member.Author) || Has(member.Directory)) return true;

        return false;

        bool Has(string value) =>
            value.Length > 0 && value.Contains(filter, StringComparison.OrdinalIgnoreCase);
    }

    // ------------------------------------------------------------------ one card

    private void DrawGroup(DuplicateGroup group)
    {
        using var card = ImRaii.Child(
            "###group" + group.Kind + group.Members[0].Directory,
            new Vector2(0, ImGui.GetTextLineHeightWithSpacing() * (group.Members.Count + 3.4f)),
            true);

        if (!card) return;

        UiHelpers.TextColoured(UiHelpers.Accent, group.Key);

        ImGui.SameLine();
        UiHelpers.TextColoured(UiHelpers.Muted,
            $"·  {group.Members.Count} 个副本  ·  未保留的副本占 {Format.Bytes(group.ReclaimableBytes)}");

        if (group.Confidence == ContentConfidence.DifferentContent)
        {
            ImGui.SameLine();
            UiHelpers.TextColoured(UiHelpers.Bad, "·  文件不同");
        }

        UiHelpers.TextColoured(UiHelpers.Muted, group.Why);

        DrawMembers(group);
    }

    private void DrawMembers(DuplicateGroup group)
    {
        const ImGuiTableFlags flags =
            ImGuiTableFlags.RowBg | ImGuiTableFlags.SizingStretchProp | ImGuiTableFlags.NoSavedSettings;

        using var table = ImRaii.Table("###members" + group.Members[0].Directory, 7, flags);

        if (!table) return;

        ImGui.TableSetupColumn("##tick", ImGuiTableColumnFlags.WidthFixed, 26);
        ImGui.TableSetupColumn("##keep", ImGuiTableColumnFlags.WidthFixed, 52);
        ImGui.TableSetupColumn("模组", ImGuiTableColumnFlags.WidthStretch, 2.2f);
        ImGui.TableSetupColumn("版本", ImGuiTableColumnFlags.WidthFixed, 70);
        ImGui.TableSetupColumn("大小", ImGuiTableColumnFlags.WidthFixed, 80);
        ImGui.TableSetupColumn("启用数", ImGuiTableColumnFlags.WidthFixed, 56);
        ImGui.TableSetupColumn("说明", ImGuiTableColumnFlags.WidthStretch, 2.6f);

        foreach (var member in group.Members) DrawMember(group, member);
    }

    private void DrawMember(DuplicateGroup group, DuplicateMember member)
    {
        ImGui.TableNextRow();
        ImGui.TableNextColumn();

        if (member.Keeper)
        {
            UiHelpers.TextColoured(UiHelpers.Good, "=");

            if (ImGui.IsItemHovered()) ImGui.SetTooltip("保留这一个。");
        }
        else
        {
            var ticked = member.Selected;

            if (ImGui.Checkbox("###pick" + member.Directory, ref ticked)) member.Selected = ticked;

            if (ImGui.IsItemHovered())
                ImGui.SetTooltip(member.EnabledInCount > 0
                    ? "注意：有收藏集启用了这一个。"
                    : "没有任何收藏集启用这一个。");
        }

        ImGui.TableNextColumn();

        // Which one to keep is a suggestion. Somebody who knows their library may disagree, and
        // the only honest answer is to let them say so rather than argue in a tooltip.
        if (!member.Keeper && ImGui.SmallButton("保留###keep" + member.Directory))
            Promote(group, member);

        if (!member.Keeper && ImGui.IsItemHovered())
            ImGui.SetTooltip("改为保留这一个，并把其他的列为候选。");

        ImGui.TableNextColumn();
        UiHelpers.Cell(member.Name);

        if (ImGui.IsItemHovered()) ImGui.SetTooltip(Tooltip(member));

        if (ImGui.IsItemClicked(ImGuiMouseButton.Right)) penumbra.OpenModInPenumbra(member.Directory);

        ImGui.TableNextColumn();
        UiHelpers.Cell(member.Version.Length > 0 ? member.Version : "—");

        ImGui.TableNextColumn();
        UiHelpers.SizeCell(member.SizeOnDisk);

        ImGui.TableNextColumn();

        if (member.EnabledInCount > 0)
            UiHelpers.TextColoured(UiHelpers.Warn, member.EnabledInCount.ToString());
        else
            UiHelpers.TextColoured(UiHelpers.Muted, "—");

        ImGui.TableNextColumn();
        UiHelpers.TextColoured(
            member.Keeper ? UiHelpers.Good : UiHelpers.Muted, member.Note);
    }

    /// <summary>Makes this member the keeper and re-offers the rest.</summary>
    //
    // Re-deciding the selections rather than only moving the marker: the old keeper has just
    // become a candidate, and leaving it unticked while the new one stays ticked would mean the
    // ticks no longer say what they appear to say.
    private static void Promote(DuplicateGroup group, DuplicateMember chosen)
    {
        foreach (var member in group.Members)
        {
            member.Keeper = ReferenceEquals(member, chosen);

            member.Selected = !member.Keeper
                              && member.EnabledInCount == 0
                              && group.Confidence != ContentConfidence.DifferentContent;
        }
    }

    private static string Tooltip(DuplicateMember member)
    {
        var lines = new List<string>
        {
            "文件夹：" + member.Directory,
            member.Author.Length > 0 ? "作者：" + member.Author : "未注明作者",
            $"{member.FileCount} 个文件，{Format.Bytes(member.SizeOnDisk)}",
            "导入于 " + Format.Date(member.Added),
        };

        if (member.EnabledInCount > 0)
            lines.Add($"在 {member.EnabledInCount} 个收藏集中启用");

        lines.Add("右键点击可在 Penumbra 中打开");

        return string.Join("\n", lines);
    }
}
