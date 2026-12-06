using Robust.Shared.Configuration;

namespace Robust.Shared.SimulationEnhanced;

/// <summary>
/// RuCM Simulation Enhanced: switches for the experimental client simulation optimizations.
/// Measurement branch: only R1 on top of the Network Performance Lab (RT-COA + RT-INFRA), without E1–E5 / B3 / B4.
/// </summary>
[CVarDefs]
public sealed class SimCVars
{
    /// <summary>
    /// Prediction rollback (R1): interpolation writes made by the client transform system during a frame no longer
    /// mark the entity as modified by prediction. Such entities get only their transform restored from the last
    /// server state on rollback, instead of a pass over all their networked components. Entities that prediction
    /// really modified keep the stock rollback path. Experimental, off by default.
    /// </summary>
    public static readonly CVarDef<bool> LerpRollbackExempt =
        CVarDef.Create("sim.lerp_rollback_exempt", false, CVar.CLIENTONLY);
}
