using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Numerics;
using Robust.Client.Console;
using Robust.Client.Graphics;
using Robust.Client.Player;
using Robust.Shared.Configuration;
using Robust.Shared.GameObjects;
using Robust.Shared.Graphics;
using Robust.Shared.IoC;
using Robust.Shared.Log;
using Robust.Shared.Map;
using Robust.Shared.Network;

namespace Robust.Client.PerfLab;

/// <summary>
/// Executes a <see cref="PerfScenario"/>: setup steps → warmup → measurement → cooldown (capture) → export → quit.
/// Runs inside the PerfLab frame callback on the main thread.
/// </summary>
internal sealed class BenchmarkDirector
{
    private enum State
    {
        Failed,
        WaitConnect,
        Setup,
        Warmup,
        Measure,
        Cooldown,
        Exporting,
        Done,
    }

    private const float CooldownSeconds = 1.5f;
    private const float CaptureTimeoutSeconds = 10f;

    private readonly ClientPerfLab _lab;
    private readonly ISawmill _sawmill;
    private readonly IConfigurationManager _cfg;
    private readonly IClientConsoleHost _console;
    private readonly IPlayerManager _player;
    private readonly IEntityManager _entMan;
    private readonly IEyeManager _eye;
    private readonly IClientNetManager _net;
    private readonly IGameController _game;
    private readonly IClydeInternal _clyde;
    private bool _resizeDone;
    private long _resizeStart;
    private string? _resolutionError;

    private PerfScenario? _scenario;
    private State _state = State.WaitConnect;
    private readonly List<string> _paramErrors = new();

    private int _step;
    private long _stepStart;
    private long _setupStart;
    private long _phaseStart;
    private long _inputStart;
    private int _inputIndex;
    private long _inputCycle;
    private long _connectStart;
    private bool _stepInit;
    private List<(float X, float Y)>? _placement;
    private int _placementIndex;
    private MapId _map = MapId.Nullspace;
    private bool _captureRequested;
    private int _commandsSent;

    public BenchmarkDirector(ClientPerfLab lab, IDependencyCollection deps, ISawmill sawmill)
    {
        _lab = lab;
        _sawmill = sawmill;
        _cfg = deps.Resolve<IConfigurationManager>();
        _console = deps.Resolve<IClientConsoleHost>();
        _player = deps.Resolve<IPlayerManager>();
        _entMan = deps.Resolve<IEntityManager>();
        _eye = deps.Resolve<IEyeManager>();
        _net = deps.Resolve<IClientNetManager>();
        _game = deps.Resolve<IGameController>();
        _clyde = deps.Resolve<IClydeInternal>();
    }

    public bool Finished => _state is State.Done or State.Failed;

    public void Load(string path)
    {
        try
        {
            _scenario = PerfScenario.Load(path);
            _paramErrors.AddRange(_scenario.ApplyParamOverrides(_cfg.GetCVar(PerfCVars.Params)));
            var warm = _cfg.GetCVar(PerfCVars.WarmupSeconds);
            var meas = _cfg.GetCVar(PerfCVars.MeasureSeconds);
            if (warm >= 0) _scenario.WarmupSeconds = warm;
            if (meas >= 0) _scenario.MeasureSeconds = meas;
            _sawmill.Info($"Scenario {_scenario.Id} v{_scenario.Version} loaded ({_scenario.ConfigSha256[..12]}), " +
                          $"warmup {_scenario.WarmupSeconds}s, measure {_scenario.MeasureSeconds}s.");
            foreach (var e in _paramErrors)
                _sawmill.Error(e);
            _connectStart = Stopwatch.GetTimestamp();
        }
        catch (Exception e)
        {
            Fail($"Scenario could not be loaded: {e.Message}");
        }
    }

    private static double Seconds(long from, long to) => (to - from) / (double) Stopwatch.Frequency;

