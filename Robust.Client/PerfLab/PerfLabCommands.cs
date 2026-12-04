using System.Globalization;
using Robust.Shared.Configuration;
using Robust.Shared.Console;
using Robust.Shared.IoC;
using Robust.Shared.PerfLab;

namespace Robust.Client.PerfLab;

/// <summary>Manual capture: <c>perf_start [measure_seconds]</c>. Requires perf.enabled=true at startup.</summary>
internal sealed partial class PerfStartCommand : IConsoleCommand
{
    [Dependency] private ClientPerfLab _lab = default!;
    [Dependency] private IConfigurationManager _cfg = default!;

    public string Command => "perf_start";
    public string Description => "Start a manual RuCM PerfLab recording (measurement phase immediately).";
    public string Help => "perf_start [planned_seconds]";

    public void Execute(IConsoleShell shell, string argStr, string[] args)
    {
        if (!_cfg.GetCVar(PerfCVars.Enabled))
        {
            shell.WriteError("perf.enabled must be set at startup (game loop observer is only attached then).");
            return;
        }

        if (_lab.Recording)
        {
            shell.WriteError("Already recording.");
            return;
        }

        var planned = 600f;
        if (args.Length > 0 && !float.TryParse(args[0], NumberStyles.Float, CultureInfo.InvariantCulture, out planned))
        {
            shell.WriteError("Invalid number.");
            return;
        }

        var run = new PerfRunInfo { ScenarioId = "manual", MeasureSeconds = planned };
        BenchmarkDirector.FillRunMetadata(run, _cfg);
        run.Warnings.Add("Manual capture: not a controlled scenario, not comparable by default.");
        _lab.StartRecording(run);
        _lab.SetPhase(PerfPhase.Measure);
        shell.WriteLine($"Recording {run.RunId}. Use perf_stop to finish.");
    }
}

internal sealed partial class PerfStopCommand : IConsoleCommand
{
    [Dependency] private ClientPerfLab _lab = default!;

    public string Command => "perf_stop";
    public string Description => "Stop the manual RuCM PerfLab recording and export it in the background.";
    public string Help => "perf_stop";

    public void Execute(IConsoleShell shell, string argStr, string[] args)
    {
        if (!_lab.Recording)
        {
            shell.WriteError("Not recording.");
            return;
        }

        _lab.StopAndExport();
        shell.WriteLine("Exporting in background; see log for the file path.");
    }
}

internal sealed partial class PerfStatusCommand : IConsoleCommand
{
    [Dependency] private ClientPerfLab _lab = default!;

    public string Command => "perf_status";
    public string Description => "Show RuCM PerfLab recorder state.";
    public string Help => "perf_status";

    public void Execute(IConsoleShell shell, string argStr, string[] args)
    {
        shell.WriteLine($"recording={_lab.Recording} mode={_lab.Mode} phase={_lab.Phase} run={_lab.CurrentRun?.RunId ?? "-"} " +
                        $"gpu={_lab.CountersGpu} clyde_stages={_lab.CountersClydeStages}");
    }
}
