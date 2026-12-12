using System;
using System.Numerics;
using Robust.Client.GameObjects;
using Robust.Client.Infrastructure;
using Robust.Shared.ComponentTrees;
using Robust.Shared.Configuration;
using Robust.Shared.GameObjects;
using Robust.Shared.IoC;
using Robust.Shared.Maths;
using Robust.Shared.Physics;

namespace Robust.Client.ComponentTrees;

public sealed partial class SpriteTreeSystem : ComponentTreeSystem<SpriteTreeComponent, SpriteComponent>
{
    [Dependency] private SpriteSystem _sprite = default!;
    [Dependency] private IConfigurationManager _configuration = default!;

    private readonly PagedEntityTable<SpritePose> _poses = new(131072, 2048);
    internal bool UseCachedPoses { get; private set; }
    private bool _directPoseRows;

    public override void Initialize()
    {
        base.Initialize();
        Subs.CVar(_configuration, RtInfraCVars.SpritePoseIndex, SetPoseIndexEnabled, true);
        Subs.CVar(_configuration, RtInfraCVars.DirectPoseRows, enabled => _directPoseRows = enabled, true);
        Subs.CVar(_configuration, RtInfraCVars.RenderPoseLerp, _ => QueuePoseBoundsUpdate());
    }

    public override void Shutdown()
    {
        _poses.Clear();
        base.Shutdown();
    }

    private void QueuePoseBoundsUpdate()
    {
        // Existing leaves need the new bounds even if the entity hasn't moved since the toggle.
        var trees = AllEntityQuery<SpriteTreeComponent>();
        while (trees.MoveNext(out var tree))
        {
            foreach (var entry in tree.Tree)
                QueueTreeUpdate(entry.Uid, entry.Component, entry.Transform);
        }
    }

    private void SetPoseIndexEnabled(bool enabled)
    {
        UseCachedPoses = enabled;
        _poses.Clear();
        if (!enabled)
            return;

        var trees = AllEntityQuery<SpriteTreeComponent>();
        while (trees.MoveNext(out var owner, out var tree))
        {
            foreach (var entry in tree.Tree)
            {
                if (entry.Component.TreeUpdateQueued)
                    continue;

                var (position, rotation) = XformSystem.GetRelativePositionRotation(entry.Transform, owner);
                UpdatePose(entry.Uid, entry.Component, owner, position, rotation);
            }
        }
    }

    protected override void OnCompRemoved(EntityUid uid, SpriteComponent component, ComponentRemove args)
    {
        if (UseCachedPoses)
            _poses.Remove(uid);
        component.RenderPoseRow = -1;
        base.OnCompRemoved(uid, component, args);
    }

    protected override void OnTreeRemove(EntityUid uid, SpriteTreeComponent component, ComponentRemove args)
    {
        if (UseCachedPoses)
        {
            foreach (var entry in component.Tree)
            {
                if (_poses.TryGet(entry.Uid, out var pose) && pose.Tree == uid)
                    _poses.Remove(entry.Uid);
            }
        }

        base.OnTreeRemove(uid, component, args);
    }

    internal bool TryGetPose(EntityUid uid, SpriteComponent sprite, EntityUid tree, out Vector2 position, out Angle rotation)
    {
        if (!sprite.TreeUpdateQueued && sprite.TreeUid == tree &&
            ((_directPoseRows && _poses.TryReadRow(uid, sprite.RenderPoseRow, out var pose)) || _poses.TryGet(uid, out pose))
            && pose.Tree == tree && ReferenceEquals(pose.Sprite, sprite))
        {
            position = pose.Position;
            rotation = pose.Rotation;
            return true;
        }

        position = default;
        rotation = default;
        return false;
    }

    private readonly record struct SpritePose(SpriteComponent Sprite, EntityUid Tree, Vector2 Position, Angle Rotation);

    private void UpdatePose(EntityUid uid, SpriteComponent sprite, EntityUid owner, Vector2 position, Angle rotation)
    {
        var pose = new SpritePose(sprite, owner, position, rotation);
        if (_directPoseRows && _poses.TryWriteRow(uid, sprite.RenderPoseRow, pose))
            return;

        _poses.TrySet(uid, pose, out sprite.RenderPoseRow);
    }

    #region Component Tree Overrides
    protected override bool DoFrameUpdate => true;
    protected override bool DoTickUpdate => false;
    protected override bool Recursive => true;

    protected override Box2 ExtractAabb(in ComponentTreeEntry<SpriteComponent> entry, Vector2 pos, Angle rot)
    {
        if (UseCachedPoses && entry.Component.TreeUid is { } owner)
            UpdatePose(entry.Uid, entry.Component, owner, pos, rot);

        // TODO SPRITE optimize this
        // Because the just take the BB of the rotated BB, I'm pretty sure we do a lot of unnecessary maths.
        var bounds = _sprite.CalculateBounds((entry.Uid, entry.Component), pos, rot, default).CalcBoundingBox();

        // RT-INFRA R3: the tree holds the tick pose while the sprite is drawn at its render pose, which interpolation
        // moves by less than TransformSystem.MaxInterpolationDistance and may rotate by any angle. The entry covers
        // every such pose: the circle swept by the bounds around the entity origin, grown by that distance.
        if (!entry.Transform.Anchored && XformSystem is TransformSystem { RenderPoseLerp: true })
        {
            var extent = Vector2.Max(Vector2.Abs(bounds.BottomLeft - pos), Vector2.Abs(bounds.TopRight - pos));
            bounds = Box2.CenteredAround(pos, new Vector2(2 * (extent.Length() + TransformSystem.RenderPoseMargin)));
        }

        return bounds;
    }

    #endregion
}
