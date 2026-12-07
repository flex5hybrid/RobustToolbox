using System;
using System.Collections.Generic;
using System.Numerics;
using System.Threading.Tasks;
using NUnit.Framework;
using Robust.Client;
using Robust.Client.GameObjects;
using Robust.Client.Infrastructure;
using Robust.Shared.Configuration;
using Robust.Shared.GameObjects;
using Robust.Shared.Map;
using Robust.Shared.Maths;
using Robust.Shared.Random;
using Robust.Shared.Timing;

namespace Robust.UnitTesting.Client.GameObjects;

/// <summary>
/// RT-INFRA R3 (<see cref="RtInfraCVars.RenderPoseLerp"/>): frame interpolation into render poses draws every entity
/// where stock interpolation, which moves the transforms, draws it, and leaves the transforms at their tick poses.
/// </summary>
/// <remarks>
/// The same scene (nested entities, moves below and above the interpolation distance, rotations, entities without
/// local rotation, an eye) is built twice, once per mode, and interpolated over several frames. Stock is read from the
/// transforms after <c>FrameUpdate</c>; R3 from the render-pose API. Values must be identical, not close: R3 runs the
/// same arithmetic on the same inputs.
/// </remarks>
public sealed class RenderPoseLerpTest : RobustIntegrationTest
{
    private static readonly float[] Steps = [0.1f, 0.35f, 0.35f, 0.6f, 0.95f];
    private const int ExternalMoveFrame = 3;

    private sealed record Drawn(Vector2 WorldPos, Angle WorldRot, Vector2 MapRelPos, Angle MapRelRot, Matrix3x2 Matrix);

    [Test]
    public async Task RenderPosesMatchStockInterpolation()
    {
        var client = StartClient();
        await client.WaitIdleAsync();
        await client.WaitPost(() => client.Resolve<IBaseClient>().StartSinglePlayer());
        await client.WaitIdleAsync();

        var cfg = client.Resolve<IConfigurationManager>();
        var timing = client.Resolve<IGameTiming>();
        var xformSys = client.System<TransformSystem>();
        var eyeSys = client.System<EyeSystem>();
        var mapSys = client.System<SharedMapSystem>();
        var entMan = client.EntMan;

        List<List<Drawn>> stock = new();
        List<Vector2> stockEye = new();
        List<List<Drawn>> r3 = new();
        List<Vector2> r3Eye = new();
        var interpolated = 0;

        await client.WaitPost(() =>
        {
            var savedRemainder = timing.TickRemainder;
            try
            {
                foreach (var mode in new[] { false, true })
                {
                    cfg.SetCVar(RtInfraCVars.RenderPoseLerp, mode);
                    var map = mapSys.CreateMap(out _);
                    var (ents, eye) = BuildScene(entMan, xformSys, map);
                    xformSys.Reset();

                    var ticks = ApplyMoves(entMan, xformSys, ents, new Random(1234));
                    var tickPoses = ents.ConvertAll(e => (entMan.GetComponent<TransformComponent>(e).LocalPosition,
                        entMan.GetComponent<TransformComponent>(e).LocalRotation));
                    var modified = ents.ConvertAll(e => entMan.GetComponent<MetaDataComponent>(e).EntityLastModifiedTick);

                    for (var f = 0; f < Steps.Length; f++)
                    {
                        var step = Steps[f];
                        if (f == ExternalMoveFrame)
                        {
                            // Something sets the transform between frames: stock draws that value until the next
                            // interpolation overwrites it, R3 must drop the row until then.
                            for (var i = 0; i < ents.Count; i += 7)
                            {
                                var xform = entMan.GetComponent<TransformComponent>(ents[i]);
                                xformSys.SetLocalPositionNoLerp(ents[i], new Vector2(i * 0.1f, 5f), xform);
                                tickPoses[i] = (xform.LocalPosition, xform.LocalRotation);
                                modified[i] = entMan.GetComponent<MetaDataComponent>(ents[i]).EntityLastModifiedTick;
                            }

                            var moved = ents.ConvertAll(e => Read(entMan, xformSys, e, map, mode));
                            (mode ? r3 : stock).Add(moved);
                            (mode ? r3Eye : stockEye).Add(Vector2.Zero);
                        }

                        timing.TickRemainder = TimeSpan.FromSeconds(timing.TickPeriod.TotalSeconds * step);
                        xformSys.FrameUpdate(0f);
                        eyeSys.FrameUpdate(0f);

                        var frame = ents.ConvertAll(e => Read(entMan, xformSys, e, map, mode));
                        var eyePos = entMan.GetComponent<EyeComponent>(eye).Eye!.Position.Position;
                        (mode ? r3 : stock).Add(frame);
                        (mode ? r3Eye : stockEye).Add(eyePos);

                        if (!mode)
                            continue;

                        interpolated += xformSys.RenderPoses.Count;
                        for (var i = 0; i < ents.Count; i++)
                        {
                            var xform = entMan.GetComponent<TransformComponent>(ents[i]);
                            Assert.That(xform.LocalPosition, Is.EqualTo(tickPoses[i].LocalPosition), $"entity {i} moved");
                            Assert.That(xform.LocalRotation, Is.EqualTo(tickPoses[i].LocalRotation), $"entity {i} rotated");
                            Assert.That(entMan.GetComponent<MetaDataComponent>(ents[i]).EntityLastModifiedTick,
                                Is.EqualTo(modified[i]), $"entity {i} dirtied by interpolation");
                        }
                    }

                    Assert.That(ticks, Is.GreaterThan(10), "scene must interpolate");
                    xformSys.Reset();
                    Assert.That(xformSys.RenderPoses, Is.Empty);
                    entMan.DeleteEntity(map);
                }
            }
            finally
            {
                cfg.SetCVar(RtInfraCVars.RenderPoseLerp, false);
                timing.TickRemainder = savedRemainder;
            }
        });

        Assert.That(interpolated, Is.GreaterThan(0), "R3 wrote no render poses");
        Assert.That(r3.Count, Is.EqualTo(stock.Count));
        for (var f = 0; f < stock.Count; f++)
        {
            for (var i = 0; i < stock[f].Count; i++)
            {
                Assert.That(r3[f][i], Is.EqualTo(stock[f][i]), $"frame {f}, entity {i}");
            }

            Assert.That(r3Eye[f], Is.EqualTo(stockEye[f]), $"frame {f}, eye");
        }
    }

