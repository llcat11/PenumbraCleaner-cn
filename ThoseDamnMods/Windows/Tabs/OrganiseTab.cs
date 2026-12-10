using System;
using System.Collections.Generic;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility.Raii;
using ThoseDamnMods.Models;
using ThoseDamnMods.Services;
using ThoseDamnMods.Services.Analysis;
using ThoseDamnMods.Services.Organise;

namespace ThoseDamnMods.Windows.Tabs;

/// <summary>Pick a scheme, read the diff, apply it, or put the layout back.</summary>
//
// Penumbra's tree gives every mod exactly one path, so the four schemes are alternatives and not
// layers. Applying one replaces whatever arrangement was there, which is why a snapshot of the
// whole library is written first and why switching schemes offers to restore before re-filing.
public sealed class OrganiseTab
{
    private readonly AnalysisEngine engine;
    private readonly Organiser organiser;
    private readonly PreviewDiff diff = new();

    private int snapshotChoice;
    private List<PathSnapshot> snapshots = [];
    private bool snapshotsLoaded;

    /// <summary>The folder a plan is scoped to, or empty for the whole library.</summary>
    //
    // Deliberately not persisted. A scope is a decision about one afternoon's tidying, and a
    // plugin that silently remembered "only outfits" from last week would present a plan covering
    // a fifth of the library as if it covered all of it.
    private string onlyFolder = "";

    /// <summary>Why the two API facts could not be confirmed, set when a preview is built.</summary>
    private string settleTrouble = "";

    private AnalysisSnapshot? foldersFrom;
    private List<string> folders = [""];
    private string[] folderLabels = ["整个模组库"];

    public OrganiseTab(AnalysisEngine engine, Organiser organiser)
    {
        this.engine = engine;
        this.organiser = organiser;
    }

    public void Draw()
    {
        var snapshot = engine.Current;

        if (snapshot is null)
        {
            UiHelpers.TextColoured(UiHelpers.Muted,
                "还没有扫描过。扫描模组库后即可使用整理方案。");
            return;
        }

        UiHelpers.Explainer(
            "把 Penumbra 的模组列表按作者、类型、获取时间或使用的收藏集整理进文件夹。"
            + "一次只能使用一种方案。所有移动都会先预览，一个按钮就能还原整个布局。");

        if (organiser.IsApplying)
        {
            DrawApplying();
            return;
        }

        DrawSchemePicker(snapshot);
        DrawResult();

        var plan = organiser.Plan;

        if (plan is null)
        {
            DrawRestoreSection(snapshot);
            return;
        }

        UiHelpers.SectionHeader(plan.IsRestore
            ? $"正在还原布局：{plan.Label}"
            : $"预览：{plan.Label}");

        diff.Draw(plan, editable: true);

        DrawApplyRow(snapshot, plan);
    }

    // ------------------------------------------------------------------ choosing

