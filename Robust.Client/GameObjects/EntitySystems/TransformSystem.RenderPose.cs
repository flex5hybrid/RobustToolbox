using System.Collections.Generic;
using System.Numerics;
using Robust.Client.Infrastructure;
using Robust.Shared.Configuration;
using Robust.Shared.GameObjects;
using Robust.Shared.IoC;
using Robust.Shared.Map;
using Robust.Shared.Maths;

namespace Robust.Client.GameObjects;

/// <summary>
/// RT-INFRA R3 (<see cref="RtInfraCVars.RenderPoseLerp"/>): interpolation writes the entity's render pose instead of
/// its simulation transform.
/// </summary>
/// <remarks>
/// <para>
/// Stock interpolation moves <see cref="TransformComponent"/> every frame, so every interpolated frame raises a move
/// event, updates lookup, broadphase and component trees, and makes the entity a predicted modification that the
/// next tick rolls back. With R3 the interpolated local pose goes into a row of <see cref="RenderPoses"/> and the
/// transform stays at the tick pose. Readers of the drawn position (sprites, lights, occluders, the eye) compose the
/// world pose from rows where an entity in the parent chain has one, with the same arithmetic as
/// <see cref="SharedTransformSystem.GetWorldPositionRotation(TransformComponent)"/>. The row values follow the same
/// rules as the stock writes (approximate equality keeps the old value, rotation normalisation, no local rotation,
/// anchoring), so the drawn pose is the one stock would draw.
/// </para>
/// <para>
/// Maps and grids keep the stock path: they own the render trees, and their children are drawn relative to their
/// transform.
/// </para>
/// <para>
/// A row is valid only while the transform has the parent and the local pose it was written against (see
/// <c>IsCurrent</c>). Rows are written every
/// frame for every interpolated entity, removed when the interpolation ends, and dropped on <see cref="Reset"/>.
/// Content that reads positions between ticks (overlays, picking) still sees the tick pose until it moves to the
/// render-pose API; that is why the switch is off by default.
/// </para>
/// </remarks>
public sealed partial class TransformSystem
{
    [Dependency] private IConfigurationManager _cfgRenderPose = default!;

    /// <summary>A local pose relative to <see cref="Parent"/> used for drawing instead of the transform's.</summary>
    /// <param name="TickPosition">The transform's local position when the row was written.</param>
    /// <param name="TickRotation">The transform's local rotation when the row was written.</param>
    public readonly record struct RenderPose(
        EntityUid Parent,
        Vector2 Position,
        Angle Rotation,
        Vector2 TickPosition,
        Angle TickRotation);

    internal readonly Dictionary<EntityUid, RenderPose> RenderPoses = new();

    /// <summary>Largest distance between a render pose and the tick pose of an entity (culling margin).</summary>
    internal const float RenderPoseMargin = MaxInterpolationDistance;

    /// <summary>Interpolation writes render poses instead of transforms.</summary>
    public bool RenderPoseLerp { get; private set; }

    public override void Initialize()
    {
        base.Initialize();
        Subs.CVar(_cfgRenderPose, RtInfraCVars.RenderPoseLerp, SetRenderPoseLerp, true);
    }

    private void SetRenderPoseLerp(bool value)
    {
        RenderPoseLerp = value;
        RenderPoses.Clear();
    }

    /// <summary>Whether interpolation of this entity goes into a render pose row.</summary>
    private bool UsesRenderPose(EntityUid uid, TransformComponent xform)
    {
        return RenderPoseLerp && xform.GridUid != uid && xform.MapUid != uid;
    }

    /// <summary>
    /// Frame interpolation of one entity into its render pose row: the same values the stock
    /// <c>SetLocalPositionNoLerp</c> / <c>SetLocalRotationNoLerp</c> calls would leave in the transform.
    /// </summary>
    private void WriteRenderPose(EntityUid uid, TransformComponent xform, Vector2? position, Angle? rotation)
    {
        // Stock compares the new value with what the transform holds: the previous frame's write, unless something
        // has set the transform since. The row's tick pose tells the two apart.
        var (pos, rot) = RenderLocal(xform);

        if (position is { } p && !xform.Anchored && !pos.EqualsApprox(p))
            pos = p;

        if (rotation is { } r && !xform.NoLocalRotation)
        {
            r = NormalizeRotation(r);
            if (!rot.EqualsApprox(r))
                rot = r;
        }

        RenderPoses[uid] = new RenderPose(xform.ParentUid, pos, rot, xform._localPosition, xform._localRotation);
    }

    /// <summary>
    /// A row stands for the transform only while the transform has the parent it was written against. Its position
    /// (rotation) stands only while the transform still holds the local position (rotation) it was written against:
    /// anything that sets the transform after the interpolation of the frame (a state, a prediction, a system that
    /// moves the entity later in the frame) overrides that interpolated value in stock, field by field, and
    /// overrides it here too.
    /// </summary>
    private static bool IsCurrent(in RenderPose row, TransformComponent xform)
    {
        return row.Parent == xform.ParentUid
               && (row.TickPosition == xform._localPosition || row.TickRotation == xform._localRotation);
    }

