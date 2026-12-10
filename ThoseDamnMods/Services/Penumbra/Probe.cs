using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using ThoseDamnMods.Models;
using ThoseDamnMods.Services.Analysis;

namespace ThoseDamnMods.Services.Penumbra;

/// <summary>Establishes the things about Penumbra that cannot be read from its source.</summary>
//
// Several details of Penumbra's API are not documented and not inferable: which way round
// GetModList's dictionary is, what the elements of the settings tuple mean, and what order
// SetModPath takes its arguments in. Guessing any of them wrong would be quietly destructive, so
// the gateway refuses to send changes until the blocking ones are settled here.
//
// Everything in this probe is read-only. The SetModPath check is the interesting one: it asks
// Penumbra to set a mod's path to the path it already has, so the correct-order outcome is a no-op
// and the wrong-order outcome is an error code. Nothing can be broken by running it.
public sealed class Probe
{
    private readonly PenumbraIpc penumbra;
    private readonly PenumbraPaths paths;
    private readonly PenumbraGateway gateway;

    private readonly List<string> lines = [];

    /// <summary>Penumbra's own mod list, kept from check one so the later checks can use names.</summary>
    private Dictionary<string, string> modList = [];

    public Probe(PenumbraIpc penumbra, PenumbraPaths paths, PenumbraGateway gateway)
    {
        this.penumbra = penumbra;
        this.paths = paths;
        this.gateway = gateway;
    }

    /// <summary>Runs every check and prints the findings. Returns the lines for the report file.</summary>
    public List<string> Run()
    {
        lines.Clear();

        Say($"Penumbra：{penumbra.StateDescription}");

        if (!penumbra.Installed)
        {
            Say("没有它就无法检查其他内容。");
            return lines;
        }

        CheckApiVersion();
        CheckConfigFolder();
        CheckModRoot();
        var directories = CheckModList();
        CheckCollections();
        CheckChangedItems(directories);
        CheckErrorCodes();
        CheckLocalDatabase();
        CheckCollectionFiles();
        CheckSetModPathArgumentOrder(directories);
        ReportTrySetMod();

        Plugin.Config.ProbedAtUnixMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        Plugin.Config.Save();

        Say(Plugin.Config.ProbeSatisfied
            ? "就绪：所有阻塞项均已确认，可以应用改动。"
            : "仍被阻塞：本插件目前只读，不会改动任何内容。");

        return lines;
    }

    // ------------------------------------------------------------------ checks

    private void CheckApiVersion()
    {
        var version = penumbra.ApiVersion();

        if (version is null)
        {
            Fail("API 版本：Penumbra 没有响应。");
            return;
        }

        Plugin.Config.ProbedApiBreaking = version.Value.Breaking;
        Plugin.Config.ProbedApiFeatures = version.Value.Features;

        if (version.Value.Breaking == PenumbraIpc.ExpectedBreaking)
            Say($"API 版本：v{version.Value.Breaking}.{version.Value.Features}，符合预期。");
        else
            Fail($"API 版本：v{version.Value.Breaking}.{version.Value.Features}，但本插件"
               + $"是为 v{PenumbraIpc.ExpectedBreaking} 编写的。它不会改动任何内容。");
    }

    private void CheckConfigFolder()
    {
        var dir = paths.ConfigDir;

        if (dir is null)
        {
            Fail("配置文件夹：未找到。请在设置中手动指定。");

            foreach (var candidate in paths.Candidates())
                Say("    已查找 " + candidate);

            return;
        }

        Say("配置文件夹：" + dir);

        var collections = paths.CollectionsDir;

        if (collections is not null && Directory.Exists(collections))
        {
            try
            {
                var live = 0;

                foreach (var file in Directory.EnumerateFiles(collections, "*.json"))
                    if (!file.EndsWith(".bak", StringComparison.OrdinalIgnoreCase)) live++;

                Say($"    磁盘上有 {live} 个收藏集文件");
            }
            catch (Exception ex)
            {
                Say("    无法列出收藏集文件夹：" + ex.Message);
            }
        }
    }

