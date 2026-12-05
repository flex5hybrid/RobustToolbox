using Robust.Shared.Configuration;

namespace Robust.Client;

[CVarDefs]
internal static class RtCoaCVars
{
    /// <summary>Reuse viewport rotation and the resolved tree transform during sprite preparation.</summary>
    public static readonly CVarDef<bool> SpriteTransformCache =
        CVarDef.Create("rtcoa.sprite_transform_cache", false, CVar.CLIENTONLY);

    /// <summary>Gather into dense draw records with tree-local transform candidates.</summary>
    public static readonly CVarDef<bool> SpriteRenderWorld =
        CVarDef.Create("rtcoa.sprite_render_world", false, CVar.CLIENTONLY);

    /// <summary>Sprite preparation schedule. 0 uses fixed batches, 1 is sequential, and 2 adapts to load.</summary>
    public static readonly CVarDef<int> SpriteBatchMode =
        CVarDef.Create("rtcoa.sprite_batch_mode", 0, CVar.CLIENTONLY);

    /// <summary>Prepare shadow rows and expand occluder query bounds in one light traversal.</summary>
    public static readonly CVarDef<bool> FuseLightPreparation =
        CVarDef.Create("rtcoa.fuse_light_preparation", false, CVar.CLIENTONLY);

    /// <summary>Skip already covered ticks when finding the end of applicable state history.</summary>
    public static readonly CVarDef<bool> SkipCoveredStateTicks =
        CVarDef.Create("rtcoa.skip_covered_state_ticks", false, CVar.CLIENTONLY);

    /// <summary>Calculate the single projected sprite bound used for Y sorting.</summary>
    public static readonly CVarDef<bool> ProjectSpriteSortTop =
        CVarDef.Create("rtcoa.project_sprite_sort_top", false, CVar.CLIENTONLY);
}
