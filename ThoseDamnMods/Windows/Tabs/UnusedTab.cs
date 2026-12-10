using System;
using System.Collections.Generic;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Utility.Raii;
using ThoseDamnMods.Models;
using ThoseDamnMods.Services;
using ThoseDamnMods.Services.Analysis;
using ThoseDamnMods.Services.Organise;
using ThoseDamnMods.Services.Penumbra;

namespace ThoseDamnMods.Windows.Tabs;

/// <summary>The mods nothing is using, in two tiers, with the reasoning shown.</summary>
//
// Two tiers rather than one list, because they are different kinds of claim. Tier one is a fact
// read straight out of Penumbra: this mod is switched off everywhere. Tier two is a judgement: this
// mod is switched on, but only in a collection that nothing is assigned to, so the game never loads
// it. The second is the one that finds genuinely forgotten mods, and also the one that can be
// wrong - someone between characters has unassigned collections they very much still want.
//
// So every row carries the sentence explaining itself, and tier two is never selected in bulk.
//
// The clean-up lives here rather than in a tab of its own, because this is where the mods are and
// the decision is made by looking at them. It has two steps that are deliberately not one: switch
// off and file away, which is reversible, and delete, which is not and which refuses anything that
// has not been through the first step.
public sealed class UnusedTab
{
    private readonly AnalysisEngine engine;
    private readonly PenumbraIpc penumbra;
    private readonly Cleaner cleaner;
    private readonly Restorer restorer;

    /// <summary>Why the two API facts could not be confirmed, set when a plan is previewed.</summary>
    private string settleTrouble = "";
    private readonly PreviewDiff diff = new();

    private string filter = "";

    /// <summary>The mods ticked for clean-up, by folder name, across both tiers.</summary>
    private readonly HashSet<string> chosen = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Typed above five mods, so a large deletion cannot be one keystroke.</summary>
    private string typedCount = "";

    /// <summary>The backups on disk, re-read only when the panel is opened or refreshed.</summary>
    //
    // Reading these means opening every zip in the folder, which is file IO and so has no business
    // happening every frame on the draw thread. Opening the panel is an explicit act; that is when
    // the list is built.
    private List<BackupFacts> backups = [];
    private bool backupsRead;
    private int chosenBackup;
    private readonly HashSet<string> chosenPmps = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Whether a restore also puts the mods back where they were switched on.</summary>
    //
    // Defaults to on, because a restore that reinstalls the files and leaves everything switched
    // off is the half of an undo that looks like all of it: Penumbra shows the mod again, and
    // nothing loads. Off is still offered for the case of pulling one mod out of an old backup to
    // look at, where its year-old collection assignments are not wanted.
    private bool switchBackOn = true;

    public UnusedTab(
        AnalysisEngine engine, PenumbraIpc penumbra, Cleaner cleaner, Restorer restorer)
    {
        this.engine = engine;
        this.penumbra = penumbra;
        this.cleaner = cleaner;
        this.restorer = restorer;
    }

    /// <summary>Ticks exactly these mods, replacing whatever was ticked before.</summary>
    //
    // How the ranked "safe to delete" list hands its work over. Replacing rather than adding is
    // deliberate: arriving from that list should show that list's mods and nothing else, so what
    // the next button acts on is what was just read.
    public void Tick(IReadOnlyList<string> directories)
    {
        chosen.Clear();

        foreach (var directory in directories) chosen.Add(directory);

        typedCount = "";
    }

    /// <summary>Forgets the ticks, after a scan that may have changed what they refer to.</summary>
    public void Invalidate()
    {
        chosen.Clear();
        typedCount = "";
        diff.Reset();
    }

    public void Draw()
    {
        var snapshot = engine.Current;

        if (snapshot is null)
        {
            UiHelpers.TextColoured(UiHelpers.Muted,
                "尚未扫描。扫描模组库后这里才会有内容。");
            return;
        }

        UiHelpers.Explainer(
            "未在任何收藏集中启用的模组，以及只在一个没有任何角色使用的收藏集中启用的模组。"
            + "安全的做法是前者：在所有地方关闭它们并归档到 _Unused 下，一键即可撤销。");

        if (cleaner.IsApplying)
        {
            DrawApplying();
            return;
        }

        if (cleaner.Plan is not null)
        {
            DrawPreview(snapshot);
            return;
        }

        DrawSummary(snapshot);
        DrawCollections(snapshot);

        ImGui.SetNextItemWidth(260);
        ImGui.InputTextWithHint("###unusedfilter", "名称、作者或文件夹", ref filter, 128);

        ImGui.SameLine();
        UiHelpers.TextColoured(UiHelpers.Muted, "右键点击模组可在 Penumbra 中打开");

        var disabled = Collect(snapshot, UnusedTier.DisabledEverywhere);
        var idle = Collect(snapshot, UnusedTier.OnlyInUnassigned);

        DrawTier(
            $"已在所有地方关闭 ({disabled.Count}, {Format.Bytes(Size(disabled))})",
            "Penumbra 报告这些模组未在任何收藏集中启用。这是事实，不是猜测。",
            "disabled",
            disabled,
            snapshot);

        DrawTier(
            $"已启用，但仅在没有地方使用它时 ({idle.Count}, {Format.Bytes(Size(idle))})",
            "已启用，但仅在未分配给任何角色、界面，或未被其继承的收藏集中。游戏永远不会加载它们——"
            + "不过一个未分配的收藏集可能只是你正在切换角色时使用的。",
            "idle",
            idle,
            snapshot);

        DrawCleanup(snapshot, disabled, idle);
        DrawJunk(snapshot);
        DrawFootnote();
    }

    // ------------------------------------------------------------------ the clean-up

