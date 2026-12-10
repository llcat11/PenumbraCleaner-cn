using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.CompilerServices;
using System.Threading;
using ThoseDamnMods.Models;

namespace ThoseDamnMods.Services.Disk;

/// <summary>Reads import dates out of a copy of Penumbra's database, never the original.</summary>
//
// Import dates are the one thing the user asked for that Penumbra's API does not expose at all.
// They live in mod_data.db, a LiteDB file Penumbra keeps open for writing while the game runs.
//
// Three rules, each the reason for a specific line below.
//
// 1. Penumbra's file is never opened by LiteDB. It is copied byte for byte and the COPY is opened,
//    read-only. Without ReadOnly, LiteDB will cheerfully rebuild or upgrade a file it thinks needs
//    it, and we would rather fail than rewrite even a copy of someone else's database.
//
// 2. The copy is made through a FileStream asking for FileShare.ReadWrite | FileShare.Delete, not
//    File.Copy. File.Copy asks for a stricter share than the write handle Penumbra is holding, so
//    it fails on a running game - which is the only time anyone will use this.
//
// 3. No LiteDB type appears in a field, a base type, or any member of this class reachable from
//    outside this file. Dalamud gives every plugin its own load context, so our LiteDB and
//    Penumbra's can coexist, but only while neither crosses a boundary. Field and parameter types
//    resolve when a type loads; locals resolve when a method is first called. Keeping every LiteDB
//    name inside ReadDocuments means that if the dll ever goes missing from the packaged zip, the
//    failure is one TypeLoadException out of one method, caught here and reported as "import dates
//    unavailable" - rather than the whole plugin refusing to load over a column in a table.
public static class LocalDataSnapshot
{
    private const string CollectionName = "LocalModData";

    /// <summary>How many times to retry the copy, and how long to wait between tries.</summary>
    //
    // Penumbra holds a write handle open the whole time, which our share request tolerates. The
    // only moment the file is genuinely exclusive is LiteDB's own checkpoint, which lasts
    // milliseconds, so three quick attempts beat one long stall in the middle of a scan.
    private const int CopyAttempts = 3;
    private const int CopyRetryMs = 500;

    /// <summary>Copies Penumbra's database and reads what it says about every mod.</summary>
    public static LocalDataResult Load(string? dbPath, string tempDir, CancellationToken token)
    {
        if (string.IsNullOrWhiteSpace(dbPath))
            return LocalDataResult.Failed(LocalDataOutcome.NoConfigFolder,
                "找不到 Penumbra 的配置文件夹，因此没有可读取的数据库");

        try
        {
            if (!File.Exists(dbPath))
                return LocalDataResult.Failed(LocalDataOutcome.FileMissing,
                    "Penumbra 尚未写入其本地数据");
        }
        catch (Exception ex)
        {
            return LocalDataResult.Failed(LocalDataOutcome.FileMissing,
                "无法查看 mod_data.db：" + ex.Message);
        }

        var copy = Path.Combine(tempDir, $"mod_data.{Guid.NewGuid():N}.db");

        if (!TryCopy(dbPath, copy, tempDir, token, out var copyError))
            return LocalDataResult.Failed(LocalDataOutcome.CopyFailed, copyError);

        try
        {
            return ReadDocuments(copy);
        }
        catch (TypeLoadException ex)
        {
            // This is the packaging failure, and it is worth naming as one rather than blaming
            // Penumbra: nothing the user can do about it, and nothing wrong with their database.
            Svc.Log.Error(ex, "TDMD: 插件包中缺少 LiteDB。");

            return LocalDataResult.Failed(LocalDataOutcome.LibraryMissing,
                "插件打包时缺少 LiteDB，这是插件本身的错误，不是你的环境问题");
        }
        catch (FileNotFoundException ex)
        {
            Svc.Log.Error(ex, "TDMD: 无法加载 LiteDB。");

            return LocalDataResult.Failed(LocalDataOutcome.LibraryMissing,
                "插件打包时缺少 LiteDB，这是插件本身的错误，不是你的环境问题");
        }
        catch (Exception ex)
        {
            Svc.Log.Warning(ex, "TDMD: 无法打开 Penumbra 的本地数据库。");

            return LocalDataResult.Failed(LocalDataOutcome.OpenFailed,
                "无法打开 Penumbra 的数据库，格式可能已变化：" + ex.Message);
        }
        finally
        {
            Discard(copy);
        }
    }

    // ------------------------------------------------------------------ the copy

    private static bool TryCopy(
        string source,
        string target,
        string tempDir,
        CancellationToken token,
        out string error)
    {
        error = "";

        try
        {
            Directory.CreateDirectory(tempDir);
        }
        catch (Exception ex)
        {
            error = "无法创建用于复制数据库的临时文件夹：" + ex.Message;
            return false;
        }

        for (var attempt = 1; attempt <= CopyAttempts; attempt++)
        {
            token.ThrowIfCancellationRequested();

            try
            {
                // The share flags are the whole point. Penumbra has this file open for writing, so
                // anything less permissive than ReadWrite | Delete is refused while the game runs.
                using var from = new FileStream(source, FileMode.Open, FileAccess.Read,
                    FileShare.ReadWrite | FileShare.Delete);

                using var to = new FileStream(target, FileMode.Create, FileAccess.Write,
                    FileShare.None);

                from.CopyTo(to);

                return true;
            }
            catch (Exception ex)
            {
                error = $"无法复制 Penumbra 的数据库：{ex.Message}";

                Svc.Log.Debug(ex, $"TDMD: 第 {attempt} 次复制 mod_data.db 失败。");

                Discard(target);

                if (attempt < CopyAttempts) token.WaitHandle.WaitOne(CopyRetryMs);
            }
        }

        return false;
    }