    /// <summary>
    /// Map roots and children up to three levels deep, some without local rotation; the eye is on a nested entity.
    /// </summary>
    private static (List<EntityUid>, EntityUid) BuildScene(IEntityManager entMan, TransformSystem xformSys, EntityUid map)
    {
        var random = new Random(77);
        var ents = new List<EntityUid>();
        for (var i = 0; i < 60; i++)
        {
            var parent = i < 12 || random.Next(3) == 0 ? map : ents[random.Next(ents.Count)];
            var pos = new Vector2(random.NextFloat() * 20 - 10, random.NextFloat() * 20 - 10);
            var uid = entMan.SpawnEntity(null, new EntityCoordinates(parent, pos));
            xformSys.SetLocalRotationNoLerp(uid, new Angle(random.NextFloat() * 7 - 3.5));
            if (random.Next(6) == 0)
                xformSys.SetNoLocalRotation(uid, true);
            ents.Add(uid);
        }

        var eye = ents[^1];
        entMan.AddComponent<EyeComponent>(eye);
        return (ents, eye);
    }

    /// <summary>Predicted moves through the client setters, which start the interpolation as a tick would.</summary>
    private static int ApplyMoves(IEntityManager entMan, TransformSystem xformSys, List<EntityUid> ents, Random random)
    {
        var moved = 0;
        foreach (var uid in ents)
        {
            var xform = entMan.GetComponent<TransformComponent>(uid);
            var delta = random.Next(5) switch
            {
                0 => Vector2.Zero,
                1 => new Vector2(0.0001f, 0), // below the interpolation distance
                2 => new Vector2(3f, -1f), // teleport, above it
                _ => new Vector2(random.NextFloat() - 0.5f, random.NextFloat() - 0.5f),
            };
            var turn = random.Next(3) == 0 ? new Angle(random.NextFloat() * 6 - 3) : Angle.Zero;

            switch (random.Next(3))
            {
                case 0:
                    xformSys.SetLocalPosition(uid, xform.LocalPosition + delta, xform);
                    break;
                case 1:
                    xformSys.SetLocalRotation(uid, xform.LocalRotation + turn, xform);
                    break;
                default:
                    xformSys.SetLocalPositionRotation(uid, xform.LocalPosition + delta, xform.LocalRotation + turn, xform);
                    break;
            }

            if (xform.ActivelyLerping)
                moved++;
        }

        return moved;
    }

    private static Drawn Read(IEntityManager entMan, TransformSystem sys, EntityUid uid, EntityUid map, bool r3)
    {
        var xform = entMan.GetComponent<TransformComponent>(uid);
        if (!r3)
        {
            var (wp, wr) = sys.GetWorldPositionRotation(xform);
            var (rp, rr) = sys.GetRelativePositionRotation(xform, map);
            return new Drawn(wp, wr, rp, rr, sys.GetWorldMatrix(xform));
        }

        var (pos, rot) = sys.GetRenderWorldPositionRotation(xform);
        Assert.That(sys.GetRenderWorldPosition(xform), Is.EqualTo(pos));
        Assert.That(sys.GetRenderMapCoordinates(xform).Position, Is.EqualTo(pos));
        if (!sys.TryGetRenderRelativePositionRotation(xform, map, out var relPos, out var relRot))
            (relPos, relRot) = sys.GetRelativePositionRotation(xform, map);

        return new Drawn(pos, rot, relPos, relRot, sys.GetRenderWorldMatrix(xform));
    }
}