    /// <summary>
    /// What happens to the ticked mods, in two steps that are not one step.
    /// </summary>
    //
    // Filing away is offered plainly, because it is reversible: the mods stay on disk, the layout
    // is snapshotted, and what each was switched on in is written down first. Deleting is behind a
    // collapsing header, a Ctrl-held button, and above five mods the count typed out - not because
    // a person cannot be trusted, but because this is the one action in the plugin that cannot be
    // taken back, and it should feel like it.
    private void DrawCleanup(
        AnalysisSnapshot snapshot, List<ModRecord> disabled, List<ModRecord> idle)
    {
        UiHelpers.SectionHeader($"清理（已勾选 {chosen.Count} 个）");

        DrawTheTwoSteps(snapshot);

        if (chosen.Count == 0)
        {
            UiHelpers.TextColoured(UiHelpers.Muted,
                "在上方勾选要清理的模组。此操作不会删除任何东西：它们会在所有地方被关闭，"
                + $"并归档到 \"{Plugin.Config.UnusedPrefix}/\" 下，一键即可恢复。");

            if (disabled.Count > 0 && ImGui.Button("勾选所有已在所有地方关闭的模组"))
                foreach (var mod in disabled)
                    chosen.Add(mod.Directory);

            if (idle.Count > 0)
            {
                ImGui.SameLine();
                UiHelpers.TextColoured(UiHelpers.Muted,
                    "—— 出于设计，第二类永远不会被批量勾选");
            }

            return;
        }

        if (ImGui.Button("取消全部勾选")) chosen.Clear();

        ImGui.SameLine();

        // Not gated on the two API facts, because previewing is what settles them and a gate here
        // would have been a deadlock. Nothing is sent by pressing this; the plan carries whatever
        // could not be established, and the warning below says so in words.
        if (ImGui.Button($"关闭并归档到 \"{Plugin.Config.UnusedPrefix}/\""))
        {
            (_, settleTrouble) = cleaner.Settle(snapshot);

            cleaner.Preview(CleanupPlanner.File(snapshot.Mods, chosen, BuildOptions(snapshot)));
        }

        ImGui.SameLine();

        if (ImGui.Button("从闲置文件夹中取回"))
            cleaner.Preview(CleanupPlanner.Unfile(snapshot.Mods, chosen, BuildOptions(snapshot)));

        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("去掉已勾选模组的前缀，把它们放回原来的位置。这不会重新启用任何东西。");

        if (settleTrouble.Length > 0) UiHelpers.TextColoured(UiHelpers.Warn, settleTrouble);

        if (cleaner.LastResult.Length > 0)
            UiHelpers.TextColoured(
                cleaner.LastWasTrouble ? UiHelpers.Warn : UiHelpers.Good, cleaner.LastResult);

        DrawDeletion(snapshot);
        DrawRestore();
    }

    // ------------------------------------------------------------------ putting one back

    /// <summary>
    /// The other half of the backup: taking a mod out of a zip and giving it back to Penumbra.
    /// </summary>
    //
    // Until this existed, a backup was only half a promise. The zip was written and verified, and
    // then undoing a deletion meant finding the right .pmp among forty in a file manager and
    // importing it by hand - a lot of steps for someone who has just realised they deleted the
    // wrong thing. Penumbra accepts a .pmp path over IPC, so the plugin can do all of it.
    //
    // Nothing here writes to a backup or removes one. A zip this plugin could quietly modify would
    // not be a backup, and they are small enough to keep for as long as the disk allows.
    private void DrawRestore()
    {
        using var header = ImRaii.TreeNode("放回一个模组###tdmdrestore");

        if (!header) return;

        if (!backupsRead) Refresh();

        ImGui.Spacing();

        if (UiHelpers.IconButton(FontAwesomeIcon.Sync, "rescanbackups",
                "重新读取备份文件夹"))
            Refresh();

        ImGui.SameLine();
        UiHelpers.TextColoured(UiHelpers.Muted, BackupFolder());

        if (backups.Count == 0)
        {
            UiHelpers.TextColoured(UiHelpers.Muted,
                "该文件夹中还没有备份 zip。每次删除模组时都会写入一个。");
            return;
        }

        var labels = new string[backups.Count];

        for (var i = 0; i < backups.Count; i++)
        {
            var backup = backups[i];
            var when = backup.TakenAt is { } at ? $"{at.ToLocalTime():yyyy年M月d日 HH:mm}" : "无日期";

            labels[i] = backup.Usable
                ? $"{when} — {backup.RestorableCount} 个模组，{Format.Bytes(backup.Bytes)}"
                : $"{when} — {backup.FileName}：{backup.Problem}";
        }

        if (chosenBackup >= backups.Count) chosenBackup = 0;

        ImGui.SetNextItemWidth(420);

        if (ImGui.Combo("###backup", ref chosenBackup, labels, labels.Length))
            chosenPmps.Clear();

        var chosenFacts = backups[chosenBackup];

        if (!chosenFacts.Usable)
        {
            UiHelpers.TextColoured(UiHelpers.Bad, chosenFacts.Problem + ".");
            return;
        }

        if (chosenFacts.WithoutManifest)
            UiHelpers.TextColoured(UiHelpers.Muted,
                "此 zip 没有来自本插件的清单，因此各行按其中包含的文件命名。它们的导入方式完全相同。");

        DrawRestoreRows(chosenFacts);
        DrawRestoreButton(chosenFacts);
        DrawRestoreProgress();
    }

    private void Refresh()
    {
        backups = Services.Disk.BackupReader.All(BackupFolder());
        backupsRead = true;
        chosenBackup = 0;
        chosenPmps.Clear();
    }

