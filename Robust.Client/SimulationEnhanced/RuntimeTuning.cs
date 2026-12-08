using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Reflection;
using System.Runtime;
using System.Runtime.CompilerServices;
using System.Threading;
using Robust.Shared.Configuration;
using Robust.Shared.Log;

namespace Robust.Client.SimulationEnhanced;

/// <summary>
/// RuCM Simulation Enhanced: .NET runtime settings of the client process. They change only how the runtime schedules
/// garbage collection and JIT compilation, never what the game computes.
/// </summary>
[CVarDefs]
public sealed class RuntimeCVars
{
    /// <summary>
    /// <see cref="GCSettings.LatencyMode"/> while the client runs:
    /// empty – leave the runtime default (Interactive with concurrent GC);
    /// <c>interactive</c> – <see cref="GCLatencyMode.Interactive"/>;
    /// <c>sustained</c> – <see cref="GCLatencyMode.SustainedLowLatency"/>: blocking gen2 collections are avoided while
    /// memory allows, background gen2 still runs. Experimental, off by default.
    /// </summary>
    public static readonly CVarDef<string> GcLatencyMode =
        CVarDef.Create("sim.gc_latency_mode", "", CVar.CLIENTONLY);

    /// <summary>
    /// After content is loaded, a low-priority background thread compiles (tier 0) every non-generic method of the
    /// engine and content assemblies, so the main thread does not stop to JIT a method the first time the game calls
    /// it. Costs background CPU time during and after loading and the memory of the compiled code. Experimental,
    /// off by default.
    /// </summary>
    public static readonly CVarDef<bool> JitPrewarm =
        CVarDef.Create("sim.jit_prewarm", false, CVar.CLIENTONLY);
}

internal static class RuntimeTuning
{
    private static GCLatencyMode? _initialMode;

    public static void Apply(IConfigurationManager cfg, ISawmill log)
    {
        cfg.OnValueChanged(RuntimeCVars.GcLatencyMode, v => SetLatencyMode(v, log), true);
    }

    private static void SetLatencyMode(string value, ISawmill log)
    {
        _initialMode ??= GCSettings.LatencyMode;

        GCLatencyMode mode;
        switch (value.Trim().ToLowerInvariant())
        {
            case "":
                mode = _initialMode.Value;
                break;
            case "interactive":
                mode = GCLatencyMode.Interactive;
                break;
            case "sustained":
                mode = GCLatencyMode.SustainedLowLatency;
                break;
            default:
                log.Warning($"sim.gc_latency_mode: unknown value '{value}', expected '', 'interactive' or 'sustained'");
                return;
        }

        GCSettings.LatencyMode = mode;
        log.Info($"GC latency mode: {GCSettings.LatencyMode}, server GC: {GCSettings.IsServerGC}");
    }

    /// <summary>Starts the background prewarm if <see cref="RuntimeCVars.JitPrewarm"/> is set.</summary>
    public static void StartJitPrewarm(IConfigurationManager cfg, IEnumerable<Assembly> contentAssemblies, ISawmill log)
    {
        if (!cfg.GetCVar(RuntimeCVars.JitPrewarm))
            return;

        var assemblies = new List<Assembly>
        {
            typeof(RuntimeTuning).Assembly, // Robust.Client
            typeof(IConfigurationManager).Assembly, // Robust.Shared
        };
        assemblies.AddRange(contentAssemblies);

        var thread = new Thread(() => Prewarm(assemblies, log))
        {
            Name = "JIT prewarm",
            IsBackground = true,
            Priority = ThreadPriority.BelowNormal,
        };
        thread.Start();
    }

    private static void Prewarm(List<Assembly> assemblies, ISawmill log)
    {
        var sw = Stopwatch.StartNew();
        var jitBefore = JitInfo.GetCompiledMethodCount(currentThread: true);
        var prepared = 0;
        var failed = 0;

        const BindingFlags flags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance |
                                   BindingFlags.Static | BindingFlags.DeclaredOnly;

        foreach (var assembly in assemblies)
        {
            Type[] types;
            try
            {
                types = assembly.GetTypes();
            }
            catch (ReflectionTypeLoadException e)
            {
                types = Array.FindAll(e.Types, t => t != null)!;
            }

            foreach (var type in types)
            {
                // Open generic types cannot be compiled without an instantiation.
                if (type.ContainsGenericParameters)
                    continue;

                MethodBase[] methods;
                try
                {
                    methods = [..type.GetMethods(flags), ..type.GetConstructors(flags)];
                }
                catch
                {
                    continue;
                }

                foreach (var method in methods)
                {
                    if (method.IsAbstract || method.ContainsGenericParameters)
                        continue;

                    var impl = method.MethodImplementationFlags;
                    if ((impl & (MethodImplAttributes.InternalCall | MethodImplAttributes.Runtime)) != 0 ||
                        (method.Attributes & MethodAttributes.PinvokeImpl) != 0)
                        continue;

                    try
                    {
                        RuntimeHelpers.PrepareMethod(method.MethodHandle);
                        prepared++;
                    }
                    catch
                    {
                        failed++;
                    }
                }
            }
        }

        var compiled = JitInfo.GetCompiledMethodCount(currentThread: true) - jitBefore;
        log.Info($"JIT prewarm: {prepared} methods prepared ({compiled} compiled, {failed} failed) " +
                 $"in {sw.Elapsed.TotalSeconds:F1} s");
    }
}
