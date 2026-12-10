using System.Collections.Generic;
using System.Numerics;
using System.Threading.Tasks;
using NUnit.Framework;
using Robust.Client;
using Robust.Client.ComponentTrees;
using Robust.Client.GameObjects;
using Robust.Client.Infrastructure;
using Robust.Shared.Configuration;
using Robust.Shared.GameObjects;
using Robust.Shared.Map;
using Robust.Shared.Maths;
using Robust.Shared.Utility;

namespace Robust.UnitTesting.Client.Infrastructure;

public sealed class SpritePoseIndexTest : RobustIntegrationTest
{
    [Test]
    public async Task RebuildsBoundsForStationarySpriteWhenRenderInterpolationChanges()
    {
        var client = StartClient();
        await client.WaitPost(() =>
        {
            client.Resolve<IBaseClient>().StartSinglePlayer();
            var entities = client.EntMan;
            var map = entities.System<SharedMapSystem>().CreateMap(out var mapId);
            var uid = entities.SpawnAttachedTo(null, new EntityCoordinates(map, Vector2.Zero));
            var sprite = entities.AddComponent<SpriteComponent>(uid);
            entities.System<SpriteSystem>().AddTextureLayer((uid, sprite), new ResPath("/Textures/noSprite.png"));

            var cfg = client.Resolve<IConfigurationManager>();
            var tree = entities.System<SpriteTreeSystem>();
            var outsideSprite = new Box2(1.5f, -0.1f, 1.6f, 0.1f);
            var results = new HashSet<Entity<SpriteComponent, TransformComponent>>();
            try
            {
                foreach (var enabled in new[] { false, true, false })
                {
                    cfg.SetCVar(RtInfraCVars.RenderPoseLerp, enabled);
                    tree.UpdateTreePositions();
                    results.Clear();
                    tree.QueryAabb(results, mapId, outsideSprite, approx: false);
                    Assert.That(results.Count, Is.EqualTo(enabled ? 1 : 0));
                }
            }
            finally
            {
                cfg.SetCVar(RtInfraCVars.RenderPoseLerp, false);
            }
        });
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task TracksParentMovementReparentingAndComponentReplacement(bool directRows)
    {
        var client = StartClient(new ClientIntegrationOptions
        {
            CVarOverrides =
            {
                [RtInfraCVars.SpritePoseIndex.Name] = "true",
                [RtInfraCVars.DirectPoseRows.Name] = directRows.ToString()
            }
        });
        await client.WaitPost(() =>
        {
            client.Resolve<IBaseClient>().StartSinglePlayer();
            var entities = client.EntMan;
            var map = entities.System<SharedMapSystem>().CreateMap();
            var transforms = entities.System<TransformSystem>();
            var tree = entities.System<SpriteTreeSystem>();
            var sprites = entities.System<SpriteSystem>();
            var root = entities.SpawnAttachedTo(null, new EntityCoordinates(map, new Vector2(3, 1)));
            var otherParent = entities.SpawnAttachedTo(null, new EntityCoordinates(map, new Vector2(7, 2)));
            var child = entities.SpawnAttachedTo(null, new EntityCoordinates(root, Vector2.One));
            var sprite = entities.AddComponent<SpriteComponent>(child);
            sprites.AddTextureLayer((child, sprite), new ResPath("/Textures/noSprite.png"));

            void AssertCurrentPose()
            {
                Assert.That(tree.TryGetPose(child, sprite, map, out var pos, out var rot), Is.True);
                Assert.That((pos, rot), Is.EqualTo(transforms.GetRelativePositionRotation(
                    entities.GetComponent<TransformComponent>(child), map)));
            }

            tree.UpdateTreePositions();
            AssertCurrentPose();
            transforms.SetLocalPositionRotation(root, new Vector2(-1, 2), Angle.FromDegrees(19));
            Assert.That(tree.TryGetPose(child, sprite, map, out _, out _), Is.False);
            tree.UpdateTreePositions();
            AssertCurrentPose();

            transforms.SetCoordinates(child, new EntityCoordinates(otherParent, new Vector2(0.25f, -1)));
            tree.UpdateTreePositions();
            AssertCurrentPose();

            var old = sprite;
            entities.RemoveComponent<SpriteComponent>(child);
            Assert.That(tree.TryGetPose(child, old, map, out _, out _), Is.False);
            sprite = entities.AddComponent<SpriteComponent>(child);
            sprites.AddTextureLayer((child, sprite), new ResPath("/Textures/noSprite.png"));
            tree.UpdateTreePositions();
            AssertCurrentPose();

            var cfg = client.Resolve<IConfigurationManager>();
            cfg.SetCVar(RtInfraCVars.SpritePoseIndex, false);
            Assert.That(tree.TryGetPose(child, sprite, map, out _, out _), Is.False);
            cfg.SetCVar(RtInfraCVars.SpritePoseIndex, true);
            AssertCurrentPose();
            entities.DeleteEntity(child);
            Assert.That(tree.TryGetPose(child, sprite, map, out _, out _), Is.False);
        });
    }
}