    private void DrawSchemePicker(AnalysisSnapshot snapshot)
    {
        var active = Plugin.Config.ActiveScheme;
        var context = BuildContext(snapshot);

        foreach (var scheme in Enum.GetValues<SortScheme>())
        {
            var available = SortSchemes.Availability(scheme, context);
            var chosen = active == scheme;

            using (ImRaii.Disabled(!available.Available))
            {
                if (ImGui.RadioButton(SortSchemes.Label(scheme) + "###scheme" + scheme, chosen)
                    && available.Available)
                {
                    Plugin.Config.ActiveScheme = scheme;
                    Plugin.Config.Save();
                    organiser.Discard();
                }
            }

            if (ImGui.IsItemHovered())
                ImGui.SetTooltip(available.Available
                    ? SortSchemes.Describe(scheme)
                    : available.Why);

            ImGui.SameLine();
        }

        ImGui.NewLine();

        UiHelpers.TextColoured(UiHelpers.Muted, SortSchemes.Describe(Plugin.Config.ActiveScheme));

        ImGui.Spacing();

        var refile = Plugin.Config.RefileManuallyOrganised;

        if (ImGui.Checkbox("重新归档我自己整理过的模组", ref refile))
        {
            Plugin.Config.RefileManuallyOrganised = refile;
            Plugin.Config.Save();
            organiser.Discard();
        }

        UiHelpers.HelpMarker(
            "Penumbra 会记录某个模组是否曾被手动移入文件夹。关闭时，这些模组保持在你放置的位置；"
            + "开启时，它们会和其他模组一起重新归档 —— 但无论如何都会保留你自己改过的名称。");

        ImGui.SameLine();

        var template = ActiveTemplate();

        ImGui.SetNextItemWidth(260);

        if (ImGui.InputText("###template", ref template, 200))
        {
            SetActiveTemplate(template);
            Plugin.Config.MarkDirty();
            organiser.Discard();
        }

        UiHelpers.HelpMarker(
            "该方案的文件夹模式。可用标记：{Author}、{Category}、{Subcategory}、"
            + "{Year}、{YearMonth}、{Collection}、{AgeBand}、{Name}，以及表示模组当前名称的 {Leaf}。"
            + "没有对应内容的标记会变成 \"_Unknown\"；{Subcategory} 在模组没有子分类时会直接消失。");

        ImGui.SameLine();
        UiHelpers.TextColoured(UiHelpers.Muted,
            "→ " + SortSchemes.Sample(template, snapshot.HasImportDates));

        ImGui.Spacing();

        DrawScopePicker(snapshot);

        ImGui.Spacing();

        if (ImGui.Button("预览"))
        {
            // Before the options are built, because they carry the two facts the plan reasons from.
            // Nothing is sent by this; it asks Penumbra for a move that is already true.
            (_, settleTrouble) = organiser.Settle(snapshot);

            organiser.Preview(snapshot, Plugin.Config.ActiveScheme, BuildOptions(snapshot));
        }

        ImGui.SameLine();
        UiHelpers.TextColoured(UiHelpers.Muted,
            $"在你按下“应用”之前不会发送任何内容，并且会先记录 {snapshot.Mods.Count} 个模组，"
            + "以便一键还原");
    }

    /// <summary>
    /// The scope: the whole library, or one folder of Penumbra's tree.
    /// </summary>
    //
    // Pointed at one folder, a scheme considers only the mods already in it and leaves the rest of
    // the library alone. That is what makes a scheme usable on a library this size without
    // committing to re-filing all of it: sort "outfits" by author, read the diff, apply it, and
    // nothing outside that folder ever appears in the plan.
    private void DrawScopePicker(AnalysisSnapshot snapshot)
    {
        if (!ReferenceEquals(foldersFrom, snapshot)) BuildFolderList(snapshot);

        var choice = folders.IndexOf(onlyFolder);

        // A folder that emptied between scans leaves the picker pointing at something no longer in
        // the tree, which would scope a plan to nothing while looking like it was scoped to a
        // folder. Falling back to the whole library is the visible failure rather than the quiet one.
        if (choice < 0)
        {
            choice = 0;
            onlyFolder = "";
            organiser.Discard();
        }

        ImGui.SetNextItemWidth(340);

        if (ImGui.Combo("###scope", ref choice, folderLabels, folderLabels.Length))
        {
            onlyFolder = folders[choice];
            organiser.Discard();
        }

        UiHelpers.HelpMarker(
            "要整理树的哪一部分。可以是整个模组库，或某个文件夹及其下所有内容；"
            + "此时该文件夹之外的模组会被标记为超出范围，绝不会被移动。"
            + "其他插件接管的文件夹不会出现在这里。");

        ImGui.SameLine();

        UiHelpers.TextColoured(UiHelpers.Muted, onlyFolder.Length == 0
            ? "Penumbra 知道的所有模组"
            : $"仅限 \"{onlyFolder}\" 中已有的模组");
    }