    /// <summary>
    /// Copies Penumbra's database, reads it, and says whether the dates make sense.
    ///
    /// The year check is the interesting half. Penumbra stores unix milliseconds; read as seconds
    /// by mistake, every date in the library lands near 1970 and the whole Added feature silently
    /// files eight hundred mods under one folder. Checking the newest date catches that at once.
    ///
    /// Penumbra's own file is never opened - a copy is, read-only - so this cannot disturb it even
    /// though the game is running.
    /// </summary>
    private void CheckLocalDatabase()
    {
        var db = paths.ModDataDb;

        if (db is null || !File.Exists(db))
        {
            Say("导入日期：不存在 mod_data.db，因此会显示为不可用。");
            return;
        }

        try
        {
            Say($"导入日期：mod_data.db 大小为 {Format.Bytes(new FileInfo(db).Length)}。");
        }
        catch (Exception ex)
        {
            Say("导入日期：无法测量 mod_data.db：" + ex.Message);
        }

        var result = Disk.LocalDataSnapshot.Load(db, Storage.PathFor("temp"), CancellationToken.None);

        if (!result.HasDates)
        {
            Fail("    " + result.Note);
            return;
        }

        Say($"    {result.Note}，共 {result.ByDirectory.Count} 个模组。");

        if (result.DatesLookLikeSeconds)
        {
            Fail($"    读取到的最新导入日期为 {result.NewestImport:yyyy-MM-dd}，"
               + "这显然过早。数值的单位读取有误，因此暂时不显示日期，"
               + "而不是显示错误的结果。请报告此问题。");

            return;
        }

        Say($"    最新导入日期为 {result.NewestImport:yyyy-MM-dd}，看起来合理。");
    }

    /// <summary>Reports which collections anything is actually assigned to.</summary>
    //
    // The second unused tier rests entirely on this. If it says a collection is assigned to nobody
    // and the user knows it is, the reading is wrong and the tier should be ignored - so the probe
    // names them rather than leaving it to be inferred from a list of mods.
    private void CheckCollectionFiles()
    {
        var layout = CollectionFileReader.Read(paths.CollectionsDir, paths.ActiveCollectionsFile);

        if (!layout.Read)
        {
            Fail("收藏集分配：" + layout.Note);
            return;
        }

        Say("收藏集分配：" + layout.Note + "。");

        var reach = Analysis.UsageAnalyser.Reach(layout);
        var unassigned = new List<string>();

        foreach (var pair in reach)
        {
            if (pair.Value is CollectionUse.Assigned or CollectionUse.InheritedByAssigned) continue;

            var name = layout.Collections.TryGetValue(pair.Key, out var facts) && facts.Name.Length > 0
                ? facts.Name
                : pair.Key.ToString()[..8];

            unassigned.Add(pair.Value == CollectionUse.SelectedInPenumbra
                ? $"{name}（已在 Penumbra 中打开）"
                : name);
        }

        if (unassigned.Count == 0)
        {
            Say("    每个收藏集都已分配给某物。");
            return;
        }

        Say($"    未分配给任何人：{string.Join(", ", unassigned)}。");
        Say("    请对照 Penumbra 的“收藏集”标签页核对该列表。如果其中有正在使用的项，"
          + "说明第二层未使用判定读取有误，应忽略它。");

        foreach (var problem in layout.Problems)
            Say($"    {problem.File}：{problem.Message}");
    }

    private void CheckModRoot()
    {
        var fromIpc = penumbra.GetModDirectory();
        var fromConfig = paths.ModDirectoryFromConfig();

        Say($"模组目录（来自 Penumbra）：{Describe(fromIpc)}");
        Say($"模组目录（来自配置文件）：{Describe(fromConfig)}");

        if (!string.IsNullOrWhiteSpace(fromIpc)
            && !string.IsNullOrWhiteSpace(fromConfig)
            && !string.Equals(fromIpc.TrimEnd('\\', '/'), fromConfig.TrimEnd('\\', '/'),
                StringComparison.OrdinalIgnoreCase))
            Say("    两者不一致；以 Penumbra 自己的答案为准");
    }

