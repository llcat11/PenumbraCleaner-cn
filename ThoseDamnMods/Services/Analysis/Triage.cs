using System;
using System.Collections.Generic;
using ThoseDamnMods.Models;

namespace ThoseDamnMods.Services.Analysis;

/// <summary>Turns every signal the scan collected into one ranked clear-out queue.</summary>
//
// Everything this works from already existed, in six different tabs: whether a mod is in service,
// whether a duplicate of it is lying about, how old it is, how big it is, whether it is starred,
// and whether it could ever be downloaded again. What did not exist was the join. Someone deciding
// what to remove had to hold all six in their head and do the arithmetic themselves, which is both
// the tedious part and the part where mistakes happen.
//
// Pure, and the weights are in one table on purpose so that an argument about the ranking is an
// argument about a dozen numbers in one place rather than about code.
public static class Triage
{
    /// <summary>What each signal is worth. The only place the ranking is decided.</summary>
    //
    // Chosen so that no single signal reaches the "fairly sure" line on its own. A mod being
    // switched off everywhere is the strongest thing the plugin knows and it is still only 45,
    // because somebody between characters has a lot of mods switched off on purpose. It takes a
    // second signal - age, or a duplicate sitting beside it - to get past 70.
    private const int DisabledEverywhere = 45;
    private const int OnlyInUnassigned = 25;
    private const int IdenticalCopyExists = 35;
    private const int SupersededByNewer = 30;
    private const int CoveredByAnother = 20;
    private const int OverTwoYears = 20;
    private const int OverAYear = 12;
    private const int ThisYear = 5;
    private const int NeverFiled = 5;
    private const int Linked = 8;
    private const int Managed = 10;
    private const int Gone = -25;
    private const int Findable = -5;
    private const int HasNote = -15;

    /// <summary>The confidence at which the UI stops calling something a guess.</summary>
    public const int FairlySure = 70;

    /// <summary>Builds the queue from a finished snapshot.</summary>
    public static TriageQueue Build(
        AnalysisSnapshot snapshot,
        IReadOnlySet<string> protectedMods,
        IReadOnlySet<string> guardedFolders)
    {
        var duplicates = Duplicates(snapshot.Duplicates);
        var entries = new List<TriageEntry>();

        var inService = 0;
        var isProtected = 0;
        var guarded = 0;

        foreach (var mod in snapshot.Mods)
        {
            // A mod the game actually loads is not a candidate, whatever else is true of it. This
            // is the one hard exclusion that is not about the user's wishes but about the facts.
            if (mod.Usage == UnusedTier.Used)
            {
                inService++;
                continue;
            }

            if (protectedMods.Contains(mod.Directory))
            {
                isProtected++;
                continue;
            }

            if (Guards.InAnyFolder(mod.Ipc.SortPath, guardedFolders))
            {
                guarded++;
                continue;
            }

            var entry = Judge(mod, duplicates);

            // A mod that scores nothing at all has no business being in a queue of things to
            // consider removing, even at the bottom of it.
            if (entry.Confidence > 0) entries.Add(entry);
        }

        entries.Sort((a, b) =>
        {
            var worth = b.Worth.CompareTo(a.Worth);

            if (worth != 0) return worth;

            var confidence = b.Confidence.CompareTo(a.Confidence);

            if (confidence != 0) return confidence;

            return string.Compare(a.Directory, b.Directory, StringComparison.OrdinalIgnoreCase);
        });

        return new TriageQueue
        {
            Entries = entries,
            SkippedInService = inService,
            SkippedProtected = isProtected,
            SkippedGuardedFolder = guarded,
        };
    }

