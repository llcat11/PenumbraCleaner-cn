using System;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility.Raii;
using ThoseDamnMods.Models;
using ThoseDamnMods.Services.Analysis;
using ThoseDamnMods.Services.Glamourer;

namespace ThoseDamnMods.Windows.Tabs;

/// <summary>Shows whether each Glamourer outfit has the mods it needs switched on.</summary>
public sealed class DesignsTab
{
    private readonly AnalysisEngine engine;
    private readonly DesignChecker checker;

    private string filter = "";
    private bool onlyTroubled = true;

    public DesignsTab(AnalysisEngine engine, DesignChecker checker)
    {
        this.engine = engine;
        this.checker = checker;
    }

    public void Draw()
    {
        var snapshot = engine.Current;

        if (snapshot is null)
        {
            UiHelpers.TextColoured(UiHelpers.Muted, "请先扫描模组库，这里就会有内容。");
            return;
        }

        checker.Tick(snapshot);

        UiHelpers.Explainer(
            "Glamourer 保存幻化设计，Penumbra 决定哪些模组处于启用状态。"
            + "这里检查两者是否一致：对每个幻化设计，检查实际生效的收藏集"
            + "是否包含该设计服装所需的模组。");

        var report = checker.Report;

        if (checker.Working)
        {
            UiHelpers.TextColoured(UiHelpers.Muted, "正在读取你的幻化设计……");
            return;
        }

        if (!report.Ran)
        {
            UiHelpers.TextColoured(UiHelpers.Muted, report.Note);
            return;
        }

        DrawSummary(report);

        ImGui.SetNextItemWidth(260);
        ImGui.InputTextWithHint("###designFilter", "搜索幻化设计", ref filter, 128);

        ImGui.SameLine();
        ImGui.Checkbox("只看值得注意的", ref onlyTroubled);

        if (ImGui.IsItemHovered())
            ImGui.SetTooltip(
                "当另一个收藏集比实际会用的收藏集更好地搭配了该设计，"
                + "或该设计明确指定的某个模组处于关闭状态时，这个幻化设计就值得注意。");

        ImGui.Separator();

        using var scroll = ImRaii.Child("###designList", Vector2.Zero, false);

        if (!scroll) return;

        var shown = 0;

        foreach (var check in report.Checks)
        {
            if (onlyTroubled && check.Fine) continue;
            if (!Matches(check)) continue;

            DrawOne(check);
            shown++;
        }

        if (shown == 0)
            UiHelpers.TextColoured(UiHelpers.Muted, onlyTroubled
                ? "没有需要注意的。每个幻化设计都能获得它所需的模组。"
                : "没有幻化设计符合该搜索条件。");
    }

    private bool Matches(DesignCheck check)
    {
        if (filter.Length == 0) return true;

        return check.DesignName.Contains(filter, StringComparison.OrdinalIgnoreCase)
            || check.CollectionName.Contains(filter, StringComparison.OrdinalIgnoreCase)
            || check.Character.Contains(filter, StringComparison.OrdinalIgnoreCase);
    }

    private static void DrawSummary(DesignReport report)
    {
        var troubled = report.Troubled;

        if (troubled == 0)
            UiHelpers.TextColoured(UiHelpers.Good,
                $"全部 {report.Checks.Count} 个幻化设计都能获得它们所需的模组。");
        else
            ImGui.TextUnformatted(
                $"已检查 {report.Checks.Count} 个幻化设计。{troubled} 个看起来是基于与实际使用的收藏集不同的收藏集制作的。");

        if (report.UnknownItems > 0)
        {
            UiHelpers.TextColoured(UiHelpers.Muted,
                $"{report.UnknownItems} 件物品无法查询，已跳过。");

            UiHelpers.HelpMarker(
                "Glamourer 会把少数物品（额外物品、部分武器）以打包数值而不是普通物品 ID 保存。"
                + "这些会被跳过而不是猜测，因此本检查对它们保持沉默，而不是给出错误结论。");
        }

        ImGui.Separator();
    }