    /// <summary>The entries whose key and value differ, which are the only telling ones.</summary>
    //
    // Yields nothing rather than falling back to the whole list: "no entry differs" is a real
    // answer that the caller words honestly, and quietly sampling identical pairs is exactly how
    // this check came back inconclusive the first time it was run for real.
    private static IEnumerable<KeyValuePair<string, string>> Revealing(
        IReadOnlyDictionary<string, string> list)
    {
        foreach (var pair in list)
            if (!string.Equals(pair.Key, pair.Value, StringComparison.Ordinal))
                yield return pair;
    }

    /// <summary>
    /// Settles which side of GetModList's dictionary is the folder name.
    ///
    /// Blocking, because every single thing in this plugin is keyed by the folder name. Getting it
    /// backwards would not fail loudly; it would simply find nothing, for every mod.
    /// </summary>
    private List<string> CheckModList()
    {
        var list = penumbra.GetModList();

        modList = list;

        Say($"模组列表：{list.Count} 项。");

        if (list.Count == 0) return [];

        var root = penumbra.GetModDirectory();

        if (string.IsNullOrWhiteSpace(root)) root = paths.ModDirectoryFromConfig() ?? "";

        var keys = new List<string>();
        var values = new List<string>();
        var keysAreFolders = 0;
        var valuesAreFolders = 0;
        var tested = 0;

        // Sampled from the entries whose two sides differ, not from the first five.
        //
        // The first run of this probe came back inconclusive, and for a reason worth keeping: in
        // most libraries a mod's folder name and its display name are the same string, so whichever
        // side is the folder, both sides exist on disk and the test proves nothing. 143 of the 854
        // mods it was run against do differ - a folder cannot hold the "/" in "Butt Bongo /paintred"
        // - and those are the only entries that can answer the question.
        foreach (var pair in Revealing(list))
        {
            if (tested++ >= 5) break;

            keys.Add(pair.Key);
            values.Add(pair.Value);

            if (root.Length == 0) continue;

            try
            {
                if (Directory.Exists(Path.Combine(root, pair.Key))) keysAreFolders++;
                if (Directory.Exists(Path.Combine(root, pair.Value))) valuesAreFolders++;
            }
            catch (Exception)
            {
                // A name that is not a legal path simply is not a folder.
            }
        }

        if (tested == 0)
        {
            Say("    每一项两侧的文本都相同，因此在这里无法区分。"
              + "键被用作文件夹名，而扫描能找到每个模组，"
              + "这从另一条路径提供了相同的证据。");

            return new List<string>(list.Keys);
        }

        Say($"    键示例：   {string.Join(" | ", keys)}");
        Say($"    值示例：{string.Join(" | ", values)}");

        if (root.Length == 0)
        {
            Fail("    没有模组目录，无法判断哪一侧是文件夹名。");
            return [];
        }

        if (keysAreFolders > valuesAreFolders)
        {
            Say($"    键确实是文件夹名（{tested} 个中有 {keysAreFolders} 个存在于磁盘），与假设一致。");

            var directories = new List<string>(list.Keys);
            return directories;
        }

        if (valuesAreFolders > keysAreFolders)
        {
            Fail($"    值才是文件夹名（{tested} 个中有 {valuesAreFolders} 个），而不是键。"
               + "本插件假设键是文件夹名。请勿信任其结果，并请报告此问题。");

            return new List<string>(list.Values);
        }

        Fail($"    无法定论：有 {keysAreFolders} 个键和 {valuesAreFolders} 个值作为文件夹存在。");

        return new List<string>(list.Keys);
    }

