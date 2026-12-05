using Robust.Shared.Configuration;

namespace Robust.Client;

[CVarDefs]
internal static class RtCoaCVars
{
    /// <summary>Reuse viewport rotation and the resolved tree transform during sprite preparation.</summary>
    public static readonly CVarDef<bool> SpriteTransformCache =
        CVarDef.Create("rtcoa.sprite_transform_cache", false, CVar.CLIENTONLY);
}