    private void DrawRestoreRows(BackupFacts backup)
    {
        ImGui.Spacing();

        if (ImGui.SmallButton("全部###restoreall"))
            foreach (var mod in backup.Mods)
                if (mod.BackedUp && mod.Present) chosenPmps.Add(mod.Pmp);

        ImGui.SameLine();

        if (ImGui.SmallButton("无###restorenone")) chosenPmps.Clear();

        ImGui.SameLine();
        UiHelpers.TextColoured(UiHelpers.Muted, $"已勾选 {chosenPmps.Count} 个");

        const ImGuiTableFlags flags =
            ImGuiTableFlags.Borders | ImGuiTableFlags.RowBg | ImGuiTableFlags.ScrollY
            | ImGuiTableFlags.SizingStretchProp;

        using var table = ImRaii.Table("###backupmods", 6, flags, new Vector2(0, 220));
        if (!table) return;

        ImGui.TableSetupScrollFreeze(0, 1);
        ImGui.TableSetupColumn("###tick", ImGuiTableColumnFlags.WidthFixed, 26f);
        ImGui.TableSetupColumn("模组", ImGuiTableColumnFlags.WidthStretch, 2.4f);
        ImGui.TableSetupColumn("作者", ImGuiTableColumnFlags.WidthStretch, 1.4f);
        ImGui.TableSetupColumn("原归档位置", ImGuiTableColumnFlags.WidthStretch, 2f);
        ImGui.TableSetupColumn("原启用位置", ImGuiTableColumnFlags.WidthStretch, 1.8f);
        ImGui.TableSetupColumn("大小", ImGuiTableColumnFlags.WidthStretch, 0.7f);
        ImGui.TableHeadersRow();

        foreach (var mod in backup.Mods)
        {
            ImGui.TableNextRow();
            ImGui.TableNextColumn();

            var restorable = mod.BackedUp && mod.Present;

            using (ImRaii.Disabled(!restorable))
            {
                var ticked = chosenPmps.Contains(mod.Pmp);

                if (ImGui.Checkbox($"###pick{mod.Pmp}", ref ticked))
                {
                    if (ticked) chosenPmps.Add(mod.Pmp);
                    else chosenPmps.Remove(mod.Pmp);
                }
            }

            ImGui.TableNextColumn();

            if (restorable) UiHelpers.Cell(mod.Name);
            else UiHelpers.TextColoured(UiHelpers.Muted, mod.Name);

            if (ImGui.IsItemHovered())
                ImGui.SetTooltip(restorable
                    ? $"文件夹：{(mod.Directory.Length > 0 ? mod.Directory : "导入时决定")}"
                      + $"\nzip 中的文件：{mod.Pmp}"
                    : mod.BackedUp
                        ? "清单列出了此模组，但其文件不在 zip 中"
                        : "备份无法打包此模组，所以它也从未被删除");

            ImGui.TableNextColumn();
            UiHelpers.Cell(mod.Author);

            ImGui.TableNextColumn();
            UiHelpers.Cell(mod.SortPath.Length > 0 ? mod.SortPath : "(未归档)");

            ImGui.TableNextColumn();
            DrawWasOnIn(mod);

            ImGui.TableNextColumn();
            UiHelpers.SizeCell(mod.Bytes);
        }
    }

    /// <summary>Where this mod used to be switched on, as far as the backup knows.</summary>
    //
    // Three states worth telling apart, and the middle one is the reason this column exists: a
    // mod with no record cannot be put back to use, and finding that out after pressing the
    // button would be too late to do anything about.
    private static void DrawWasOnIn(BackedUpMod mod)
    {
        if (mod.EnabledIn.Count > 0)
        {
            var labels = new List<string>(mod.EnabledIn.Count);

            foreach (var collection in mod.EnabledIn) labels.Add(collection.Label);

            var joined = string.Join(", ", labels);

            UiHelpers.Cell(joined);

            if (ImGui.IsItemHovered())
                ImGui.SetTooltip("如果勾选下方的复选框，将在此处重新启用。\n" + joined);

            return;
        }

        UiHelpers.TextColoured(UiHelpers.Muted, "未记录");

        if (ImGui.IsItemHovered())
            ImGui.SetTooltip(
                "此备份未说明该模组在何处启用。要么它没有在任何地方启用，要么它是在 Penumbra 中"
                + "被手动归档的，要么该备份早于这项记录的引入。它恢复后将是关闭状态，你可以自行放置。");
    }

    /// <summary>The choice of whether a restore also puts the assignments back.</summary>
    private void DrawSwitchBackOn(BackupFacts backup)
    {
        var recorded = 0;
        var ticked = 0;

        foreach (var mod in backup.Mods)
        {
            if (mod.EnabledIn.Count == 0) continue;

            recorded++;

            if (chosenPmps.Contains(mod.Pmp)) ticked++;
        }

        // Nothing to offer when no row in this zip has a record. Drawn as a sentence instead, so
        // that the absence is stated rather than left as a missing control.
        if (recorded == 0)
        {
            UiHelpers.TextColoured(UiHelpers.Muted,
                "此备份没有记录这些模组在何处启用，因此它们恢复后将是关闭状态。"
                + "从此以后创建的备份会保留该记录。");

            return;
        }

        ImGui.Checkbox("在原来的位置重新启用它们", ref switchBackOn);

        UiHelpers.HelpMarker(
            "备份在归档前记录了每个模组在哪些收藏集中启用。勾选此项后，每个模组会先被导入，"
            + "然后在那些收藏集中重新启用——这是第二遍操作，因为 Penumbra 必须先读完模组，"
            + "才能在其中启用它。\n\n"
            + "如果某个收藏集已被删除，会报告并跳过；该模组的其他分配仍会恢复。"
            + "记录中未列出的收藏集不会被启用。");

        ImGui.SameLine();

        if (!switchBackOn)
            UiHelpers.TextColoured(UiHelpers.Muted,
                "—— 它们恢复后将是关闭状态，由你自行放置。");
        else if (ticked > 0)
            UiHelpers.TextColoured(UiHelpers.Good,
                $"—— 已勾选的模组中有 {ticked} 个知道自己的归属。");
        else
            UiHelpers.TextColoured(UiHelpers.Muted,
                $"—— 此 zip 中有 {recorded} 个模组有记录；目前尚未勾选任何模组。");

        // The dry run holds the switching as well as the importing, and saying so here saves
        // somebody wondering why a restore reported success and changed nothing.
        if (Plugin.Config.DryRun)
            UiHelpers.TextColoured(UiHelpers.Warn,
                "已启用试运行，因此导入和启用都不会被发送。");

        if (Plugin.Config.TrySetModMeaning == TrySetModMeaning.Unknown)
            UiHelpers.TextColoured(UiHelpers.Warn,
                "在 API 检查运行之前，启用模组仍处于只读状态，因此模组会被导入但保持关闭。"
                + "一次扫描即可自动解决。");
    }