    /// <summary>The local pose the entity is drawn with: its render pose where current, else its transform.</summary>
    public (Vector2 Position, Angle Rotation) GetRenderLocalPositionRotation(TransformComponent xform)
    {
        return RenderLocal(xform);
    }

    private (Vector2 Position, Angle Rotation) RenderLocal(TransformComponent xform)
    {
        if (RenderPoses.Count == 0
            || !RenderPoses.TryGetValue(xform.Owner, out var row)
            || row.Parent != xform.ParentUid)
        {
            return (xform._localPosition, xform._localRotation);
        }

        return (row.TickPosition == xform._localPosition ? row.Position : xform._localPosition,
            row.TickRotation == xform._localRotation ? row.Rotation : xform._localRotation);
    }

    /// <summary>
    /// Whether an entity in the parent chain of <paramref name="xform"/>, up to (not including)
    /// <paramref name="stopAt"/>, is drawn from a render pose row.
    /// </summary>
    private bool ChainHasRenderPose(TransformComponent xform, EntityUid stopAt)
    {
        if (RenderPoses.Count == 0)
            return false;

        while (true)
        {
            if (RenderPoses.TryGetValue(xform.Owner, out var row) && IsCurrent(row, xform))
                return true;

            if (xform.ParentUid == stopAt || !xform.ParentUid.IsValid() || !XformQuery.TryGetComponent(xform.ParentUid, out xform!))
                return false;
        }
    }

    /// <summary>
    /// World position and rotation as drawn: <see cref="SharedTransformSystem.GetWorldPositionRotation(TransformComponent)"/>
    /// with render pose rows in place of the transforms that have one.
    /// </summary>
    public (Vector2 WorldPosition, Angle WorldRotation) GetRenderWorldPositionRotation(TransformComponent component)
    {
        if (!ChainHasRenderPose(component, component.MapUid ?? EntityUid.Invalid))
            return GetWorldPositionRotation(component);

        return ComposeRenderWorldPose(component);
    }

    private (Vector2 WorldPosition, Angle WorldRotation) ComposeRenderWorldPose(TransformComponent component)
    {
        var (pos, angle) = RenderLocal(component);

        while (component.ParentUid != component.MapUid && component.ParentUid.IsValid())
        {
            component = XformQuery.GetComponent(component.ParentUid);
            var (localPos, localRot) = RenderLocal(component);
            pos = localRot.RotateVec(pos) + localPos;
            angle += localRot;
        }

        return (pos, angle);
    }

    /// <summary>World position as drawn; see <see cref="GetRenderWorldPositionRotation"/>.</summary>
    public Vector2 GetRenderWorldPosition(TransformComponent component)
    {
        if (!ChainHasRenderPose(component, component.MapUid ?? EntityUid.Invalid))
            return GetWorldPosition(component);

        return ComposeRenderWorldPose(component).WorldPosition;
    }

    /// <summary>Map coordinates as drawn.</summary>
    public MapCoordinates GetRenderMapCoordinates(TransformComponent xform)
    {
        return new MapCoordinates(GetRenderWorldPosition(xform), xform.MapID);
    }

    /// <summary>World matrix as drawn.</summary>
    public Matrix3x2 GetRenderWorldMatrix(TransformComponent component)
    {
        if (!ChainHasRenderPose(component, component.MapUid ?? EntityUid.Invalid))
            return GetWorldMatrix(component);

        var (pos, rot) = ComposeRenderWorldPose(component);
        return Matrix3Helpers.CreateTransform(pos, rot);
    }

    /// <summary>
    /// Position and rotation relative to an ancestor as drawn, or false if no entity in the chain below
    /// <paramref name="relative"/> has a render pose (then the caller's stock path applies unchanged).
    /// Same arithmetic as <see cref="SharedTransformSystem.GetRelativePositionRotation(TransformComponent, EntityUid)"/>.
    /// </summary>
    public bool TryGetRenderRelativePositionRotation(
        TransformComponent component,
        EntityUid relative,
        out Vector2 position,
        out Angle rotation)
    {
        position = default;
        rotation = default;
        if (!ChainHasRenderPose(component, relative))
            return false;

        var (pos, rot) = RenderLocal(component);
        var xform = component;
        while (xform.ParentUid != relative)
        {
            if (!xform.ParentUid.IsValid() || !XformQuery.TryGetComponent(xform.ParentUid, out xform!))
                return false;

            var (localPos, localRot) = RenderLocal(xform);
            rot += localRot;
            pos = localRot.RotateVec(pos) + localPos;
        }

        position = pos;
        rotation = rot;
        return true;
    }
}
