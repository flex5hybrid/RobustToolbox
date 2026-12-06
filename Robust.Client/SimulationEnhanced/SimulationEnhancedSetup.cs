using Robust.Shared.Configuration;
using Robust.Shared.SimulationEnhanced;

namespace Robust.Client.SimulationEnhanced;

/// <summary>
/// Applies the client-only <see cref="SimCVars"/> switches. Called once during client startup.
/// </summary>
internal static class SimulationEnhancedSetup
{
    public static void Apply(IConfigurationManager cfg)
    {
        cfg.OnValueChanged(SimCVars.LerpRollbackExempt, v => SimOptions.LerpRollbackExempt = v, true);
    }
}