    private void DrawRestoreButton(BackupFacts backup)
    {
        ImGui.Spacing();

        UiHelpers.TextColoured(UiHelpers.Muted,
            "导入由 Penumbra 完成，就像你将 .pmp 拖放到其窗口中一样。"
            + "任何内容都不会永久从 zip 中移除，备份保持不变。");

        if (backup.ModRoot.Length > 0
            && !string.Equals(backup.ModRoot, engine.Current?.ModRoot ?? "",
                StringComparison.OrdinalIgnoreCase))
            UiHelpers.TextColoured(UiHelpers.Warn,
                $"此备份取自 {backup.ModRoot}，这不是你当前的模组文件夹。"
                + "模组仍会导入；它们只是会放在当前文件夹中。");

        DrawSwitchBackOn(backup);

        using (ImRaii.Disabled(chosenPmps.Count == 0 || restorer.IsRestoring))
        {
            if (ImGui.Button($"放回 {chosenPmps.Count} 个模组###dorestore"))
                restorer.Start(backup, chosenPmps, switchBackOn);
        }

        if (Plugin.Config.DryRun)
        {
            ImGui.SameLine();
            UiHelpers.TextColoured(UiHelpers.Warn,
                "已启用试运行，因此此操作只会报告而不会实际导入");
        }
    }

    private void DrawRestoreProgress()
    {
        if (restorer.IsRestoring)
        {
            var fraction = restorer.Total > 0 ? (float)restorer.Done / restorer.Total : 0f;

            ImGui.ProgressBar(fraction, new Vector2(280, 0),
                $"{restorer.Done}/{restorer.Total}");

            ImGui.SameLine();

            if (ImGui.Button("停止###stoprestore")) restorer.Cancel();

            return;
        }

        if (restorer.LastResult.Length == 0) return;

        UiHelpers.TextColoured(
            restorer.LastWasTrouble ? UiHelpers.Warn : UiHelpers.Good, restorer.LastResult);

        foreach (var outcome in restorer.Outcomes)
        {
            if (outcome.Ok) continue;

            UiHelpers.TextColoured(UiHelpers.Warn,
                $"    {outcome.Name}：{outcome.Why}");
        }
    }

    /// <summary>
    /// 说明删除是两步，你正在执行哪一步，以及需要按什么按钮。
    /// </summary>
    //
    // 添加是因为"如何删除非常不清楚"是关于此选项卡的第一个反馈，而且抱怨是合理的。
    // 所需的一切都在屏幕上——一个勾选列，一个归档按钮，以及下方折叠的标题栏持有真正的删除按钮——
    // 但没有任何地方说明这些是同一工作的阶段，或者第二步拒绝所有未经过第一步的模组。
    // 勾选了一个模组然后去寻找 Delete 的人，发现一个不会亮起的按钮，也没有解释原因的句子。
    //
    // 因此，在工作开始前说明其结构，带有实时计数，最后一行命名下一个要按的按钮。
    private void DrawTheTwoSteps(AnalysisSnapshot snapshot)
    {
        var options = BuildOptions(snapshot);

        var ready = CleanupPlanner.Tickets(
            snapshot.Mods, chosen, options, snapshot.TakenAt.ToUnixTimeMilliseconds()).Count;

        var prefix = Plugin.Config.UnusedPrefix;

        UiHelpers.TextColoured(UiHelpers.Muted, "删除模组是两步，按顺序进行：");

        ImGui.Indent(12);

        Step(1, chosen.Count > 0, "将其归档",
            $"在所有收藏集中关闭它，并将其归档到 \"{prefix}/\" 下。"
            + "它仍保留在你的磁盘上，一键即可恢复。");

        Step(2, ready > 0, "永久删除",
            $"仅提供给已经归档的模组。所有内容首先打包到备份 zip 中，"
            + "备份无法覆盖的模组不会被删除。此操作不可撤销。");

        ImGui.Unindent(12);

        ImGui.Spacing();

        // 回答"所以我该按什么"的唯一一行。写为指令而非状态，因为状态是选项卡其余部分已有的。
        if (chosen.Count == 0)
            UiHelpers.TextColoured(UiHelpers.Accent,
                "下一步：在上方表格中勾选你想要删除的模组。");
        else if (ready == 0)
            UiHelpers.TextColoured(UiHelpers.Accent,
                $"下一步：按下方的\"关闭并归档到 \\\"{prefix}/\\\"\"。 "
                + $"你勾选的 {chosen.Count} 个模组都还没有被归档，因此没有可删除的内容。");
        else if (ready == chosen.Count)
            UiHelpers.TextColoured(UiHelpers.Accent,
                $"下一步：所有 {ready} 个勾选的模组都已归档，因此下方的\"永久删除\"将对它们生效。");
        else
            UiHelpers.TextColoured(UiHelpers.Accent,
                $"下一步：你勾选的 {chosen.Count} 个模组中有 {ready} 个已归档并可以删除；"
                + $"另外 {chosen.Count - ready} 个仍需要第一步。");

        ImGui.Spacing();
    }

    /// <summary>一个编号的步骤，当选择到达时会被勾选。</summary>
    private static void Step(int number, bool reached, string title, string detail)
    {
        UiHelpers.Icon(
            reached ? FontAwesomeIcon.CheckCircle : FontAwesomeIcon.Circle,
            reached ? UiHelpers.Good : UiHelpers.Muted);

        ImGui.SameLine();

        UiHelpers.TextColoured(reached ? UiHelpers.Good : UiHelpers.Muted, $"{number}. {title}");

        ImGui.SameLine();

        ImGui.PushTextWrapPos(0f);
        UiHelpers.TextColoured(UiHelpers.Muted, "— " + detail);
        ImGui.PopTextWrapPos();
    }