    /// <summary>Every folder in the tree that holds at least one mod, and how many it holds.</summary>
    //
    // Built from the scan rather than from Penumbra's organization.json, so the list is exactly
    // the folders the plan can actually see, and a folder that exists but holds nothing is not
    // offered as a scope that would produce an empty plan.
    private void BuildFolderList(AnalysisSnapshot snapshot)
    {
        var counts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var guarded = ProtectedFolders();

        foreach (var mod in snapshot.Mods)
        {
            var path = mod.Ipc.SortPath;
            var cut = path.LastIndexOf('/');

            if (cut <= 0) continue;

            // Every ancestor counts the mod, so picking "outfits" covers "outfits/Lirael" as well
            // — which is what the planner does, so the count shown has to agree with it.
            var holding = path[..cut];

            while (holding.Length > 0)
            {
                counts[holding] = counts.GetValueOrDefault(holding) + 1;

                var up = holding.LastIndexOf('/');

                if (up <= 0) break;

                holding = holding[..up];
            }
        }

        var named = new List<string>(counts.Keys);

        // A guarded folder is not offered. Scoping a plan to one would be legal and would produce
        // a plan in which every single row was skipped, which reads as a bug.
        named.RemoveAll(folder => Guards.InAnyFolder(folder + "/x", guarded));
        named.Sort(StringComparer.OrdinalIgnoreCase);

        folders = [""];
        folderLabels = new string[named.Count + 1];
        folderLabels[0] = $"整个模组库  \u00b7  {snapshot.Mods.Count} 个模组";

        for (var i = 0; i < named.Count; i++)
        {
            folders.Add(named[i]);
            folderLabels[i + 1] = $"{named[i]}  \u00b7  {counts[named[i]]} 个模组";
        }

        foldersFrom = snapshot;
    }

    // ------------------------------------------------------------------ applying

    private void DrawApplyRow(AnalysisSnapshot snapshot, MovePlan plan)
    {
        ImGui.Separator();

        var blocked = Blocker(plan);

        using (ImRaii.Disabled(blocked.Length > 0))
        {
            if (ImGui.Button(Plugin.Config.DryRun ? "应用（试运行）" : "应用"))
                organiser.Apply(snapshot, snapshot.ModRoot);
        }

        if (blocked.Length > 0 && ImGui.IsItemHovered()) ImGui.SetTooltip(blocked);

        ImGui.SameLine();

        if (ImGui.Button("放弃此预览")) organiser.Discard();

        ImGui.SameLine();

        if (Plugin.Config.DryRun)
            UiHelpers.TextColoured(UiHelpers.Good,
                "试运行已开启：每次移动只会写入日志，不会发送给 Penumbra。");
        else if (blocked.Length > 0)
            UiHelpers.TextColoured(UiHelpers.Warn, blocked);
        else
            UiHelpers.TextColoured(UiHelpers.Muted,
                $"将移动 {plan.SelectedCount} 个模组。布局会先被记录下来。");
    }

    /// <summary>Why Apply is not available, or an empty string when it is.</summary>
    //
    // Deliberately does not check the two API facts itself. They are settled when the preview is
    // built, by a call that changes nothing, so gating the button on them would have been a
    // deadlock: the only thing that could establish them was the thing being gated.
    private string Blocker(MovePlan plan)
    {
        if (plan.Unavailable.Length > 0) return plan.Unavailable;

        if (settleTrouble.Length > 0) return settleTrouble;

        if (plan.SelectedCount == 0) return "没有勾选任何行。";

        return "";
    }

    private void DrawApplying()
    {
        if (ImGui.Button("取消")) organiser.Cancel();

        ImGui.SameLine();

        var fraction = organiser.Total > 0 ? (float)organiser.Done / organiser.Total : 0f;

        ImGui.ProgressBar(fraction, new System.Numerics.Vector2(280, 0),
            $"{organiser.Done}/{organiser.Total}");

        ImGui.SameLine();
        UiHelpers.TextColoured(UiHelpers.Muted, "正在移动模组，每帧处理几个");
    }

    private void DrawResult()
    {
        if (organiser.LastResult.Length == 0) return;

        UiHelpers.TextColoured(
            organiser.LastWasTrouble ? UiHelpers.Warn : UiHelpers.Good, organiser.LastResult);
    }

    // ------------------------------------------------------------------ restoring