    private static void DrawOne(DesignCheck check)
    {
        var colour = check.DeclaredButOff.Count > 0 ? UiHelpers.Bad
            : check.Better is not null ? UiHelpers.Warn
            : UiHelpers.Muted;

        var who = check.Character.Length > 0 ? $"  ·  {check.Character}" : "";

        using var node = ImRaii.TreeNode(
            $"{check.DesignName}{who}###design{check.DesignId}{check.Character}");

        ImGui.SameLine();
        UiHelpers.TextColoured(colour, check.Headline);

        if (!node) return;

        ImGui.TextUnformatted($"将使用收藏集 \"{check.CollectionName}\" —— {check.Because}。");

        if (check.Better is { } better)
            UiHelpers.TextColoured(UiHelpers.Warn,
                $"\"{better.CollectionName}\" 可以搭配 {better.Of} 件中的 {better.Covered} 件，"
                + $"而当前只有 {check.Covered} 件。");

        foreach (var named in check.DeclaredButOff)
            UiHelpers.TextColoured(UiHelpers.Bad,
                $"该幻化设计指定了模组 \"{named}\"，但它没有启用。");

        DrawPieces(check);
        DrawFits(check);

        ImGui.Spacing();
    }

    private static void DrawPieces(DesignCheck check)
    {
        if (check.Items.Count == 0)
        {
            UiHelpers.TextColoured(UiHelpers.Muted, "该幻化设计没有设置任何装备。");
            return;
        }

        using var table = ImRaii.Table($"###pieces{check.DesignId}{check.Character}", 3,
            ImGuiTableFlags.RowBg | ImGuiTableFlags.SizingStretchProp | ImGuiTableFlags.Borders);

        if (!table) return;

        ImGui.TableSetupColumn("部位", ImGuiTableColumnFlags.WidthFixed, 80);
        ImGui.TableSetupColumn("穿着", ImGuiTableColumnFlags.WidthStretch, 2);
        ImGui.TableSetupColumn("实际显示", ImGuiTableColumnFlags.WidthStretch, 2);
        ImGui.TableHeadersRow();

        foreach (var item in check.Items)
        {
            ImGui.TableNextRow();

            ImGui.TableNextColumn();
            UiHelpers.Cell(Slot(item.Slot));

            ImGui.TableNextColumn();
            UiHelpers.Cell(item.Label);

            ImGui.TableNextColumn();

            UiHelpers.TextColoured(Colour(item.Verdict), DesignMatcher.Label(item.Verdict));

            if (!ImGui.IsItemHovered()) continue;

            using var tip = ImRaii.Tooltip();

            if (item.EnabledHere.Count > 0)
                ImGui.TextUnformatted("在此启用：" + string.Join(", ", item.EnabledHere));

            if (item.OnInstead.Count > 0)
                ImGui.TextUnformatted("改为在以下收藏集启用：" + string.Join(", ", item.OnInstead));

            if (item.ModsThatChangeIt.Count > 0)
                ImGui.TextUnformatted(
                    $"你的模组库中有 {item.ModsThatChangeIt.Count} 个模组修改此模型"
                    + $"（套装 {item.SetId}）。");
            else
                ImGui.TextUnformatted("你的模组库中没有模组修改此模型。");
        }
    }

    /// <summary>The handful of collections that dress this outfit best, as a hint.</summary>
    private static void DrawFits(DesignCheck check)
    {
        if (check.Fits.Count == 0 || check.Items.Count == 0) return;

        var best = "";
        var shown = 0;

        foreach (var fit in check.Fits)
        {
            if (fit.Covered == 0 || shown == 3) break;

            best += (best.Length > 0 ? ",  " : "")
                  + $"{fit.CollectionName} {fit.Covered}/{fit.Of}";

            shown++;
        }

        if (shown == 0)
        {
            UiHelpers.TextColoured(UiHelpers.Muted,
                "你拥有的收藏集都没有为这些部位中的任何一件启用模组。");

            return;
        }

        UiHelpers.TextColoured(UiHelpers.Muted, "最匹配：" + best);
    }

    private static Vector4 Colour(ItemVerdict verdict) => verdict switch
    {
        ItemVerdict.Covered => UiHelpers.Good,
        ItemVerdict.Elsewhere => UiHelpers.Warn,
        ItemVerdict.Owned => UiHelpers.Muted,
        _ => UiHelpers.Muted,
    };

    /// <summary>Glamourer's slot names, in the words the game's own window uses.</summary>
    private static string Slot(string slot) => slot switch
    {
        "MainHand" => "主手",
        "OffHand" => "副手",
        "RFinger" => "右手戒指",
        "LFinger" => "左手戒指",
        _ => slot,
    };
}
