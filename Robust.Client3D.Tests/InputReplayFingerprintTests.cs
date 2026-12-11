using System.Security.Cryptography;
using NUnit.Framework;
using Robust.Shared3D;

namespace Robust.Client3D.Tests;

[TestFixture]
public sealed class InputReplayFingerprintTests
{
    [Test]
    public void MovementJumpCollisionAndInputAckMatchReferenceAtEveryStep()
    {
        var world = new AuthoritativeWorld3D();
        var player = world.AddPlayer(1);
        using var buffer = new MemoryStream();
        using var writer = new BinaryWriter(buffer);
        for (var tick = 1; tick <= 720; tick++)
        {
            var phase = (tick - 1) / 120;
            var input = new InputMessage3D
            {
                Sequence = (ulong) tick,
                MovementX = phase switch { 0 or 3 => 1f, 1 or 5 => -1f, _ => 0f },
                MovementY = phase switch { 1 or 2 => 1f, 3 or 4 => -1f, _ => 0f },
                Jump = tick % 113 == 19,
                FacingYaw = phase * .75f,
            };
            Assert.That(world.ApplyInput(player.PlayerId, input), Is.True);
            world.Step();
            var state = player.CreateSnapshot();
            writer.Write(world.Tick);
            writer.Write(state.AcknowledgedInput);
            writer.Write(state.Grounded);
            Write(state.PositionX);
            Write(state.PositionY);
            Write(state.PositionZ);
            Write(state.VelocityX);
            Write(state.VelocityY);
            Write(state.VelocityZ);
            Write(state.FacingYaw);
        }

        writer.Flush();
        var digest = Convert.ToHexString(SHA256.HashData(buffer.GetBuffer().AsSpan(0, (int) buffer.Length)));
        Assert.That(digest, Is.EqualTo("792A8A053420A9FA71CE73DEC29BE9C4A4CAF0E8C792BC4A9A1ED3B2307FB953"));

        // Quantize at the observation boundary only. Simulation and presentation keep full precision.
        void Write(float value) => writer.Write(checked((int) MathF.Round(value * 100f)));
    }
}