    /// <summary>
    /// Prints one mod's settings tuple in full, so the element order can be checked by eye.
    ///
    /// This is the one that most needs a human. If "Enabled" is actually reading some other element,
    /// the unused list would name mods that are in daily use, and someone could clean away work they
    /// wanted. The probe prints a mod the user can go and look at in Penumbra's own window.
    /// </summary>
    private void CheckCollections()
    {
        var collections = penumbra.GetCollections();

        Say($"收藏集：{collections.Count} 个。");

        if (collections.Count == 0) return;

        foreach (var collection in collections)
        {
            var raw = penumbra.GetAllModSettingsRaw(collection.Key, false);

            if (raw is null)
            {
                Say($"    \"{collection.Value}\"：没有响应。");
                continue;
            }

            var settings = ModSettingsReader.Read(raw, out var note);

            Say($"    \"{collection.Value}\"：{note}。");

            if (settings.Count == 0) continue;

            var enabled = 0;

            foreach (var pair in settings)
                if (pair.Value.Enabled) enabled++;

            Say($"        读取到 {settings.Count} 个设置中有 {enabled} 个为启用。");

            // Spell out one row so the tuple's element order can be confirmed against Penumbra's
            // own window.
            var shown = 0;

            foreach (var pair in settings)
            {
                if (!pair.Value.Enabled) continue;
                if (shown++ >= 1) break;

                Say($"        请在 Penumbra 中检查 \"{pair.Key}\"：那里应显示为已启用。");
            }

            if (enabled == 0 && settings.Count > 0)
                Fail("        在此收藏集中没有读取到任何启用项。如果 Penumbra 显示有模组"
                   + "在该收藏集中启用，则说明设置元组读取有误 —— 请报告此问题。");

            // One collection is enough to judge the shape.
            return;
        }
    }

    private void CheckChangedItems(List<string> directories)
    {
        if (directories.Count == 0) return;

        var strategy = Plugin.Config.ChangedItemsStrategy;
        var described = 0;
        var withIcons = 0;
        var tried = 0;
        var distinct = new HashSet<ChangedItemIcon>();

        foreach (var directory in directories)
        {
            if (tried++ >= 25) break;

            var payload = penumbra.GetChangedItems(directory);

            if (payload.Count == 0) continue;

            if (described < 2)
            {
                described++;

                foreach (var pair in payload)
                {
                    Say($"\"{directory}\" 的改动项：\"{pair.Key}\" => {Ipc.Describe(pair.Value)}");
                    break;
                }
            }

            var icons = ChangedItemReader.ReadIcons(payload, ref strategy);

            if (icons.Count > 0) withIcons++;

            foreach (var icon in icons) distinct.Add(icon);
        }

        Plugin.Config.ChangedItemsStrategy = strategy;

        if (strategy is ChangedItemsStrategy.Unreadable or ChangedItemsStrategy.Unprobed)
            Say("改动项图标：无法读取。类型改为根据游戏路径推断，"
              + "在本插件开发所用的库中，854 个模组里有 852 个能正确定位，因此没有损失。");
        else
            Say($"改动项图标：读取方式为 {strategy}；{tried} 个模组中有 {withIcons} 个包含图标。"
              + $"看到的图标：{string.Join(", ", distinct)}");
    }

    /// <summary>Confirms our error-code mapping by asking about a mod that cannot exist.</summary>
    private void CheckErrorCodes()
    {
        var (code, _, _, _) = penumbra.GetModPath("###TdmdNoSuchMod###");

        Say(code == PenumbraEc.ModMissing
            ? $"错误码：缺失模组返回 {code}，符合预期。"
            : $"错误码：缺失模组返回了 {code}，而预期是 ModMissing。"
              + "错误码映射可能已经变化。");
    }