    /// <summary>
    /// The only thing in this plugin with no undo.
    /// </summary>
    //
    // Three gates, each doing something the others do not. The guards refuse anything not already
    // switched off and already filed away, so deleting is structurally step two. The Ctrl-held
    // button stops a misclick. The typed count above five stops a moment of confidence turning
    // into forty folders gone - and makes the number itself something the user has to look at.
    private void DrawDeletion(AnalysisSnapshot snapshot)
    {
        using var header = ImRaii.TreeNode(
            "Step 2: delete for good###tdmddelete", ImGuiTreeNodeFlags.DefaultOpen);

        if (!header) return;

        var options = BuildOptions(snapshot);
        var tickets = CleanupPlanner.Tickets(
            snapshot.Mods, chosen, options, snapshot.TakenAt.ToUnixTimeMilliseconds());

        var why = CleanupPlanner.WhyNotDeletable(snapshot.Mods, chosen, options);

        UiHelpers.TextColoured(UiHelpers.Muted,
            "这会从磁盘上删除模组的文件夹。执行者是 Penumbra 而不是本插件，"
            + "而且 Penumbra 无法撤销。只有已经在所有地方关闭、并且已经"
            + $"归档到 \"{Plugin.Config.UnusedPrefix}/\" 下的模组才能被删除。");

        UiHelpers.TextColoured(UiHelpers.Good,
            "删除任何内容之前，每个模组都会先打包成 .pmp，再统一放入一个 zip。"
            + "每个 .pmp 都会被重新打开以确认确实在包内；备份无法覆盖的模组"
            + "不会被删除。要恢复某个模组，请使用下方的“恢复模组”"
            + "功能：它会替你从 zip 中取出 .pmp 并交给 Penumbra。");

        UiHelpers.TextColoured(UiHelpers.Good,
            "zip 中还会记录每个模组在归档前于哪些收藏集中启用，"
            + "因此恢复时可以重新在原来的位置启用它。备份 zip 永远不会"
            + "被本插件清理 —— 它们保存着你所删除内容的唯一副本。");

        UiHelpers.TextColoured(UiHelpers.Muted, "    zip 保存于 " + BackupFolder());

        if (tickets.Count == 0)
        {
            UiHelpers.TextColoured(UiHelpers.Muted, chosen.Count == 0
                ? "没有勾选任何内容。"
                : "勾选的模组都还没有完成两个步骤。");

            foreach (var reason in why) UiHelpers.TextColoured(UiHelpers.Muted, "    " + reason);

            return;
        }

        long bytes = 0;

        foreach (var ticket in tickets)
            foreach (var mod in snapshot.Mods)
                if (string.Equals(mod.Directory, ticket.Directory, StringComparison.OrdinalIgnoreCase))
                    bytes += mod.Disk.SizeOnDisk;

        UiHelpers.TextColoured(UiHelpers.Warn,
            $"{tickets.Count} 个模组符合条件，共占用 {Format.Bytes(bytes)}。");

        DrawRecoverability(snapshot, tickets);

        if (why.Count > 0)
        {
            UiHelpers.TextColoured(UiHelpers.Muted,
                $"勾选的模组中有 {why.Count} 个不符合条件，将保持原样：");

            foreach (var reason in why) UiHelpers.TextColoured(UiHelpers.Muted, "    " + reason);
        }

        // Above five, the count has to be typed. A person deleting two mods knows which two; a
        // person deleting forty should have to write down that it is forty.
        var needsTyping = tickets.Count > 5;
        var typed = !needsTyping
                    || (int.TryParse(typedCount, out var number) && number == tickets.Count);

        if (needsTyping)
        {
            ImGui.SetNextItemWidth(80);
            ImGui.InputTextWithHint("###typedcount", tickets.Count.ToString(), ref typedCount, 8);

            ImGui.SameLine();
            UiHelpers.TextColoured(typed ? UiHelpers.Good : UiHelpers.Muted,
                typed
                    ? "—— 数字正确，按钮已可用。"
                    : $"—— 请输入 {tickets.Count} 以确认你要删除全部。");
        }

        using (ImRaii.Disabled(!typed))
        {
            if (UiHelpers.DangerTextButton(
                    $"永久删除 {tickets.Count} 个模组",
                    $"永久删除 {tickets.Count} 个模组，共 {Format.Bytes(bytes)}"))
            {
                cleaner.Delete(tickets, snapshot.Mods, snapshot.ModRoot,
                    snapshot.TakenAt.ToUnixTimeMilliseconds());

                chosen.Clear();
                typedCount = "";
            }
        }
    }

    /// <summary>Where a backup would be written, spelled out before the button is pressed.</summary>
    private static string BackupFolder() =>
        Plugin.Config.BackupDirectory.Length > 0
            ? Plugin.Config.BackupDirectory
            : System.IO.Path.Combine(Svc.PluginInterface.ConfigDirectory.FullName, "backups");

    // ------------------------------------------------------------------ the preview

    private void DrawPreview(AnalysisSnapshot snapshot)
    {
        var plan = cleaner.Plan;

        if (plan is null) return;

        UiHelpers.SectionHeader(plan.Unavailable.Length > 0
            ? "无法应用"
            : "预览：" + plan.Moves.Label);

        if (plan.Unavailable.Length > 0)
        {
            UiHelpers.TextColoured(UiHelpers.Bad, plan.Unavailable);

            if (ImGui.Button("返回")) cleaner.Discard();

            return;
        }

        if (plan.DisableCount > 0)
            UiHelpers.TextColoured(UiHelpers.Warn,
                $"{plan.DisableCount} collection setting(s) will be switched off before anything "
                + "is moved. What each mod was switched on in is written down first.");

        diff.Draw(plan.Moves, editable: true);

        ImGui.Separator();

        if (ImGui.Button(Plugin.Config.DryRun ? "Apply (dry run)" : "Apply"))
            cleaner.Apply(snapshot, snapshot.ModRoot);

        ImGui.SameLine();

        if (ImGui.Button("Discard this preview")) cleaner.Discard();

        ImGui.SameLine();

        if (Plugin.Config.DryRun)
            UiHelpers.TextColoured(UiHelpers.Good,
                "Dry run is on: every switch and every move goes to the log instead of to Penumbra.");
        else
            UiHelpers.TextColoured(UiHelpers.Muted,
                $"{plan.Moves.SelectedCount} mod(s) will be filed away. Nothing is deleted.");
    }

