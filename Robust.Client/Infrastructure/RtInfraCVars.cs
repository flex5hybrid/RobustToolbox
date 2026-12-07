using Robust.Shared.Configuration;

namespace Robust.Client.Infrastructure;

[CVarDefs]
internal static class RtInfraCVars
{
    public static readonly CVarDef<bool> SpritePoseIndex =
        CVarDef.Create("rtinfra.sprite_pose_index", false, CVar.CLIENTONLY);

    public static readonly CVarDef<bool> FrameArena =
        CVarDef.Create("rtinfra.frame_arena", false, CVar.CLIENTONLY);

    public static readonly CVarDef<bool> DirectPoseRows =
        CVarDef.Create("rtinfra.direct_pose_rows", false, CVar.CLIENTONLY);

    public static readonly CVarDef<bool> SpriteSnapshotJobs =
        CVarDef.Create("rtinfra.sprite_snapshot_jobs", false, CVar.CLIENTONLY);

    public static readonly CVarDef<bool> PersistentRenderWorld =
        CVarDef.Create("rtinfra.persistent_render_world", false, CVar.CLIENTONLY);

    public static readonly CVarDef<bool> DirectSpriteOrder =
        CVarDef.Create("rtinfra.direct_sprite_order", false, CVar.CLIENTONLY);

    public static readonly CVarDef<bool> CompactStateHistory =
        CVarDef.Create("rtinfra.compact_state_history", false, CVar.CLIENTONLY);

    public static readonly CVarDef<bool> PredictionScratchArena =
        CVarDef.Create("rtinfra.prediction_scratch", false, CVar.CLIENTONLY);

    public static readonly CVarDef<bool> BatchProjectionMatch =
        CVarDef.Create("rtinfra.batch_projection_match", false, CVar.CLIENTONLY);

    /// <summary>
    /// R3: frame interpolation writes the entity's render pose instead of its <c>TransformComponent</c>. Sprites,
    /// lights, occluders and the eye draw from it; simulation, lookup, physics and rollback see tick poses only.
    /// Content reading positions between ticks keeps seeing tick poses until moved to the render-pose API.
    /// </summary>
    public static readonly CVarDef<bool> RenderPoseLerp =
        CVarDef.Create("rtinfra.render_pose_lerp", false, CVar.CLIENTONLY);
}