    /// <summary>One mod's score and the sentences behind it.</summary>
    private static TriageEntry Judge(
        ModRecord mod, IReadOnlyDictionary<string, DuplicateKind> duplicates)
    {
        var reasons = new List<TriageReason>();
        var score = 0;

        void Add(string text, int weight)
        {
            if (weight == 0) return;

            reasons.Add(new TriageReason(text, weight));
            score += weight;
        }

        switch (mod.Usage)
        {
            case UnusedTier.DisabledEverywhere:
                Add("在所有收藏集中都已关闭", DisabledEverywhere);
                break;

            case UnusedTier.OnlyInUnassigned:
                Add("仅在未分配给任何人的收藏集中启用", OnlyInUnassigned);
                break;
        }

        if (duplicates.TryGetValue(mod.Directory, out var kind))
            switch (kind)
            {
                case DuplicateKind.Identical:
                    Add("另一个模组持有逐字节相同的文件", IdenticalCopyExists);
                    break;

                case DuplicateKind.SupersededVersion:
                    Add("同一模组的更新版本也已安装", SupersededByNewer);
                    break;

                case DuplicateKind.RedundantByCoverage:
                    Add("它改动的全部内容也由你在用的模组改动",
                        CoveredByAnother);
                    break;
            }

        switch (mod.Age)
        {
            case AgeBucket.OverTwoYears:
                Add("导入时间超过两年", OverTwoYears);
                break;

            case AgeBucket.OverAYear:
                Add("导入时间超过一年", OverAYear);
                break;

            case AgeBucket.ThisYear:
                Add("今年早些时候导入", ThisYear);
                break;
        }

        // Never filed anywhere and never renamed means it arrived and was never looked at again.
        // Weak on its own - plenty of people never use the sort tree - which is why it is 5.
        if (mod.Ipc.FullDefault && mod.Ipc.NameDefault)
            Add("导入后从未归档或重命名", NeverFiled);

        switch (mod.Provenance.Recoverability)
        {
            case Recoverability.Managed:
                Add($"{mod.Provenance.Source} 可以重新下载", Managed);
                break;

            case Recoverability.Linked:
                Add($"记录了网站，可以从 {mod.Provenance.Source} 重新获取",
                    Linked);
                break;

            case Recoverability.Findable:
                Add($"没有记录网站，只能依据作者 \"{mod.Author}\" 查找", Findable);
                break;

            case Recoverability.Gone:
                Add("没有任何记录说明来源 —— 删除后无法找回", Gone);
                break;
        }

        // A note is somebody writing down why they kept something. It outranks almost everything
        // else here, which is why it is the largest negative after unrecoverability.
        if (mod.Note.Length > 0)
            Add($"你给它留了备注：\"{Shorten(mod.Note)}\"", HasNote);

        // The strongest reasons first, so the headline is the best one and the negatives read as
        // the caveats they are.
        reasons.Sort((a, b) => b.Weight.CompareTo(a.Weight));

        return new TriageEntry
        {
            Directory = mod.Directory,
            Name = mod.Name,
            Author = mod.Author,
            Bytes = mod.Disk.SizeOnDisk,
            Age = mod.Age,
            Recoverability = mod.Provenance.Recoverability,
            SortPath = mod.Ipc.SortPath,
            Confidence = Math.Clamp(score, 0, 100),
            Reasons = reasons,
        };
    }

    /// <summary>Which mods a duplicate group says are the spare copy, not the keeper.</summary>
    //
    // Only non-keepers, and only where the detector is confident enough to have pre-selected the
    // row. A group whose contents differ, or that was never hashed, is shown in the Duplicates tab
    // with that caveat and has no business adding weight to a deletion queue.
    private static Dictionary<string, DuplicateKind> Duplicates(DuplicateReport report)
    {
        var spare = new Dictionary<string, DuplicateKind>(StringComparer.OrdinalIgnoreCase);

        Walk(report.Identical);
        Walk(report.Superseded);
        Walk(report.Redundant);

        return spare;

        void Walk(List<DuplicateGroup> groups)
        {
            foreach (var group in groups)
            {
                if (group.Confidence == ContentConfidence.DifferentContent) continue;

                foreach (var member in group.Members)
                {
                    if (member.Keeper) continue;

                    // The strongest claim wins when a mod turns up in more than one group, which
                    // happens when three copies of something are installed at two versions.
                    if (spare.TryGetValue(member.Directory, out var already)
                        && already <= group.Kind)
                        continue;

                    spare[member.Directory] = group.Kind;
                }
            }
        }
    }

    private static string Shorten(string note)
    {
        var text = note.Replace('\r', ' ').Replace('\n', ' ').Trim();

        return text.Length <= 50 ? text : text[..50].TrimEnd() + "...";
    }

    /// <summary>How sure the queue is, in words, for the row and the summary.</summary>
    public static string Band(int confidence) => confidence switch
    {
        >= 85 => "很可能是多余的",
        >= FairlySure => "可能是多余的",
        >= 45 => "值得一看",
        _ => "仅为猜测",
    };
}