    private void DrawApplying()
    {
        if (ImGui.Button("Cancel")) cleaner.Cancel();

        ImGui.SameLine();

        var fraction = cleaner.Total > 0 ? (float)cleaner.Done / cleaner.Total : 0f;

        ImGui.ProgressBar(fraction, new Vector2(280, 0), $"{cleaner.Done}/{cleaner.Total}");

        ImGui.SameLine();
        UiHelpers.TextColoured(UiHelpers.Muted, "switching off and filing away, a few per frame");
    }

    /// <summary>Says how many of the mods about to go could ever be got back.</summary>
    //
    // Drawn right above the delete button because it is the part of a deletion that cannot be
    // undone by the backup. A mod with a website in its meta.json is a browser tab away even if
    // every copy here is lost; a mod with no website and no author is on this disk and nowhere
    // else that anything in the library knows about. Those deserve to be named one by one, and the
    // rest deserve not to be made to look equally final.
    private static void DrawRecoverability(
        AnalysisSnapshot snapshot, IReadOnlyList<DeleteTicket> tickets)
    {
        var byDirectory = new Dictionary<string, ModRecord>(StringComparer.OrdinalIgnoreCase);

        foreach (var mod in snapshot.Mods) byDirectory[mod.Directory] = mod;

        var gone = new List<ModRecord>();
        var findable = 0;
        var linked = 0;

        foreach (var ticket in tickets)
        {
            if (!byDirectory.TryGetValue(ticket.Directory, out var mod)) continue;

            switch (mod.Provenance.Recoverability)
            {
                case Recoverability.Gone: gone.Add(mod); break;
                case Recoverability.Findable: findable++; break;
                default: linked++; break;
            }
        }

        if (linked > 0)
            UiHelpers.TextColoured(UiHelpers.Muted,
                $"    {linked} of them record a website, so they can be downloaded again.");

        if (findable > 0)
            UiHelpers.TextColoured(UiHelpers.Muted,
                $"    {findable} record no website but do name an author to search for.");

        if (gone.Count == 0) return;

        UiHelpers.TextColoured(UiHelpers.Bad,
            $"    {gone.Count} record neither a website nor an author. Nothing in your library "
            + "says where those came from, so the copy in the backup zip will be the only one "
            + "left anywhere:");

        var shown = 0;

        foreach (var mod in gone)
        {
            if (shown++ >= 10)
            {
                UiHelpers.TextColoured(UiHelpers.Bad,
                    $"        …and {gone.Count - 10} more");
                break;
            }

            UiHelpers.TextColoured(UiHelpers.Bad, "        " + mod.Name);
        }
    }

    /// <summary>The clean-up rules, including every mod it is not allowed to offer.</summary>
    //
    // Takes the snapshot because the protected set is not just a config list any more: a mod
    // starred in Penumbra is protected too, and the stars live on the records.
    private static CleanupPlanner.Options BuildOptions(AnalysisSnapshot snapshot) => new()
    {
        UnusedPrefix = Plugin.Config.UnusedPrefix,
        Protected = Protection.Set(
            Plugin.Config.ProtectedMods, snapshot.Mods, Plugin.Config.ProtectFavourites),
        ArgumentOrderConfirmed = Plugin.Config.SetModPathArgOrderConfirmed,
        Meaning = Plugin.Config.TrySetModMeaning,
        ProtectedFolders = new HashSet<string>(
            Plugin.Config.ProtectedFolders, StringComparer.OrdinalIgnoreCase),
    };

    // ------------------------------------------------------------------ summary

    private static void DrawSummary(AnalysisSnapshot snapshot)
    {
        var usage = snapshot.Usage;

        ImGui.TextUnformatted($"{usage.Used} in service");
        ImGui.SameLine();
        UiHelpers.TextColoured(UiHelpers.Muted, "·");
        ImGui.SameLine();

        if (usage.NotInService == 0)
        {
            UiHelpers.TextColoured(UiHelpers.Good, "everything else too — nothing is going unused.");
            return;
        }

        UiHelpers.TextColoured(UiHelpers.Warn,
            $"{usage.NotInService} not in service, holding {Format.Bytes(usage.ReclaimableBytes)}");

        if (!snapshot.CollectionFiles.Read)
        {
            UiHelpers.TextColoured(UiHelpers.Warn,
                "Penumbra's collection files could not be read, so the second tier is empty: "
                + snapshot.CollectionFiles.Note);

            UiHelpers.HelpMarker(
                "Penumbra's API does not say which collections are assigned to anybody, so that "
                + "has to come from its own files on disk. Without them, a mod enabled in a "
                + "collection nothing uses still counts as in service — which is the safe way "
                + "round to be wrong.");
        }
    }

