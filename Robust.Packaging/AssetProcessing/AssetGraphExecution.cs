namespace Robust.Packaging.AssetProcessing;

/// <summary>Schedules the CPU and blocking file work of one build away from the server thread pool.</summary>
internal sealed class AssetGraphExecution(IReadOnlyCollection<AssetPass> passes, int parallelism)
{
    internal static int DefaultParallelism => Math.Clamp(Environment.ProcessorCount - 1, 1, 4);

    private readonly object _gate = new();
    private readonly Queue<(ExecutionContext? Context, Action Job)> _jobs = new();
    private readonly TaskCompletionSource _drained = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _workers;
    private int _idle;
    private int _active;
    private int _unfinished = passes.Count;
    private readonly List<AssetPass> _completedSinks = [];
    private Exception? _failure;

    internal void Enqueue(Action job)
    {
        lock (_gate)
        {
            if (_failure != null)
                return;

            _jobs.Enqueue((ExecutionContext.Capture(), job));
            if (_idle > 0)
                Monitor.Pulse(_gate);
            if (_jobs.Count <= _idle || _workers >= parallelism)
                return;

            var worker = new Thread(Work) { IsBackground = true, Name = "Asset packaging" };
            worker.UnsafeStart();
            _workers++;
        }
    }

    private void Work()
    {
        while (true)
        {
            (ExecutionContext? Context, Action Job) work;
            lock (_gate)
            {
                while (!_jobs.TryDequeue(out work))
                {
                    if (_failure != null || _unfinished == 0)
                    {
                        _workers--;
                        return;
                    }

                    // Reuse a worker across a short gap while producers enumerate files.
                    // An abandoned graph must not retain an idle thread indefinitely.
                    _idle++;
                    var signalled = Monitor.Wait(_gate, TimeSpan.FromSeconds(1));
                    _idle--;
                    if (!signalled && _jobs.Count == 0)
                    {
                        _workers--;
                        return;
                    }
                }

                _active++;
            }

            try
            {
                if (work.Context == null)
                    work.Job();
                else
                    ExecutionContext.Run(work.Context, static job => ((Action) job!)(), work.Job);
            }
            catch (Exception e)
            {
                Fail(e);
            }
            finally
            {
                Exit();
            }
        }
    }

    internal bool Enter()
    {
        lock (_gate)
        {
            if (_failure != null)
                return false;
            _active++;
            return true;
        }
    }

    internal void Exit()
    {
        lock (_gate)
        {
            _active--;
            FinishIfDrained();
        }
    }

    internal bool Finish(AssetPass pass)
    {
        lock (_gate)
        {
            if (_failure != null || pass.ReportedFinished)
                return false;
            pass.ReportedFinished = true;
            if (pass.Dependents.Count == 0)
                _completedSinks.Add(pass);
            else
                pass.SetFinished();
            if (--_unfinished == 0)
                Monitor.PulseAll(_gate);
            return true;
        }
    }

    internal Task Fail(Exception error)
    {
        lock (_gate)
        {
            _failure ??= error;
            _jobs.Clear();
            Monitor.PulseAll(_gate);
            FinishIfDrained();
            return _drained.Task;
        }
    }

    private void FinishIfDrained()
    {
        if (_active != 0 || _jobs.Count != 0)
            return;

        if (_failure == null)
        {
            foreach (var sink in _completedSinks)
                sink.SetFinished();
            _completedSinks.Clear();
            return;
        }

        if (_drained.Task.IsCompleted)
            return;

        foreach (var pass in passes)
            pass.SetFailed(_failure);
        _completedSinks.Clear();
        _drained.SetResult();
    }
}
