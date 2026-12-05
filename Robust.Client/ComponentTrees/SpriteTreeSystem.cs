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

    public override void Initialize()
    {
        base.Initialize();
        Subs.CVar(_configuration, RtInfraCVars.SpritePoseIndex, SetPoseIndexEnabled, true);
    }

    public override void Shutdown()
    {
        _poses.Clear();
        base.Shutdown();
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
                _poses.TrySet(entry.Uid, new(entry.Component, owner, position, rotation));
            }
        }
    }

    protected override void OnCompRemoved(EntityUid uid, SpriteComponent component, ComponentRemove args)
    {
        if (UseCachedPoses)
            _poses.Remove(uid);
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
        if (!sprite.TreeUpdateQueued && sprite.TreeUid == tree && _poses.TryGet(uid, out var pose)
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

    #region Component Tree Overrides
    protected override bool DoFrameUpdate => true;
    protected override bool DoTickUpdate => false;
    protected override bool Recursive => true;

    protected override Box2 ExtractAabb(in ComponentTreeEntry<SpriteComponent> entry, Vector2 pos, Angle rot)
    {
        if (UseCachedPoses && entry.Component.TreeUid is { } owner)
            _poses.TrySet(entry.Uid, new(entry.Component, owner, pos, rot));

        // TODO SPRITE optimize this
        // Because the just take the BB of the rotated BB, I'm pretty sure we do a lot of unnecessary maths.
        return _sprite.CalculateBounds((entry.Uid, entry.Component), pos, rot, default).CalcBoundingBox();
    }

    #endregion
}