    /// <summary>
    /// Which collections the game loads, which it ignores, and why.
    ///
    /// Collapsed by default but worth having: the whole second tier rests on this reading, and the
    /// fastest way to see it is wrong is to look at a collection listed as unassigned and know that
    /// it is not.
    /// </summary>
    private static void DrawCollections(AnalysisSnapshot snapshot)
    {
        var layout = snapshot.CollectionFiles;

        if (!layout.Read) return;

        var assigned = 0;

        foreach (var use in snapshot.CollectionReach.Values)
            if (use is CollectionUse.Assigned or CollectionUse.InheritedByAssigned) assigned++;

        var label = $"Collections: {assigned} of {snapshot.CollectionReach.Count} are in use";

        if (!ImGui.CollapsingHeader(label + "###unusedcollections")) return;

        const ImGuiTableFlags flags =
            ImGuiTableFlags.Borders | ImGuiTableFlags.RowBg | ImGuiTableFlags.SizingStretchProp;

        using var table = ImRaii.Table("###reach", 4, flags);
        if (!table) return;

        ImGui.TableSetupColumn("Collection", ImGuiTableColumnFlags.WidthStretch, 2f);
        ImGui.TableSetupColumn("In use", ImGuiTableColumnFlags.WidthStretch, 1.2f);
        ImGui.TableSetupColumn("Mods on", ImGuiTableColumnFlags.WidthStretch, 0.7f);
        ImGui.TableSetupColumn("Inherits from", ImGuiTableColumnFlags.WidthStretch, 1.4f);
        ImGui.TableHeadersRow();

        foreach (var pair in Ordered(snapshot))
        {
            var use = snapshot.CollectionReach.GetValueOrDefault(pair.Key, CollectionUse.Unassigned);

            ImGui.TableNextRow();

            ImGui.TableNextColumn();
            ImGui.TextUnformatted(Name(snapshot, pair.Key));

            ImGui.TableNextColumn();

            var (colour, text) = use switch
            {
                CollectionUse.Assigned => (UiHelpers.Good, "assigned"),
                CollectionUse.InheritedByAssigned => (UiHelpers.Good, "inherited by one"),
                CollectionUse.SelectedInPenumbra => (UiHelpers.Warn, "open in Penumbra"),
                _ => (UiHelpers.Muted, "nothing uses it"),
            };

            UiHelpers.TextColoured(colour, text);

            ImGui.TableNextColumn();
            ImGui.TextUnformatted(pair.Value.EnabledMods.Count.ToString());

            ImGui.TableNextColumn();

            if (pair.Value.Inherits.Count == 0)
            {
                UiHelpers.TextColoured(UiHelpers.Muted, "—");
                continue;
            }

            var parents = new List<string>(pair.Value.Inherits.Count);

            foreach (var parent in pair.Value.Inherits) parents.Add(Name(snapshot, parent));

            ImGui.TextUnformatted(string.Join(", ", parents));
        }
    }

    private static List<KeyValuePair<Guid, CollectionFileFacts>> Ordered(AnalysisSnapshot snapshot)
    {
        var list = new List<KeyValuePair<Guid, CollectionFileFacts>>(snapshot.CollectionFiles.Collections);

        list.Sort((a, b) => string.Compare(
            Name(snapshot, a.Key), Name(snapshot, b.Key), StringComparison.OrdinalIgnoreCase));

        return list;
    }

    /// <summary>Penumbra's own name for a collection, falling back to what the file said.</summary>
    private static string Name(AnalysisSnapshot snapshot, Guid id)
    {
        if (snapshot.Collections.TryGetValue(id, out var fromIpc) && fromIpc.Length > 0)
            return fromIpc;

        if (snapshot.CollectionFiles.Collections.TryGetValue(id, out var facts)
            && facts.Name.Length > 0)
            return facts.Name;

        return id.ToString()[..8];
    }

    // ------------------------------------------------------------------ tiers

    private List<ModRecord> Collect(AnalysisSnapshot snapshot, UnusedTier tier)
    {
        var result = new List<ModRecord>();

        foreach (var mod in snapshot.Mods)
        {
            if (mod.Usage != tier) continue;
            if (!Matches(mod)) continue;

            result.Add(mod);
        }

        // Largest first: the reason anybody opens this tab is to get space back, and a hundred
        // tiny mods matter less than one forgotten four-gigabyte texture pack.
        result.Sort((a, b) => b.Disk.SizeOnDisk.CompareTo(a.Disk.SizeOnDisk));

        return result;
    }

    private bool Matches(ModRecord mod)
    {
        if (filter.Length == 0) return true;

        return Has(mod.Name) || Has(mod.Author) || Has(mod.Directory);

        bool Has(string value) =>
            value.Length > 0 && value.Contains(filter, StringComparison.OrdinalIgnoreCase);
    }

    private static long Size(List<ModRecord> mods)
    {
        long total = 0;

        foreach (var mod in mods) total += mod.Disk.SizeOnDisk;

        return total;
    }

    private void DrawTier(
        string header,
        string explanation,
        string id,
        List<ModRecord> mods,
        AnalysisSnapshot snapshot)
    {
        UiHelpers.SectionHeader(header);

        UiHelpers.TextColoured(UiHelpers.Muted, explanation);

        if (mods.Count == 0)
        {
            UiHelpers.TextColoured(UiHelpers.Good, filter.Length > 0
                ? "Nothing here matches that filter."
                : "Nothing in this tier.");

            return;
        }

        ImGui.Spacing();

        const ImGuiTableFlags flags =
            ImGuiTableFlags.Borders | ImGuiTableFlags.RowBg | ImGuiTableFlags.ScrollY
            | ImGuiTableFlags.Resizable | ImGuiTableFlags.SizingStretchProp;

        // Tall enough to be worth scrolling, short enough that the second tier is still reachable
        // without hunting for it.
        var height = Math.Min(mods.Count + 2, 14) * ImGui.GetTextLineHeightWithSpacing();

        using var table = ImRaii.Table("###tier" + id, 7, flags, new Vector2(0, height));
        if (!table) return;

        ImGui.TableSetupScrollFreeze(0, 1);
        ImGui.TableSetupColumn("##tick", ImGuiTableColumnFlags.WidthFixed, 26);
        ImGui.TableSetupColumn("Mod", ImGuiTableColumnFlags.WidthStretch, 2.2f);
        ImGui.TableSetupColumn("Author", ImGuiTableColumnFlags.WidthStretch, 1.3f);
        ImGui.TableSetupColumn("Type", ImGuiTableColumnFlags.WidthStretch, 1f);
        ImGui.TableSetupColumn("Added", ImGuiTableColumnFlags.WidthStretch, 0.9f);
        ImGui.TableSetupColumn("Size", ImGuiTableColumnFlags.WidthStretch, 0.6f);
        ImGui.TableSetupColumn("Why", ImGuiTableColumnFlags.WidthStretch, 2.6f);
        ImGui.TableHeadersRow();

        var clipper = new ImGuiListClipper();
        clipper.Begin(mods.Count, ImGui.GetTextLineHeightWithSpacing());

        while (clipper.Step())
            for (var i = clipper.DisplayStart; i < clipper.DisplayEnd; i++)
                DrawRow(mods[i], snapshot);

        clipper.End();
    }