    /// <summary>Deletes one of our own temporary copies, saying nothing if it is already gone.</summary>
    private static void Discard(string path)
    {
        try
        {
            if (File.Exists(path)) File.Delete(path);
        }
        catch (Exception ex)
        {
            Svc.Log.Debug(ex, $"TDMD: 无法删除 {path} 处的临时副本。");
        }
    }

    /// <summary>
    /// Removes temporary copies a previous session left behind. Called once at startup.
    ///
    /// A crash or a game kill between the copy and the delete leaves a megabyte on disk. One sweep
    /// at load keeps that from accumulating a copy per session forever.
    /// </summary>
    public static void SweepTempCopies(string tempDir)
    {
        try
        {
            if (!Directory.Exists(tempDir)) return;

            // A pattern is safe here in a way it is not in Penumbra's mod directory: these are our
            // own files, and we chose the names.
            foreach (var file in Directory.EnumerateFiles(tempDir, "mod_data.*.db"))
                Discard(file);
        }
        catch (Exception ex)
        {
            Svc.Log.Debug(ex, "TDMD: 无法清理旧的数据库副本。");
        }
    }

    // ------------------------------------------------------------------ the only LiteDB code

    /// <summary>
    /// Reads the copy. The only method in the plugin that names a LiteDB type.
    ///
    /// NoInlining matters: inlined into Load, the type references would resolve when Load is first
    /// called, and a missing dll would take the surrounding scan down instead of this one feature.
    ///
    /// Documents are read by indexing rather than mapped onto a class. A renamed or absent field
    /// then becomes a null we handle - IgnorePages and SortOrderName are already absent from most
    /// documents in a real database - instead of an exception that loses the other eight hundred.
    /// </summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static LocalDataResult ReadDocuments(string copy)
    {
        var connection = new LiteDB.ConnectionString
        {
            Filename = copy,
            Connection = LiteDB.ConnectionType.Direct,
            ReadOnly = true,
        };

        using var database = new LiteDB.LiteDatabase(connection);

        var byDirectory = new Dictionary<string, LocalModData>(StringComparer.OrdinalIgnoreCase);
        var documents = 0;
        var newest = 0L;

        foreach (var document in database.GetCollection(CollectionName).FindAll())
        {
            documents++;

            // LiteDB's own primary key. Penumbra stores the mod's folder name in it, which is how
            // everything else in this plugin is keyed. "Id" is the fallback for an older layout.
            var id = Text(document, "_id");

            if (id.Length == 0) id = Text(document, "Id");
            if (id.Length == 0) continue;

            var importMs = Number(document, "ImportDate");

            if (importMs > newest) newest = importMs;

            byDirectory[id] = new LocalModData
            {
                Id = id,
                ImportDateMs = importMs,
                LastConfigEditMs = Number(document, "LastConfigEdit"),
                Favorite = Flag(document, "Favorite"),
                IgnorePages = Flag(document, "IgnorePages"),
                Note = Text(document, "Note"),
                Folder = Text(document, "Folder"),
                LocalTags = Strings(document, "LocalTags"),
            };
        }

        if (byDirectory.Count == 0)
            return LocalDataResult.Failed(LocalDataOutcome.Empty,
                $"Penumbra 的数据库中还没有 \"{CollectionName}\" 记录");

        var newestDate = newest > 0 ? DateTimeOffset.FromUnixTimeMilliseconds(newest) : (DateTimeOffset?)null;
        var looksLikeSeconds = Analysis.AgeBuckets.LooksLikeSeconds(newestDate);

        return new LocalDataResult
        {
            Outcome = LocalDataOutcome.Ok,
            ByDirectory = byDirectory,
            DocumentCount = documents,
            NewestImport = newestDate,
            DatesLookLikeSeconds = looksLikeSeconds,
            Note = looksLikeSeconds
                ? $"读取了 {byDirectory.Count} 条记录，但最新日期为 "
                  + $"{newestDate:yyyy-MM-dd} —— 单位读取有误，因此不显示日期"
                : $"从 Penumbra 的数据库读取了 {byDirectory.Count} 条记录",
        };
    }

    // The three readers below take a BsonDocument, so they are LiteDB-typed and therefore only ever
    // called from ReadDocuments, which is itself only called from inside a try. Nothing outside this
    // file can reach them.

    private static string Text(LiteDB.BsonDocument document, string key)
    {
        if (!document.TryGetValue(key, out var value)) return "";

        return value.RawValue as string ?? "";
    }

    private static long Number(LiteDB.BsonDocument document, string key)
    {
        if (!document.TryGetValue(key, out var value)) return 0;

        return value.RawValue switch
        {
            long l => l,
            int i => i,
            double d => (long)d,
            decimal m => (long)m,

            // Should not happen, but a field stored as a date instead of a count is a change we can
            // absorb rather than a reason to lose every other mod's date.
            DateTime t => new DateTimeOffset(t.ToUniversalTime(), TimeSpan.Zero).ToUnixTimeMilliseconds(),

            _ => 0,
        };
    }

    private static bool Flag(LiteDB.BsonDocument document, string key)
    {
        if (!document.TryGetValue(key, out var value)) return false;

        return value.RawValue is bool flag && flag;
    }

    private static List<string> Strings(LiteDB.BsonDocument document, string key)
    {
        var result = new List<string>();

        if (!document.TryGetValue(key, out var value)) return result;

        if (value.RawValue is not System.Collections.IEnumerable items) return result;

        foreach (var item in items)
        {
            var text = item is LiteDB.BsonValue bson ? bson.RawValue as string : item as string;

            if (!string.IsNullOrWhiteSpace(text)) result.Add(text);
        }

        return result;
    }
}
