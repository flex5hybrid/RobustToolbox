using NUnit.Framework;
using Robust.Packaging.AssetProcessing;
using Robust.Packaging.AssetProcessing.Passes;

namespace Robust.Packaging.Tests;

[TestFixture]
public sealed class AssetGraphExecutionTest
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    [Test]
    public async Task WorkersAreBoundedAndDoNotOccupyRequestThreads()
    {
        using var release = new ManualResetEventSlim();
        var busy = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var active = 0;
        var completed = 0;
        var invalidWorker = 0;
        var scope = new AsyncLocal<string?>();
        var input = new AssetPassPipe { Parallelize = true };
        var sink = new CallbackPass(file =>
        {
            if (Thread.CurrentThread.IsThreadPoolThread || scope.Value != file.Path)
                Interlocked.Exchange(ref invalidWorker, 1);

            var count = Interlocked.Increment(ref active);
            if (count > 2)
                Interlocked.Exchange(ref invalidWorker, 1);
            if (count == 2)
                busy.TrySetResult();

            if (!release.Wait(Timeout))
                throw new TimeoutException();
            Interlocked.Decrement(ref active);
            Interlocked.Increment(ref completed);
        });
        sink.AddDependency(input);
        AssetGraph.CalculateGraph([input, sink], null, 2);

        try
        {
            for (var i = 0; i < 32; i++)
            {
                scope.Value = i.ToString();
                input.InjectFileFromText(scope.Value, "");
            }

            input.InjectFinished();
            await busy.Task.WaitAsync(Timeout);
            await Task.Run(() => Thread.CurrentThread.IsThreadPoolThread).WaitAsync(Timeout);
            Assert.That(sink.FinishedTask.IsCompleted, Is.False);
        }
        finally
        {
            release.Set();
        }

        await sink.FinishedTask.WaitAsync(Timeout);
        Assert.That(completed, Is.EqualTo(32));
        Assert.That(invalidWorker, Is.Zero);
        Assert.That(sink.Published, Is.True);
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task FailureWaitsForRunningWriterAndDiscardsQueuedWork(bool external)
    {
        using var release = new ManualResetEventSlim();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var failed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var exited = false;
        var input = new AssetPassPipe { Parallelize = true };
        var sink = new CallbackPass(file =>
        {
            if (file.Path == "running")
            {
                entered.SetResult();
                if (!release.Wait(Timeout))
                    throw new TimeoutException();
                exited = true;
            }
            else
            {
                failed.SetResult();
                throw new InvalidDataException("bad asset");
            }
        });
        sink.AddDependency(input);
        AssetGraph.CalculateGraph([input, sink], null, 2);
        input.InjectFileFromText("running", "");
        await entered.Task.WaitAsync(Timeout);

        Task drain = Task.CompletedTask;
        try
        {
            if (external)
            {
                drain = sink.AbortAsync(new InvalidDataException("bad source"));
                Assert.That(drain.IsCompleted, Is.False);
            }
            else
            {
                input.InjectFileFromText("failed", "");
                input.InjectFinished();
                await failed.Task.WaitAsync(Timeout);
            }

            Assert.That(sink.FinishedTask.IsCompleted, Is.False);
        }
        finally
        {
            release.Set();
        }

        await drain.WaitAsync(Timeout);
        var error = Assert.ThrowsAsync<InvalidDataException>(async () => await sink.FinishedTask.WaitAsync(Timeout));
        Assert.That(error!.Message, Is.EqualTo(external ? "bad source" : "bad asset"));
        Assert.That(exited, Is.True);
        Assert.That(sink.Published, Is.False);
    }

    private sealed class CallbackPass(Action<AssetFile> callback) : AssetPass
    {
        public bool Published { get; private set; }

        protected override AssetFileAcceptResult AcceptFile(AssetFile file)
        {
            callback(file);
            return AssetFileAcceptResult.Consumed;
        }

        protected override void AcceptFinished() => Published = true;
    }
}
