using System;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility.Raii;
using ThoseDamnMods.Models;
using ThoseDamnMods.Services.Analysis;

namespace ThoseDamnMods.Windows.Tabs;

/// <summary>Everything that would not read, and the state of each data source.</summary>
//
// The health block at the top is the point of this tab. Several things this plugin depends on can
// be absent or unreadable - Penumbra's database, its changed-item payload, its config folder - and
// each failure degrades one feature rather than breaking the plugin. Somewhere has to say which.
public sealed class ProblemsTab
{
    private readonly AnalysisEngine engine;

    public ProblemsTab(AnalysisEngine engine) => this.engine = engine;

    public void Draw()
    {
        UiHelpers.Explainer(
            "插件各项数据的来源以及是否读取成功，然后是文件无法解析的模组。"
            + "此处列出的模组会被排除在所有比较之外，而不是被猜测处理，"
            + "因此绝不会被误判为其他模组的副本。");

        DrawHealth();

        var snapshot = engine.Current;

        if (snapshot is null) return;

        UiHelpers.SectionHeader(snapshot.Problems.Count == 0
            ? "无法读取的模组"
            : $"无法读取的模组（{snapshot.ModsWithProblems} 个模组中共 {snapshot.Problems.Count} 个问题）");

        if (snapshot.Problems.Count == 0)
        {
            UiHelpers.TextColoured(UiHelpers.Good,
                $"全部 {snapshot.Mods.Count} 个模组均读取正常。");
            return;
        }

        UiHelpers.TextColoured(UiHelpers.Muted,
            "此处列出的模组会被排除在副本比较之外，因为无法得知其完整文件集。"
            + "除此之外不会对它做任何处理。");

        ImGui.Spacing();

        const ImGuiTableFlags flags =
            ImGuiTableFlags.Borders | ImGuiTableFlags.RowBg | ImGuiTableFlags.ScrollY
            | ImGuiTableFlags.Resizable | ImGuiTableFlags.SizingStretchProp;

        using var table = ImRaii.Table("###problems", 3, flags, new Vector2(0, -1));
        if (!table) return;

        ImGui.TableSetupScrollFreeze(0, 1);
        ImGui.TableSetupColumn("模组文件夹", ImGuiTableColumnFlags.WidthStretch, 1.6f);
        ImGui.TableSetupColumn("文件", ImGuiTableColumnFlags.WidthStretch, 1.2f);
        ImGui.TableSetupColumn("问题", ImGuiTableColumnFlags.WidthStretch, 2.6f);
        ImGui.TableHeadersRow();

        foreach (var problem in snapshot.Problems)
        {
            ImGui.TableNextRow();

            ImGui.TableNextColumn();
            ImGui.TextUnformatted(problem.ModDirectory);

            ImGui.TableNextColumn();
            UiHelpers.Cell(problem.File);

            ImGui.TableNextColumn();
            UiHelpers.TextColoured(UiHelpers.Warn, problem.Message);
        }
    }

    private void DrawHealth()
    {
        UiHelpers.SectionHeader("数据来源");

        var snapshot = engine.Current;

        Row("Penumbra 的 API", snapshot is not null || engine.IsRunning,
            snapshot is null ? "尚未询问" : "收藏集、归档路径和变更项");

        Row("磁盘上的模组文件", snapshot is not null,
            snapshot is null ? "尚未读取" : $"{snapshot.ModRoot} 下的 {snapshot.Mods.Count} 个模组");

        Row("导入日期", snapshot?.HasImportDates ?? false,
            snapshot is null ? "尚未读取" : snapshot.ImportDateNote);

        if (snapshot is not null && snapshot.Local.NewestImport is not null)
        {
            Detail($"{snapshot.Mods.Count} 个模组中有 {snapshot.ModsWithImportDate} 个带日期，"
                 + $"最新的是 {Format.Date(snapshot.Local.NewestImport)}");

            // Penumbra keeps local data for every mod it has ever seen, so this number is usually
            // several times the library size. Worth saying, or it reads as a counting error.
            if (snapshot.Local.DocumentCount > snapshot.Mods.Count)
                Detail($"Penumbra 的数据库共保存 {snapshot.Local.DocumentCount} 条记录，"
                     + "包括你后来删除的模组");
        }

        if (snapshot?.Local.DatesLookLikeSeconds == true)
            Detail("该日期早得不可能是真实日期，说明数值以错误的单位读取 —— "
                 + "因此隐藏日期，而不是显示错误的值");

        Row("收藏集分配", snapshot?.CollectionFiles.Read ?? false,
            snapshot is null ? "尚未读取" : snapshot.CollectionFiles.Note);

        if (snapshot is not null && !snapshot.CollectionFiles.Read)
            Detail("缺少这些信息时，只在没有任何收藏集使用的收藏集里启用的模组"
                 + "仍会被算作在使用中，这是偏保守的错误方向");

        var strategy = Plugin.Config.ChangedItemsStrategy;

        Row("变更项图标", strategy is not ChangedItemsStrategy.Unreadable,
            strategy switch
            {
                ChangedItemsStrategy.Unprobed => "尚未确认；类型来自游戏路径",
                ChangedItemsStrategy.Unreadable =>
                    "无法读取 Penumbra 的返回数据；类型来自游戏路径，"
                    + "这对几乎所有情况都是准确的",
                _ => $"读取方式：{strategy}",
            });

        Row("修改权限", Plugin.Config.ProbeSatisfied,
            Plugin.Config.ProbeSatisfied
                ? "两个关键问题都已由探测确认"
                : "请运行 \"/tdmods probe\" —— 在那之前不会向 Penumbra 发送任何内容");

        ImGui.Spacing();
    }

    /// <summary>An indented note under the row above it.</summary>
    private static void Detail(string text)
    {
        ImGui.Dummy(new Vector2(ImGui.CalcTextSize("  ok  ").X, 0));
        ImGui.SameLine();
        UiHelpers.TextColoured(UiHelpers.Muted, text);
    }

    /// <summary>One source, whether it is working, and what it gives us when it is.</summary>
    private static void Row(string what, bool ok, string detail)
    {
        UiHelpers.TextColoured(ok ? UiHelpers.Good : UiHelpers.Warn, ok ? "  正常  " : " 注意 ");
        ImGui.SameLine();
        ImGui.TextUnformatted(what + ":");
        ImGui.SameLine();
        UiHelpers.TextColoured(UiHelpers.Muted, detail);
    }
}