    /// <summary>
    /// The way back. Offered whether or not anything has been applied in this session.
    /// </summary>
    //
    // Restoring is itself previewed and itself snapshotted, so going back is as undoable as going
    // forward. A mod that has been moved since we set it is left alone rather than dragged back,
    // which is the difference between undo and overwriting whatever happened afterwards.
    private void DrawRestoreSection(AnalysisSnapshot snapshot)
    {
        UiHelpers.SectionHeader("还原布局");

        if (!snapshotsLoaded)
        {
            snapshots = PathSnapshots.All();
            snapshotsLoaded = true;
        }

        if (snapshots.Count == 0)
        {
            UiHelpers.TextColoured(UiHelpers.Muted,
                "还没有布局快照。每次应用操作都会写入一份，最多保留十份。");

            if (ImGui.Button("重新查找")) snapshotsLoaded = false;

            return;
        }

        var labels = new string[snapshots.Count];

        for (var i = 0; i < snapshots.Count; i++)
            labels[i] = $"{snapshots[i].TakenAt.ToLocalTime():yyyy-MM-dd HH:mm}"
                      + $"  ·  执行“{snapshots[i].Scheme}”之前"
                      + $"  ·  {snapshots[i].Entries.Count} 个模组";

        snapshotChoice = Math.Clamp(snapshotChoice, 0, snapshots.Count - 1);

        ImGui.SetNextItemWidth(460);
        ImGui.Combo("###snapshots", ref snapshotChoice, labels, labels.Length);

        ImGui.SameLine();

        if (ImGui.Button("预览还原"))
            organiser.PreviewRestore(snapshot, snapshots[snapshotChoice], BuildOptions(snapshot));

        ImGui.SameLine();

        if (ImGui.Button("重新查找")) snapshotsLoaded = false;

        var chosen = snapshots[snapshotChoice];

        if (chosen.Applied.Count == 0)
            UiHelpers.TextColoured(UiHelpers.Muted,
                "这份快照没有记录之后应用过的任何操作，因此会提供其中的所有模组。"
                + "在对试运行做快照时会出现这种情况。");
        else
            UiHelpers.TextColoured(UiHelpers.Muted,
                $"这份快照记录之后有 {chosen.Applied.Count} 个模组被移动过。"
                + "其中此后又被再次移动的模组会保持现状。");
    }

    /// <summary>Called when a scan finishes, so the snapshot list is re-read rather than stale.</summary>
    public void Invalidate() => snapshotsLoaded = false;

    // ------------------------------------------------------------------ settings plumbing

    /// <summary>
    /// The templates and folder names a plan is built from.
    ///
    /// Whether dates are usable comes off the scan rather than the configuration, because it is a
    /// fact about Penumbra's database at the moment it was read and not a preference. That is what
    /// greys out the Added scheme instead of letting it file the whole library under _Unknown.
    /// </summary>
    private static SortSchemes.Context BuildContext(AnalysisSnapshot snapshot) => new()
    {
        AuthorTemplate = Plugin.Config.AuthorTemplate,
        AddedTemplate = Plugin.Config.AddedTemplate,
        TypeTemplate = Plugin.Config.TypeTemplate,
        CollectionTemplate = Plugin.Config.CollectionTemplate,
        DatesAvailable = snapshot.HasImportDates,
        UnusedFolder = Plugin.Config.UnusedPrefix,
        InMultipleFolder = Plugin.Config.InMultiplePrefix,
    };

    private MovePlanner.Options BuildOptions(AnalysisSnapshot snapshot) => new()
    {
        Scheme = BuildContext(snapshot),
        RefileManuallyOrganised = Plugin.Config.RefileManuallyOrganised,
        Protected = new HashSet<string>(Plugin.Config.ProtectedMods, StringComparer.OrdinalIgnoreCase),
        ArgumentOrderConfirmed = Plugin.Config.SetModPathArgOrderConfirmed,
        ProtectedFolders = ProtectedFolders(),
        OnlyFolder = onlyFolder,
    };

    /// <summary>
    /// The folders no scheme may take a mod out of.
    /// </summary>
    //
    // The configured ones, plus the clean-up's own folder. That last one is not a preference: a
    // sort that filed everything by author would quietly undo every clean-up ever done, because a
    // mod put aside under _Unused/ still has an author.
    private static HashSet<string> ProtectedFolders()
    {
        var folders = new HashSet<string>(
            Plugin.Config.ProtectedFolders, StringComparer.OrdinalIgnoreCase);

        if (Plugin.Config.UnusedPrefix.Length > 0) folders.Add(Plugin.Config.UnusedPrefix);

        return folders;
    }

    private static string ActiveTemplate() => Plugin.Config.ActiveTemplate;

    private static void SetActiveTemplate(string template)
    {
        switch (Plugin.Config.ActiveScheme)
        {
            case SortScheme.Author: Plugin.Config.AuthorTemplate = template; break;
            case SortScheme.Added: Plugin.Config.AddedTemplate = template; break;
            case SortScheme.Type: Plugin.Config.TypeTemplate = template; break;
            case SortScheme.Collection: Plugin.Config.CollectionTemplate = template; break;
        }
    }
}
