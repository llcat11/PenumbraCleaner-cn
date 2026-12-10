using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using ThoseDamnMods.Models;
using ThoseDamnMods.Services.Analysis;

namespace ThoseDamnMods.Services.Glamourer;

/// <summary>Builds the Glamourer design check on demand, off the drawing thread.</summary>
//
// Two phases, for the reason every other service here is split the same way: reading two hundred
// small JSON files is file IO and must not happen on the framework thread, while the game's item
// sheet is a Dalamud service and is only read on it. So the files are read on a worker, and the
// sheet lookup and the matching happen on the frame that collects the result.
//
// Built when the tab is first looked at rather than as part of a scan. Most of what this plugin
// does has nothing to do with Glamourer, and someone who does not use it should not pay for it.
public sealed class DesignChecker
{
    private AnalysisSnapshot? builtFor;
    private Task<DesignLayout>? reading;
    private DesignReport report = DesignReport.Skipped("尚未检查");

    /// <summary>The report for the current scan, which may still be "being worked out".</summary>
    public DesignReport Report => report;

    public bool Working => reading is not null;

    /// <summary>Call once a frame while the tab is open. Starts, collects, or does nothing.</summary>
    public void Tick(AnalysisSnapshot? snapshot)
    {
        if (snapshot is null) return;

        if (reading is not null)
        {
            if (!reading.IsCompleted) return;

            Finish(snapshot, reading);
            reading = null;
            return;
        }

        if (ReferenceEquals(builtFor, snapshot)) return;

        if (!GlamourerPaths.Installed)
        {
            builtFor = snapshot;
            report = DesignReport.Skipped(
                "Glamourer 的设计文件夹不在其配置应在的位置，因此没有"
                + "可检查的内容。如果已安装 Glamourer，请打开它一次，让它生成文件夹。");

            return;
        }

        var dir = GlamourerPaths.ConfigDir;

        reading = Task.Run(() => DesignFileReader.Read(dir));
    }

    /// <summary>Forgets the result, so the next look rebuilds it.</summary>
    public void Invalidate() => builtFor = null;

    private void Finish(AnalysisSnapshot snapshot, Task<DesignLayout> task)
    {
        builtFor = snapshot;

        try
        {
            var layout = task.Result;

            var models = ItemModels.Resolve(layout.Designs);

            report = DesignMatcher.Build(
                layout, snapshot.Mods, snapshot.CollectionFiles, snapshot.Collections, models);
        }
        catch (Exception ex)
        {
            Svc.Log.Warning(ex, "TDMD: Glamourer 检查失败。");

            report = DesignReport.Skipped("无法完成检查：" + ex.Message);
        }
    }

    /// <summary>How many designs want attention, for the tab label. Never starts the work.</summary>
    public int TroubledCount() => report.Ran ? report.Troubled : 0;

    /// <summary>Everything the check knows, for the report writer.</summary>
    public IReadOnlyList<DesignCheck> Checks => report.Checks;
}
