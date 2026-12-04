using System.Linq;
using NUnit.Framework;
using Robust.Client.PerfLab;
using Robust.Shared.Profiling;

namespace Robust.Client.Tests.PerfLab;

[TestFixture]
[TestOf(typeof(ProfTreeAggregator))]
public sealed class ProfTreeAggregatorTest
{
    private static ProfBuffer NewBuffer() => new()
    {
        LogBuffer = new ProfLog[64],
        IndexBuffer = new ProfIndex[8],
    };

    private static void Start(ref ProfBuffer b)
    {
        ref var l = ref b.Log(b.LogWriteOffset++);
        l = default;
        l.Type = ProfLogType.GroupStart;
    }

    private static void End(ref ProfBuffer b, long start, int name, float seconds)
    {
        ref var l = ref b.Log(b.LogWriteOffset++);
        l = default;
        l.Type = ProfLogType.GroupEnd;
        l.GroupEnd.StartIndex = start;
        l.GroupEnd.StringId = name;
        l.GroupEnd.Value = new ProfValue { Type = ProfValueType.TimeAllocSample, TimeAllocSample = new TimeAndAllocSample { Time = seconds, Alloc = 8 } };
    }

    private static void Value(ref ProfBuffer b, int name, float seconds)
    {
        ref var l = ref b.Log(b.LogWriteOffset++);
        l = default;
        l.Type = ProfLogType.Value;
        l.Value.StringId = name;
        l.Value.Value = new ProfValue { Type = ProfValueType.TimeAllocSample, TimeAllocSample = new TimeAndAllocSample { Time = seconds } };
    }

    [Test]
    public void BuildsNestedTree_AndAccumulatesAcrossFrames()
    {
        // Frame: Group 1 { Value 2 (1ms), Group 3 { Value 2 (2ms) } }
        var agg = new ProfTreeAggregator();
        var b = NewBuffer();
        for (var frame = 0; frame < 2; frame++)
        {
            var start = b.LogWriteOffset;
            Start(ref b);
            Value(ref b, 2, 0.001f);
            var inner = b.LogWriteOffset;
            Start(ref b);
            Value(ref b, 2, 0.002f);
            End(ref b, inner, 3, 0.0025f);
            End(ref b, start, 1, 0.004f);
            Assert.That(agg.AggregateFrame(b, start, b.LogWriteOffset));
            agg.EndFrame(frame, keepSpike: frame == 1);
        }

        var nodes = agg.Nodes.ToArray();
        // root + {1} + {1>2} + {1>3} + {1>3>2}
        Assert.That(agg.NodeCount, Is.EqualTo(5));
        var outer = nodes[1];
        Assert.That(outer.StringId, Is.EqualTo(1));
        Assert.That(outer.TotalSeconds, Is.EqualTo(0.008).Within(1e-6));
        Assert.That(outer.Count, Is.EqualTo(2));
        // Same name (2) under different parents → different nodes.
        Assert.That(nodes.Count(n => n.StringId == 2), Is.EqualTo(2));
        Assert.That(agg.FramesAggregated, Is.EqualTo(2));
        Assert.That(agg.Spikes, Has.Count.EqualTo(1));
    }

    [Test]
    public void OverwrittenFrame_IsReported()
    {
        var agg = new ProfTreeAggregator();
        var b = NewBuffer();
        b.LogWriteOffset = 1000;
        Assert.That(agg.AggregateFrame(b, 0, 1000), Is.False);
        Assert.That(agg.FramesOverwritten, Is.EqualTo(1));
    }
}
