using System;
using System.Collections.Generic;
using System.Threading;
using NUnit.Framework;
using Robust.Shared.Asynchronous;
using Robust.Shared.IoC;
using Robust.Shared.Log;
using Robust.Shared.Timing;
using Timer = Robust.Shared.Timing.Timer;

namespace Robust.UnitTesting.Shared.Timing
{
    [TestFixture]
    [TestOf(typeof(Timer))]
    internal sealed class TimerTest : OurRobustUnitTest
    {
        private LogCatcher _catcher = default!;

        [OneTimeSetUp]
        public void InstallLogCatcher()
        {
            var logManager = IoCManager.Resolve<ILogManager>();

            _catcher = new LogCatcher();
            logManager.GetSawmill("timer").AddHandler(_catcher);
            logManager.GetSawmill("async").AddHandler(_catcher);
        }

        [Test]
        public void TestSpawn()
        {
            var timerManager = IoCManager.Resolve<ITimerManager>();

            var fired = false;

            Timer.Spawn(TimeSpan.FromMilliseconds(500), () => fired = true);
            Assert.That(fired, Is.False);

            // Set timers ahead 250 ms
            timerManager.UpdateTimers(new FrameEventArgs(.25f));
            Assert.That(fired, Is.False);
            // Another 300ms should do it.
            timerManager.UpdateTimers(new FrameEventArgs(.30f));
            Assert.That(fired, Is.True);
        }

        [Test]
        public void TestAsyncDelay()
        {
            var timerManager = IoCManager.Resolve<ITimerManager>();
            var ran = false;

            async void Run()
            {
                await Timer.Delay(TimeSpan.FromMilliseconds(500));
                ran = true;
            }

            Run();
            Assert.That(ran, Is.False);

            // Set timers ahead 250 ms
            timerManager.UpdateTimers(new FrameEventArgs(.25f));
            Assert.That(ran, Is.False);

            // Another 300ms should do it.
            timerManager.UpdateTimers(new FrameEventArgs(.30f));
            Assert.That(ran, Is.True);
        }

        [Test]
        public void DelayObservesCancellation()
        {
            var manager = IoCManager.Resolve<ITimerManager>();
            using var source = new CancellationTokenSource();
            var pending = Timer.Delay(500, source.Token);
            source.Cancel();
            var alreadyCancelled = Timer.Delay(TimeSpan.FromSeconds(1), source.Token);

            manager.UpdateTimers(new FrameEventArgs(1));
            Assert.That(pending.IsCanceled, Is.True);
            Assert.That(alreadyCancelled.IsCanceled, Is.True);
            Assert.That(Assert.Throws<System.Threading.Tasks.TaskCanceledException>(
                () => pending.GetAwaiter().GetResult())!.CancellationToken, Is.EqualTo(source.Token));
        }

        [Test]
        public void CallbackCanCancelSiblingAndAppendTimersInOrder()
        {
            var manager = IoCManager.Resolve<ITimerManager>();
            using var sibling = new CancellationTokenSource();
            using var repeating = new CancellationTokenSource();
            var calls = new List<string>();
            Timer.Spawn(100, () =>
            {
                calls.Add("first");
                sibling.Cancel();
                Timer.Spawn(0, () => calls.Add("added"));
                Timer.SpawnRepeating(0, () => calls.Add("repeating"), repeating.Token);
            });
            Timer.Spawn(100, () => calls.Add("cancelled"), sibling.Token);
            Timer.Spawn(100, () => calls.Add("last"));

            manager.UpdateTimers(new FrameEventArgs(0.1f));
            Assert.That(calls, Is.EqualTo(new[] { "first", "last", "added", "repeating" }));
            manager.UpdateTimers(new FrameEventArgs(0.5f));
            repeating.Cancel();
            manager.UpdateTimers(new FrameEventArgs(1));
            Assert.That(calls, Is.EqualTo(new[] { "first", "last", "added", "repeating", "repeating" }));
        }

        [Test]
        public void TestCancellation()
        {
            var timerManager = IoCManager.Resolve<ITimerManager>();

            var cts = new CancellationTokenSource();
            var ran = false;
            Timer.Spawn(1000, () => ran = true, cts.Token);

            timerManager.UpdateTimers(new FrameEventArgs(.5f));

            Assert.That(ran, Is.False);

            cts.Cancel();

            timerManager.UpdateTimers(new FrameEventArgs(.6f));

            Assert.That(ran, Is.False);
        }
    }
}
