using System.Collections.Generic;
using NUnit.Framework;
using Robust.Client.PerfLab;

namespace Robust.Client.Tests.PerfLab;

[TestFixture]
[TestOf(typeof(PerfLoopPhaseTracker))]
public sealed class PerfLoopPhaseTrackerTest
{
    private long _now;
    private readonly List<PerfLoopTimestamps> _frames = new();
    private int _beforeStart;

    private PerfLoopPhaseTracker NewTracker()
    {
        _now = 0;
        _frames.Clear();
        _beforeStart = 0;
        return new PerfLoopPhaseTracker((ref PerfLoopTimestamps ts) => _frames.Add(ts), () => _beforeStart++, () => _now);
    }

    [Test]
    public void NormalIteration_RecordsAllPhaseBoundaries()
    {
        var t = NewTracker();
        _now = 100; t.InputBegin();
        _now = 110; t.InputEnd();
        t.TickBegin();
        t.TickBegin();
        _now = 150; t.UpdateBegin();
        _now = 160; t.RenderBegin();
        _now = 200; t.RenderEnd();

        Assert.That(_frames, Has.Count.EqualTo(1));
        var f = _frames[0];
        Assert.That(f.FrameStart, Is.EqualTo(100));
        Assert.That(f.InputEnd, Is.EqualTo(110));
        Assert.That(f.TicksEnd, Is.EqualTo(150));
        Assert.That(f.UpdateEnd, Is.EqualTo(160));
        Assert.That(f.RenderEnd, Is.EqualTo(200));
        Assert.That(f.TickCount, Is.EqualTo(2));
        Assert.That(_beforeStart, Is.EqualTo(1));
    }

    [Test]
    public void RenderHandlerThrew_FrameIsClosedByNextIteration()
    {
        var t = NewTracker();
        _now = 100; t.InputBegin();
        _now = 110; t.InputEnd();
        _now = 120; t.UpdateBegin();
        _now = 130; t.RenderBegin();
        // Engine render handler threw: RenderEnd never called.
        _now = 300; t.InputBegin();

        Assert.That(_frames, Has.Count.EqualTo(1));
        Assert.That(_frames[0].RenderEnd, Is.EqualTo(300), "frame time must stay start-to-start");
        Assert.That(_frames[0].TickCount, Is.EqualTo(0));

        _now = 310; t.InputEnd();
        _now = 320; t.UpdateBegin();
        _now = 330; t.RenderBegin();
        _now = 340; t.RenderEnd();
        Assert.That(_frames, Has.Count.EqualTo(2));
        Assert.That(_frames[1].FrameStart, Is.EqualTo(300));
    }

    [Test]
    public void InputHandlerThrew_UnobservedTimeGoesToFailedPhase()
    {
        var t = NewTracker();
        _now = 100; t.InputBegin();
        // Engine input handler threw: InputEnd never called.
        _now = 150; t.UpdateBegin();
        _now = 160; t.RenderBegin();
        _now = 200; t.RenderEnd();

        var f = _frames[0];
        Assert.That(f.InputEnd, Is.EqualTo(150));
        Assert.That(f.TicksEnd, Is.EqualTo(150));
        Assert.That(f.InputEnd - f.FrameStart + (f.TicksEnd - f.InputEnd) + (f.UpdateEnd - f.TicksEnd) +
                    (f.RenderEnd - f.UpdateEnd), Is.EqualTo(f.RenderEnd - f.FrameStart));
    }

    [Test]
    public void RenderEndWithoutOpenFrame_IsIgnored()
    {
        var t = NewTracker();
        _now = 10; t.RenderEnd();
        Assert.That(_frames, Is.Empty);
    }
}