    public void Update(long now)
    {
        if (_scenario == null)
            return;

        switch (_state)
        {
            case State.WaitConnect:
                if (_net.IsConnected && _player.LocalSession != null)
                {
                    _state = State.Setup;
                    _setupStart = now;
                    _step = 0;
                    _stepInit = false;
                    _sawmill.Info("Connected, running scenario setup.");
                }
                else if (Seconds(_connectStart, now) > _scenario.SetupTimeoutSeconds)
                {
                    Fail("Timed out waiting for server connection.");
                }

                break;

            case State.Setup:
                if (Seconds(_setupStart, now) > _scenario.SetupTimeoutSeconds)
                {
                    Fail($"Setup timed out at step {_step}.");
                    break;
                }

                RunSetup(now);
                break;

            case State.Warmup:
                RunInputLoop(now);
                if (Seconds(_phaseStart, now) >= _scenario.WarmupSeconds)
                {
                    _state = State.Measure;
                    _phaseStart = now;
                    _lab.SetPhase(PerfPhase.Measure);
                    _sawmill.Info("Measurement started.");
                }

                break;

            case State.Measure:
                RunInputLoop(now);
                if (Seconds(_phaseStart, now) >= _scenario.MeasureSeconds)
                {
                    _state = State.Cooldown;
                    _phaseStart = now;
                    _lab.SetPhase(PerfPhase.Cooldown);
                    _sawmill.Info("Measurement finished, cooldown.");
                }

                break;

            case State.Cooldown:
            {
                var t = Seconds(_phaseStart, now);
                if (!_captureRequested && t >= 0.5 && _cfg.GetCVar(PerfCVars.CaptureImages))
                {
                    _captureRequested = true;
                    _lab.RequestCapture();
                }

                var capturesDone = !_captureRequested || _lab.CaptureCount >= 6 || t >= CaptureTimeoutSeconds;
                if (t >= CooldownSeconds && capturesDone)
                {
                    if (_captureRequested && _lab.CaptureCount < 6)
                        _lab.CurrentRun?.Warnings.Add($"Only {_lab.CaptureCount} visual captures completed.");
                    _state = State.Exporting;
                    _lab.StopAndExport();
                }

                break;
            }

            case State.Exporting:
                if (_lab.ExportTask is { IsCompleted: true })
                {
                    _state = State.Done;
#pragma warning disable RA0004 // Task is completed, no blocking.
                    _sawmill.Info($"Scenario complete: {_lab.ExportTask.Result ?? "export FAILED"}");
#pragma warning restore RA0004
                    if (_cfg.GetCVar(PerfCVars.AutoQuit))
                        _game.Shutdown("PerfLab scenario complete");
                }

                break;
        }
    }

    private void RunSetup(long now)
    {
        if (!_resizeDone && !EnsureFramebufferSize(now))
            return;

        var steps = _scenario!.Setup;
        // Several instantaneous steps can complete in one frame; placement throttles itself.
        for (var guard = 0; guard < 64 && _state == State.Setup; guard++)
        {
            if (_step >= steps.Count)
            {
                BeginRecording(now);
                return;
            }

            var step = steps[_step];
            if (!_stepInit)
            {
                _stepInit = true;
                _stepStart = now;
            }

            if (!ExecuteStep(step, now))
                return; // step needs more frames

            _step++;
            _stepInit = false;
            _placement = null;
        }
    }

    /// <summary>
    /// Scenario parameters fb_width/fb_height pin the framebuffer resolution (independent of DPI scaling).
    /// The window is resized and the real framebuffer size verified; a mismatch is recorded as an error.
    /// </summary>
    private bool EnsureFramebufferSize(long now)
    {
        var w = (int) _scenario!.Param("fb_width");
        var h = (int) _scenario.Param("fb_height");
        if (w <= 0 || h <= 0)
        {
            _resizeDone = true;
            return true;
        }

        var target = new Robust.Shared.Maths.Vector2i(w, h);
        if (_resizeStart == 0)
        {
            _resizeStart = now;
            _clyde.MainWindow.Size = target;
            return false;
        }

        if (_clyde.ScreenSize == target)
        {
            _resizeDone = true;
            return true;
        }

        if (Seconds(_resizeStart, now) > 1 && Seconds(_resizeStart, now) < 1.1)
            _clyde.MainWindow.Size = target; // one retry (window manager may have rejected the first request)

        if (Seconds(_resizeStart, now) > 5)
        {
            _resolutionError = $"Requested framebuffer {w}x{h}, got {_clyde.ScreenSize.X}x{_clyde.ScreenSize.Y}.";
            _resizeDone = true;
            return true;
        }

        return false;
    }