    private void DrawRow(ModRecord mod, AnalysisSnapshot snapshot)
    {
        ImGui.TableNextRow();

        ImGui.TableNextColumn();

        var ticked = chosen.Contains(mod.Directory);

        if (ImGui.Checkbox("###pick" + mod.Directory, ref ticked))
        {
            if (ticked) chosen.Add(mod.Directory);
            else chosen.Remove(mod.Directory);
        }

        ImGui.TableNextColumn();
        ImGui.TextUnformatted(mod.Name);

        if (ImGui.IsItemHovered()) DrawTooltip(mod, snapshot);

        if (ImGui.IsItemClicked(ImGuiMouseButton.Right)) penumbra.OpenModInPenumbra(mod.Directory);

        ImGui.TableNextColumn();
        UiHelpers.Cell(mod.Author);

        ImGui.TableNextColumn();
        UiHelpers.Cell(Categoriser.Label(mod.Category));

        ImGui.TableNextColumn();

        if (mod.Added is null) UiHelpers.TextColoured(UiHelpers.Muted, "—");
        else ImGui.TextUnformatted(Format.Ago(mod.Added));

        ImGui.TableNextColumn();
        UiHelpers.SizeCell(mod.Disk.SizeOnDisk);

        ImGui.TableNextColumn();
        UiHelpers.TextColoured(UiHelpers.Muted, mod.UsageReason);
    }

    private static void DrawTooltip(ModRecord mod, AnalysisSnapshot snapshot)
    {
        using var tooltip = ImRaii.Tooltip();

        ImGui.PushTextWrapPos(ImGui.GetFontSize() * 30f);

        ImGui.TextUnformatted(mod.Name);
        UiHelpers.TextColoured(UiHelpers.Muted, "folder: " + mod.Directory);

        ImGui.Separator();

        ImGui.TextUnformatted(mod.UsageReason);

        if (mod.Added is not null)
            ImGui.TextUnformatted(mod.AddedIsImportDate
                ? $"imported {Format.Date(mod.Added)}, {AgeBuckets.Label(mod.Age).ToLowerInvariant()}"
                : $"last changed {Format.Date(mod.Added)} (Penumbra has no import date for it)");

        ImGui.TextUnformatted($"{mod.Disk.FileCount} file(s), {Format.Bytes(mod.Disk.SizeOnDisk)}");

        if (mod.Ipc.Collections.Count > 0)
        {
            ImGui.Separator();

            foreach (var state in mod.Ipc.Collections)
            {
                if (!state.Enabled) continue;

                var use = snapshot.CollectionReach.GetValueOrDefault(
                    state.CollectionId, CollectionUse.Assigned);

                var note = use switch
                {
                    CollectionUse.Assigned => "assigned",
                    CollectionUse.InheritedByAssigned => "inherited by an assigned one",
                    CollectionUse.SelectedInPenumbra => "open in Penumbra, assigned to nobody",
                    _ => "assigned to nobody",
                };

                UiHelpers.TextColoured(UiHelpers.Muted,
                    $"on in \"{state.CollectionName}\" — {note}");
            }
        }

        UiHelpers.TextColoured(UiHelpers.Muted, "right-click to open it in Penumbra");

        ImGui.PopTextWrapPos();
    }

    // ------------------------------------------------------------------ the rest

    /// <summary>
    /// Folders in the mod directory that are not mods at all.
    ///
    /// Penumbra ignores a folder with no meta.json completely, so these are invisible in its own
    /// window while still taking up disk. The library this was built against had two, named
    /// "New folder" and "test".
    /// </summary>
    private static void DrawJunk(AnalysisSnapshot snapshot)
    {
        if (snapshot.JunkFolders.Count == 0) return;

        UiHelpers.SectionHeader($"Not mods at all ({snapshot.JunkFolders.Count})");

        UiHelpers.TextColoured(UiHelpers.Muted,
            "Folders in your mod directory with no meta.json. Penumbra ignores them entirely, so "
            + "they do nothing but take up space. This plugin never touches them; that one is yours.");

        ImGui.Spacing();

        foreach (var folder in snapshot.JunkFolders)
        {
            ImGui.Bullet();
            ImGui.TextUnformatted(folder);
        }

        ImGui.Spacing();
    }

    /// <summary>What the two steps actually do, where somebody reads it before using them.</summary>
    private static void DrawFootnote()
    {
        UiHelpers.SectionHeader("What the two steps do");

        UiHelpers.TextColoured(UiHelpers.Muted,
            "Filing away switches a mod off in every collection that has it on, then moves it to "
            + $"\"{Plugin.Config.UnusedPrefix}/\" in front of whatever folder it was already in. "
            + "Nothing leaves your disk, the whole layout is snapshotted first, and what each mod "
            + "was switched on in is written down - so the Organise tab can put the tree back and "
            + "the record says what to switch on again.");

        UiHelpers.HelpMarker(
            "The prefix goes in front rather than replacing the path, which is what makes putting "
            + "it back a matter of stripping a prefix rather than remembering where everything "
            + "was. A mod at \"Authors/Someone/Thing\" lands at \"_Unused/Authors/Someone/Thing\".");

        UiHelpers.TextColoured(UiHelpers.Muted,
            "Deleting is a separate visit. It only offers mods that have already been through the "
            + "step above, and that rule lives in the guards rather than in this window - so it "
            + "holds however the button is reached.");
    }
}
