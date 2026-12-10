using Robust.Shared.Configuration;

namespace Robust.Client.SimulationEnhanced;

/// <summary>RuCM Simulation Enhanced: audio loading.</summary>
[CVarDefs]
public sealed class AudioDecodeCVars
{
    /// <summary>
    /// Ogg Vorbis files of at least 64 KB are decoded on a thread pool thread the first time they are played, instead
    /// of blocking the main thread for the whole file. The entity, the length and every source parameter are set up
    /// as in stock; the sound becomes audible when the decoding is finished, from the position it was started at.
    /// Experimental, off by default.
    /// </summary>
    public static readonly CVarDef<bool> AsyncDecode =
        CVarDef.Create("sim.audio_async_decode", false, CVar.CLIENTONLY);
}