    /// <summary>
    /// Confirms SetModPath's argument order without changing anything.
    ///
    /// The call is typed (string, string, string, int) and the parameter order is not documented.
    /// Asking Penumbra to set a mod's path to the path it already has makes both outcomes safe: the
    /// right order reports NothingChanged, and the wrong order cannot find the mod, because it
    /// would be looking for a mod named after a path.
    ///
    /// This is the only call in the whole probe that goes out through the gateway, and it is sent
    /// even with dry run on. A dry run of the check that decides whether real calls are allowed
    /// would answer nothing, and there is nothing here to protect against: no argument order makes
    /// this request change anything.
    /// </summary>
    private void CheckSetModPathArgumentOrder(List<string> directories)
    {
        if (directories.Count == 0)
        {
            Fail("SetModPath 参数顺序：至少需要一个模组才能检查。");
            return;
        }

        // A mod that is already filed somewhere, so the path we send back is a real one. A mod at
        // the root has an empty path, and an empty path is not something to judge an order on.
        string? directory = null;
        var current = "";
        var atDefault = 0;
        var filed = 0;

        foreach (var dir in directories)
        {
            var (code, path, full, _) = penumbra.GetModPath(dir);

            if (full) atDefault++;
            else filed++;

            if (directory is not null) continue;
            if (code is not PenumbraEc.Success and not PenumbraEc.NothingChanged) continue;
            if (string.IsNullOrWhiteSpace(path)) continue;

            directory = dir;
            current = path;
        }

        Say($"    {atDefault} 个模组从未手动归档过，{filed} 个归档过。");

        if (directory is null)
        {
            // Every mod sits at the root, which is the ordinary state of a library nobody has
            // organised yet - and also the library this plugin is for. Filing one mod into a folder
            // in Penumbra's own window gives the probe something to send back.
            Fail("SetModPath 参数顺序：所有模组都在根目录，因此没有可回传的路径。"
               + "请在 Penumbra 自己的窗口中把一个模组拖进文件夹，然后再次运行此检查。");
            return;
        }

        var name = modList.TryGetValue(directory, out var found) ? found : directory;

        Say($"SetModPath 参数顺序：请求 Penumbra 将 \"{name}\" 放到它当前所在的位置，"
          + $"即 \"{current}\"。不会发生任何改动。");

        var (result, explanation) = gateway.ProbeSetModPathOrder(directory, name, current);

        var accepted = result is PenumbraEc.NothingChanged or PenumbraEc.Success;

        if (accepted) Say($"    {result}：{explanation}");
        else Fail($"    {result}：{explanation}");

        // Read it back before judging, because where the mod actually ended up is better evidence
        // than what the call returned.
        //
        // Penumbra answers Success rather than NothingChanged here, and demanding NothingChanged
        // left the order permanently unconfirmed on a real install - which kept the whole plugin
        // read-only over a reply that was never wrong, only differently worded. The question the
        // check exists to answer is whether the arguments went where they were meant to, and a
        // wrong order cannot both be accepted and leave the mod exactly where it was: it would
        // have been refused as a missing mod, or it would have filed the mod under some other
        // path. So the re-read decides, and the return code only has to not be an error.
        var (after, path2, _, _) = penumbra.GetModPath(directory);

        var unmoved = string.Equals(path2, current, StringComparison.Ordinal);

        // Recorded only on the good answer, and cleared on a bad one. A plugin that remembered a
        // confirmation from before a Penumbra update would be worse than one that never had it.
        Plugin.Config.SetModPathArgOrderConfirmed = accepted && unmoved;

        if (unmoved)
            Say($"    之后它仍然位于 \"{current}\"，这本就应该 —— 因此"
              + "参数发送到了正确的位置。");
        else
            Fail($"    警告：它现在位于 \"{path2}\"（代码 {after}）。参数顺序有误。"
               + "请手动将它放回原处；在问题解决前不会发送任何改动。");
    }