    /// <returns>true when the step is complete.</returns>
    private bool ExecuteStep(PerfScenarioStep step, long now)
    {
        var elapsed = Seconds(_stepStart, now);

        if (step.Server != null)
        {
            SendServer(Expand(step.Server));
            return true;
        }

        if (step.Client != null)
        {
            _console.ExecuteCommand(Expand(step.Client));
            return true;
        }

        if (step.WaitSeconds is { } wait)
            return elapsed >= wait;

        if (step.WaitAttached == true)
        {
            if (_player.LocalEntity is { } ent &&
                _entMan.TryGetComponent(ent, out TransformComponent? xform) &&
                xform.MapID != MapId.Nullspace)
            {
                _map = xform.MapID;
                return true;
            }

            if (elapsed > step.TimeoutSeconds)
                Fail("Timed out waiting for the local player to be attached to an entity.");
            return false;
        }

        if (step.WaitEntities is { } minEnt)
        {
            if (_entMan.EntityCount >= minEnt)
                return true;
            if (elapsed > step.TimeoutSeconds)
                Fail($"Timed out waiting for {minEnt} entities (have {_entMan.EntityCount}).");
            return false;
        }

        if (step.Place is { } place)
        {
            if (_placement == null)
            {
                var count = (int) Math.Round(_scenario!.Param(place.CountParam));
                _placement = PerfPlacement.Generate(place, count, _scenario.Seed + _step);
                _placementIndex = 0;
            }

            var perFrame = Math.Max(1, place.PerFrame);
            for (var n = 0; n < perFrame && _placementIndex < _placement.Count; n++, _placementIndex++)
            {
                var (x, y) = _placement[_placementIndex];
                SendServer(Expand(PerfPlacement.Format(place.Command, place.Proto, x, y, _placementIndex)));
            }

            return _placementIndex >= _placement.Count;
        }

        Fail($"Setup step {_step} has no action.");
        return false;
    }

    private string Expand(string cmd)
    {
        cmd = cmd.Replace("{map}", ((int) _map).ToString(CultureInfo.InvariantCulture));
        foreach (var (k, v) in _scenario!.Params)
            cmd = cmd.Replace("{param:" + k + "}", v.ToString(CultureInfo.InvariantCulture));
        return cmd;
    }

    /// <summary>
    /// Executes the scenario's looping client commands that became due (warmup and measurement only).
    /// </summary>
    private void RunInputLoop(long now)
    {
        var loop = _scenario!.InputLoop;
        if (loop.Count == 0)
            return;

        var period = loop[^1].T;
        if (period <= 0)
            return;

        var t = Seconds(_inputStart, now);
        // Run every command that became due since the last frame, in order.
        while (true)
        {
            var due = _inputCycle * period + loop[_inputIndex].T;
            if (t < due)
                break;

            _console.ExecuteCommand(Expand(loop[_inputIndex].Client));
            _inputIndex++;
            if (_inputIndex == loop.Count)
            {
                _inputIndex = 0;
                _inputCycle++;
            }
        }
    }

    private void SendServer(string cmd)
    {
        _commandsSent++;
        _console.RemoteExecuteCommand(null, cmd);
    }

    private void BeginRecording(long now)
    {
        var s = _scenario!;
        // Always re-resolve: setup steps (tp, loadmap) usually move the player to another map.
        if (_player.LocalEntity is { } ent && _entMan.TryGetComponent(ent, out TransformComponent? xform))
            _map = xform.MapID;

        var run = new PerfRunInfo
        {
            Scenario = s,
            ScenarioId = s.Id,
            ScenarioVersion = s.Version,
            ScenarioSha256 = s.ConfigSha256,
            ScenarioParams = new Dictionary<string, double>(s.Params),
            WarmupSeconds = s.WarmupSeconds,
            MeasureSeconds = s.MeasureSeconds,
            SetupSeconds = Seconds(_setupStart, now),
            ConnectToInGameMs = Seconds(_connectStart, _setupStart) * 1000,
        };
        FillRunMetadata(run, _cfg);
        run.Errors.AddRange(_paramErrors);
        if (_resolutionError != null)
            run.Errors.Add(_resolutionError);
        run.Warnings.Add($"Setup sent {_commandsSent} server commands.");
        if (_map == MapId.Nullspace)
            run.Errors.Add("Camera map unknown (player not attached); camera override disabled.");

        _lab.StartRecording(run);
        _state = State.Warmup;
        _phaseStart = now;
        _inputStart = now;
        _inputIndex = 0;
        _inputCycle = 0;
        _sawmill.Info($"Setup done in {run.SetupSeconds:0.0}s, warmup started.");
    }

