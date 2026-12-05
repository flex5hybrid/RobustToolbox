using Robust.Shared.Configuration;

namespace Robust.Client.Infrastructure;

[CVarDefs]
internal static class RtInfraCVars
{
    public static readonly CVarDef<bool> SpritePoseIndex =
        CVarDef.Create("rtinfra.sprite_pose_index", false, CVar.CLIENTONLY);
}