    /// <summary>
    /// Says where the TrySetMod question stands. The answer needs its own command.
    /// </summary>
    //
    // Unlike the path check there is no safe no-op here: every call to TrySetMod either switches a
    // mod or changes what it inherits, and which of the two is precisely what is unknown. So it
    // needs a collection the user has told us is a throwaway, and that is a decision nobody should
    // be asked to make in the middle of a twelve-check probe.
    private void ReportTrySetMod()
    {
        if (Plugin.Config.TrySetModMeaning != TrySetModMeaning.Unknown)
        {
            Say($"TrySetMod 的标志：已确认为 {Plugin.Config.TrySetModMeaning}。");
            return;
        }

        Say("TrySetMod 的标志：尚未确认。Penumbra 没有说明它表示"
          + "“启用”还是“继承”，而两者效果相反 —— 如果读成"
          + "错误的一项，关闭模组反而会让它保持启用。此问题会在扫描后自动确认，"
          + "除非在设置中关闭了自动确认；\"/tdmods trysetmod\" 可手动执行，"
          + "在此之前本插件不会开启或关闭任何模组。");
    }

    // ------------------------------------------------------------------ the enable flag

    /// <summary>
    /// Learns what TrySetMod's flag controls, on a collection the user named. Mutating.
    /// </summary>
    //
    // The most dangerous unknown in the plugin, and the only check that cannot be made safe by what
    // it asks for. So it is made safe by where it asks: a collection nothing is assigned to, read
    // off Penumbra's own collection files rather than taken on trust, so whichever way the flag
    // goes, nothing the user is wearing changes.
    //
    // Reads the state, sends one call with false, reads again, works out which field moved, puts it
    // back, and verifies the restore. The finding is recorded only if the restore verified: a probe
    // that leaves a collection altered has not established anything worth keeping.
    public List<string> CheckEnableFlag(string collectionName, bool confirmed)
    {
        lines.Clear();

        if (!penumbra.Ready)
        {
            Fail($"TrySetMod：{penumbra.StateDescription}");
            return lines;
        }

        var layout = CollectionFileReader.Read(paths.CollectionsDir, paths.ActiveCollectionsFile);

        if (!layout.Read)
        {
            Fail("TrySetMod：无法读取 Penumbra 的收藏集文件，因此无法确认是否有任何内容"
               + "分配给了收藏集。" + layout.Note);
            return lines;
        }

        // Naming one is now optional. It was the only way to run this at first, which made a
        // check the plugin could make for itself into a thing the user had to look up.
        if (string.IsNullOrWhiteSpace(collectionName))
        {
            var picked = UsageAnalyser.SafeToExperimentIn(layout, out var why);

            if (picked is null)
            {
                Fail("TrySetMod：" + why);
                return lines;
            }

            Say($"TrySetMod：使用 \"{picked.Name}\" —— {why}");

            return RunExperiment(picked, confirmed);
        }

        var target = Find(layout, collectionName);

        if (target is null)
        {
            Fail($"TrySetMod：不存在名为 \"{collectionName}\" 的收藏集。");

            foreach (var candidate in Unassigned(layout))
                Say("    未分配给任何人的收藏集：" + candidate);

            return lines;
        }

        var reach = UsageAnalyser.Reach(layout);

        if (!reach.TryGetValue(target.Id, out var use) || use != CollectionUse.Unassigned)
        {
            Fail($"TrySetMod：\"{target.Name}\" 正在使用中（{use}）。此检查需要一个"
               + "既未分配给任何人、也没有被继承的收藏集，因为无论标志的含义如何，"
               + "其中的一个模组都会发生变化。");

            foreach (var candidate in Unassigned(layout))
                Say("    可以使用：" + candidate);

            return lines;
        }

        return RunExperiment(target, confirmed);
    }

