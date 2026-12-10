using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using ThoseDamnMods.Models;
using ThoseDamnMods.Services.Disk;
using ThoseDamnMods.Services.Penumbra;

namespace ThoseDamnMods.Services.Organise;

/// <summary>Removes leftover files from inside mod folders, after backing each mod up.</summary>
//
// The only file in this plugin that deletes anything inside Penumbra's mod directory, and written
// to be obviously that. Everywhere else the promise is that the mod folders are read and never
// written; this is the single, named exception, and the architecture test allows File.Delete here
// and in three other files that only ever touch their own temp copies.
//
// What makes it defensible rather than merely careful:
//
//   - the whole mod is packed into a .pmp first, through the same archiver deletion uses, so the
//     recovered folder is the folder as it was and not a reconstruction;
//   - a mod whose backup could not be verified is skipped entirely, never partially swept;
//   - only the two kinds the caller asked for are removed, and only files the sweep itself found,
//     re-checked against the mod folder at the moment of deletion;
//   - nothing is removed outside the mod's own folder, checked by full path rather than by trusting
//     the relative path that came out of the report.
public sealed class FileSweeper
{
    private readonly PenumbraIpc penumbra;
    private readonly PenumbraGateway gateway;
    private readonly Action onSwept;

    private readonly List<ModOrphans> queue = [];
    private HashSet<OrphanKind> kinds = [];
    private IReadOnlySet<string> backedUp = new HashSet<string>();
    private string modRoot = "";
    private int cursor;
    private int filesRemoved;
    private long bytesRemoved;
    private int modsDone;
    private int skipped;

    public FileSweeper(PenumbraIpc penumbra, PenumbraGateway gateway, Action onSwept)
    {
        this.penumbra = penumbra;
        this.gateway = gateway;
        this.onSwept = onSwept;
    }

    public bool IsSweeping { get; private set; }

    public int Done => cursor;

    public int Total => queue.Count;

    public string LastResult { get; private set; } = "";

    public bool LastWasTrouble { get; private set; }

    /// <summary>Where the pre-sweep backups go. Same folder deletion uses.</summary>
    public static string BackupFolder() =>
        Plugin.Config.BackupDirectory.Length > 0
            ? Plugin.Config.BackupDirectory
            : Storage.EnsureDir("backups");

    /// <summary>Backs the mods up, then starts removing. Returns false when it will not start.</summary>
    public bool Start(
        IReadOnlyList<ModOrphans> picked,
        IReadOnlyList<ModRecord> mods,
        string root,
        IReadOnlySet<OrphanKind> wanted)
    {
        if (IsSweeping) return false;

        if (picked.Count == 0 || wanted.Count == 0)
        {
            Finish("没有勾选任何内容，因此没有改动任何东西。", true);
            return false;
        }

        if (penumbra.State != PenumbraState.Ready)
        {
            Finish("Penumbra 尚未就绪，因此没有改动任何东西。", true);
            return false;
        }

        // Never, under any circumstances, the kinds that are not offered. The UI does not let them
        // be chosen; this is here so that a future caller cannot either.
        var kept = new HashSet<OrphanKind>();

        foreach (var kind in wanted)
            if (kind is OrphanKind.SourceMaterial or OrphanKind.Unreferenced) kept.Add(kind);

        if (kept.Count == 0)
        {
            Finish("只勾选了 Penumbra 的备份和预览，这些永远不会"
                 + "被删除。没有改动任何东西。", true);
            return false;
        }

        var records = Records(picked, mods);

        if (records.Count == 0)
        {
            Finish("勾选的模组都不在当前扫描结果中。没有改动任何东西。", true);
            return false;
        }

        // The backup is the part that can actually fail, so it happens before anything is removed
        // and its result decides whether the sweep runs at all. Same archiver, same verification -
        // each .pmp is reopened and its entries compared before any mod counts as backed up.
        var archiver = new ModArchiver((message, ex) => Svc.Log.Warning(ex, message));
        var destination = Path.Combine(
            BackupFolder(), $"before-sweep-{DateTime.Now:yyyyMMdd-HHmmss}.zip");

        var archive = archiver.Archive(records, root, destination, CancellationToken.None);

        if (!archive.Ok)
        {
            Finish("未删除任何内容：" + archive.Why, true);
            return false;
        }

        backedUp = archive.Backed;

        queue.Clear();

        foreach (var mod in picked)
        {
            // A mod the backup could not account for is left completely alone rather than swept
            // partially. There is no half-measure worth having here.
            if (!backedUp.Contains(mod.Directory))
            {
                skipped++;
                continue;
            }

            queue.Add(mod);
        }

        if (queue.Count == 0)
        {
            Finish("备份无法覆盖任何勾选的模组，因此没有"
                 + "删除任何内容。", true);
            return false;
        }

        kinds = kept;
        modRoot = root;
        cursor = 0;
        filesRemoved = 0;
        bytesRemoved = 0;
        modsDone = 0;
        LastResult = "";
        LastWasTrouble = false;
        IsSweeping = true;

        Svc.Log.Information(
            $"TDMD: 已将 {queue.Count} 个模组备份到 \"{archive.Path}\"，正在清理。");

        return true;
    }