    public static void FillRunMetadata(PerfRunInfo run, IConfigurationManager cfg)
    {
        var id = cfg.GetCVar(PerfCVars.RunId);
        if (!string.IsNullOrWhiteSpace(id))
            run.RunId = id;
        run.SessionId = cfg.GetCVar(PerfCVars.SessionId);
        run.Repetition = cfg.GetCVar(PerfCVars.Repetition);
        run.BuildLabel = cfg.GetCVar(PerfCVars.BuildLabel);
        run.EngineCommit = cfg.GetCVar(PerfCVars.EngineCommit);
        run.EngineBranch = cfg.GetCVar(PerfCVars.EngineBranch);
        run.EngineArchiveSha256 = cfg.GetCVar(PerfCVars.EngineArchiveSha256);
        run.ContentVersion = cfg.GetCVar(PerfCVars.ContentVersion);
        run.ContentCommit = cfg.GetCVar(PerfCVars.ContentCommit);

        foreach (var name in cfg.GetRegisteredCVars())
        {
            // Engine feature switches that change performance without changing the build (RuCM Simulation
            // Enhanced). Looked up by name so that this does not depend on those features being present.
            if (name.StartsWith("sim.", StringComparison.Ordinal) ||
                name.StartsWith("rtcoa.", StringComparison.Ordinal) ||
                name.StartsWith("rtinfra.", StringComparison.Ordinal))
            {
                try
                {
                    run.EngineOptions[name] = Convert.ToString(cfg.GetCVar<object>(name), CultureInfo.InvariantCulture) ?? "";
                }
                catch (Exception)
                {
                    // Not readable as object; skip.
                }

                continue;
            }

            if (name.StartsWith("display.", StringComparison.Ordinal) ||
                name.StartsWith("light.", StringComparison.Ordinal) ||
                name.StartsWith("viewport.", StringComparison.Ordinal) ||
                name.StartsWith("clyde.", StringComparison.Ordinal) ||
                name.StartsWith("render.", StringComparison.Ordinal) ||
                name is "net.predict" or "net.interp" or "net.interp_ratio" or "net.buffer_size" or "prof.enabled")
            {
                try
                {
                    run.GraphicsSettings[name] = Convert.ToString(cfg.GetCVar<object>(name), CultureInfo.InvariantCulture) ?? "";
                }
                catch (Exception)
                {
                    // Some cvars are not readable as object; skip.
                }
            }
        }
    }

    public void BeforeRender()
    {
        if (_scenario == null || !_scenario.Camera.Override || _map == MapId.Nullspace)
            return;
        if (_state is not (State.Warmup or State.Measure or State.Cooldown))
            return;

        // Camera time runs from warmup start; measurement windows always see the same trajectory segment.
        var t = Seconds(_lab.CurrentRun?.StartTicks ?? _phaseStart, Stopwatch.GetTimestamp());
        var (x, y, zoom) = PerfPlacement.CameraAt(_scenario.Camera, t);

        if (_eye.CurrentEye is Eye eye)
        {
            eye.Position = new MapCoordinates(new Vector2(x, y), _map);
            eye.Zoom = new Vector2(zoom, zoom);
            eye.Rotation = default;
        }
    }

    private void Fail(string reason)
    {
        _sawmill.Error($"PerfLab scenario failed: {reason}");
        if (_lab.Recording)
        {
            _state = State.Exporting;
            _lab.StopAndExport(reason);
            return;
        }

        _state = State.Failed;
        try
        {
            var dir = _cfg.GetCVar(PerfCVars.OutputDir);
            if (!string.IsNullOrWhiteSpace(dir))
            {
                Directory.CreateDirectory(dir);
                var id = _cfg.GetCVar(PerfCVars.RunId);
                File.WriteAllText(Path.Combine(dir, $"{(string.IsNullOrEmpty(id) ? "unknown" : id)}.failed.txt"), reason);
            }
        }
        catch (Exception)
        {
            // ignored
        }

        if (_cfg.GetCVar(PerfCVars.AutoQuit))
            _game.Shutdown("PerfLab scenario failed");
    }
}