    /// <summary>
    /// Settles the flag without being told which collection to use, or asked twice.
    ///
    /// Everything the manual command makes the user supply, this works out: which collection is
    /// safe to experiment in, and that there is a mod in it to experiment on. The safety is not
    /// relaxed to get there — the collection still has to be one nothing is assigned to and
    /// nothing inherits from, the prior state is still put back, and the restore is still verified
    /// before anything is recorded. What is dropped is the typing, not a check.
    /// </summary>
    public List<string> AutoSettle(CollectionLayout layout)
    {
        lines.Clear();

        if (Plugin.Config.TrySetModMeaning != TrySetModMeaning.Unknown) return lines;

        if (!penumbra.Ready)
        {
            Fail($"TrySetMod：{penumbra.StateDescription}");
            return lines;
        }

        if (!layout.Read)
        {
            Fail("TrySetMod：无法读取 Penumbra 的收藏集文件，因此无法说明"
               + $"哪个收藏集可以安全使用。{layout.Note}");

            return lines;
        }

        var target = UsageAnalyser.SafeToExperimentIn(layout, out var why);

        if (target is null)
        {
            Fail("TrySetMod：" + why);
            return lines;
        }

        Say($"正在确认 TrySetMod 标志的含义，使用 \"{target.Name}\" —— {why}");

        return RunExperiment(target, confirmed: true);
    }

    /// <summary>The experiment itself: switch one mod off, see what moved, put it back.</summary>
    private List<string> RunExperiment(CollectionFileFacts target, bool confirmed)
    {
        var settings = ModSettingsReader.Read(
            penumbra.GetAllModSettingsRaw(target.Id, false), out var note);

        if (note.Length > 0) Say("    读取其设置：" + note);

        string? directory = null;

        foreach (var pair in settings)
            if (pair.Value.Enabled && (directory is null
                                       || string.CompareOrdinal(pair.Key, directory) < 0))
                directory = pair.Key;

        if (directory is null)
        {
            Fail($"TrySetMod：\"{target.Name}\" 中没有任何启用的模组，因此没有可关闭的对象。"
               + "请在 Penumbra 自己的窗口中启用其中一个模组后重试。");
            return lines;
        }

        var name = modList.TryGetValue(directory, out var found) ? found : directory;
        var before = settings[directory];

        Say($"TrySetMod：\"{target.Name}\" 未分配给任何人，且 \"{name}\" 在该收藏集中"
          + $"处于启用状态（继承：{before.Inherited}）。");

        if (!confirmed)
        {
            Say("    这是唯一会改动内容的检查。它会以标志为 false 调用 TrySetMod，"
              + "读取发生的变动，然后立即恢复原状。运行 "
              + $"\"/tdmods trysetmod {target.Name} confirm\" 以继续。");

            return lines;
        }

        var (code, detail) = gateway.ProbeTrySetMod(target.Id, directory, name, false);

        Say("    " + detail);

        if (code is not PenumbraEc.Success and not PenumbraEc.NothingChanged)
        {
            Fail($"    Penumbra 拒绝了调用（{code}），因此没有获得任何结论，也没有发生"
               + "任何改动。该标志仍未确认。");
            return lines;
        }

        var after = ReadOne(target.Id, directory);

        if (after is null)
        {
            Fail("    无法回读设置，因此不知道发生了什么变化。请在 Penumbra 自己的窗口中检查"
               + $"\"{name}\"。");
            return lines;
        }

        var meaning = Decide(before, after.Value);

        Say($"    之前：启用 {before.Enabled}，继承 {before.Inherited}");
        Say($"    之后：启用 {after.Value.Enabled}，继承 {after.Value.Inherited}");

        // Put it back first and judge afterwards. A finding is worth nothing next to a collection
        // left in a state the user did not choose.
        var (restoreCode, restoreDetail) = gateway.ProbeTrySetMod(target.Id, directory, name, true);

        Say("    正在恢复：" + restoreDetail);

        var restored = ReadOne(target.Id, directory);

        var ok = restoreCode is PenumbraEc.Success or PenumbraEc.NothingChanged
                 && restored is not null
                 && restored.Value.Enabled == before.Enabled
                 && restored.Value.Inherited == before.Inherited;

        if (!ok)
        {
            Fail($"    恢复未通过验证。请手动把 \"{name}\" 放回"
               + $"\"{target.Name}\"（原状态为启用 {before.Enabled}，继承 "
               + $"{before.Inherited}）。没有记录任何结论。");
            return lines;
        }

        Say("    并且已完全恢复原样。");

        if (meaning == TrySetModMeaning.Unknown)
        {
            Fail("    但两个字段都没有变化，因此标志的含义仍然未知。网关"
               + "保持关闭。");
            return lines;
        }

        Plugin.Config.TrySetModMeaning = meaning;
        Plugin.Config.ProbedAtUnixMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        Plugin.Config.Save();

        Say(meaning == TrySetModMeaning.Enabled
            ? "    该标志表示“启用”。现在允许关闭模组。"
            : "    该标志表示“继承”。本插件不会通过它关闭模组，"
              + "因为它做不到。");

        Say(Plugin.Config.ProbeSatisfied
            ? "就绪：所有阻塞项均已确认。"
            : "仍被阻塞：运行 \"/tdmods probe\" 查看剩余项。");

        return lines;
    }