    public void Cancel()
    {
        if (!IsSweeping) return;

        Finish($"在完成 {queue.Count} 个模组中的 {modsDone} 个后停止；"
             + $"已删除 {filesRemoved} 个文件，共 {Format.Bytes(bytesRemoved)}。", false);
    }

    /// <summary>One mod per frame. Called from the plugin's framework tick.</summary>
    public void Tick()
    {
        if (!IsSweeping) return;

        if (cursor >= queue.Count)
        {
            var note = skipped > 0
                ? $" {skipped} 个模组因备份无法覆盖而被跳过。"
                : "";

            Finish($"已从 "
                 + $" {modsDone} 个模组中删除 {filesRemoved} 个文件，共 {Format.Bytes(bytesRemoved)}。" + note, skipped > 0);
            return;
        }

        var mod = queue[cursor++];

        SweepOne(mod);

        modsDone++;
    }

    private void SweepOne(ModOrphans mod)
    {
        var folder = Path.GetFullPath(Path.Combine(modRoot, mod.Directory));
        var removed = 0;

        foreach (var file in mod.Files)
        {
            if (!kinds.Contains(file.Kind)) continue;

            var full = Path.GetFullPath(Path.Combine(folder, file.Relative));

            // The relative path came out of our own report, but it has been through JSON and a
            // round trip since, and this is a delete. Nothing outside the mod's own folder is
            // touched whatever the path says.
            if (!full.StartsWith(folder + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            {
                Svc.Log.Warning(
                    $"TDMD: 拒绝删除 \"{full}\"，因为它不在 \"{folder}\" 内。");
                continue;
            }

            if (Plugin.Config.DryRun)
            {
                Svc.Log.Information($"TDMD: 演练模式 —— 本应删除 \"{full}\"。");

                removed++;
                filesRemoved++;
                bytesRemoved += file.Bytes;
                continue;
            }

            try
            {
                if (!File.Exists(full)) continue;

                File.Delete(full);

                removed++;
                filesRemoved++;
                bytesRemoved += file.Bytes;
            }
            catch (Exception ex)
            {
                Svc.Log.Warning(ex, $"TDMD: 无法删除 \"{full}\"。");
            }
        }

        if (removed == 0) return;

        // Penumbra caches what it read off disk, so a mod whose files have changed underneath it
        // has to be told. Through the gateway like everything else.
        var reload = gateway.Reload(mod.Directory, mod.Name);

        if (!reload.Ok)
            Svc.Log.Warning(
                $"TDMD: 已从 \"{mod.Directory}\" 删除 {removed} 个文件，但 Penumbra 无法"
                + $"重新加载它：{reload.Detail}");
    }

    private static List<ModRecord> Records(
        IReadOnlyList<ModOrphans> picked, IReadOnlyList<ModRecord> mods)
    {
        var wanted = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var mod in picked) wanted.Add(mod.Directory);

        var records = new List<ModRecord>();

        foreach (var mod in mods)
            if (wanted.Contains(mod.Directory)) records.Add(mod);

        return records;
    }

    private void Finish(string message, bool trouble)
    {
        IsSweeping = false;
        queue.Clear();
        cursor = 0;
        skipped = 0;
        modRoot = "";

        LastResult = message;
        LastWasTrouble = trouble;

        if (Plugin.Config.ReportToChat)
        {
            if (trouble) Svc.Chat.PrintError("[TDMD] " + message);
            else Svc.Chat.Print("[TDMD] " + message);
        }

        onSwept();
    }
}