    /// <summary>Which field moved when the flag went to false, and so what the flag controls.</summary>
    private static TrySetModMeaning Decide(RawModSetting before, RawModSetting after)
    {
        // Switched on, then off: the flag is the mod's own enabled state.
        if (before.Enabled && !after.Enabled) return TrySetModMeaning.Enabled;

        // Still on, but no longer inheriting: the flag was inheritance all along, and passing false
        // to switch a mod off would have left it on.
        if (after.Enabled && before.Inherited && !after.Inherited) return TrySetModMeaning.Inherit;

        // Inheritance moved while the mod stayed on, whichever way round.
        if (before.Inherited != after.Inherited && before.Enabled == after.Enabled)
            return TrySetModMeaning.Inherit;

        return TrySetModMeaning.Unknown;
    }

    private RawModSetting? ReadOne(Guid collectionId, string directory)
    {
        var settings = ModSettingsReader.Read(
            penumbra.GetAllModSettingsRaw(collectionId, false), out _);

        return settings.TryGetValue(directory, out var one) ? one : null;
    }

    private static CollectionFileFacts? Find(CollectionLayout layout, string name)
    {
        foreach (var pair in layout.Collections)
            if (string.Equals(pair.Value.Name, name, StringComparison.OrdinalIgnoreCase))
                return pair.Value;

        return null;
    }

    private static List<string> Unassigned(CollectionLayout layout)
    {
        var reach = UsageAnalyser.Reach(layout);
        var names = new List<string>();

        foreach (var pair in layout.Collections)
            if (reach.TryGetValue(pair.Key, out var use) && use == CollectionUse.Unassigned)
                names.Add($"\"{pair.Value.Name}\"（{pair.Value.EnabledMods.Count} 个已启用）");

        names.Sort(StringComparer.OrdinalIgnoreCase);

        return names;
    }

    // ------------------------------------------------------------------ output

    private static string Describe(string? value) =>
        string.IsNullOrWhiteSpace(value) ? "（无）" : value;

    /// <summary>
    /// While set, findings are kept and logged but not printed in chat.
    ///
    /// For the run nobody asked for. A probe the user typed should answer in front of them, but
    /// the same thirty lines arriving unbidden after every first scan is a wall of text about
    /// something that worked. Quiet runs still write the report file, and still say the one line
    /// that matters.
    /// </summary>
    public bool Quiet { get; set; }

    private void Say(string line)
    {
        lines.Add(line);

        if (Quiet) Svc.Log.Information("TDMD 探测：" + line);
        else Svc.Chat.Print("[TDMD] " + line);
    }

    private void Fail(string line)
    {
        lines.Add("! " + line);

        // Quiet covers failures too, rather than letting them through. A run nobody asked for
        // that answers with half a dozen red lines is the thing being avoided, and the caller
        // says in one line whether it worked and where to read the rest.
        if (Quiet) Svc.Log.Warning("TDMD 探测：" + line);
        else Svc.Chat.PrintError("[TDMD] " + line);
    }
}
