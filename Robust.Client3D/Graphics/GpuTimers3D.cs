using System;
using OpenToolkit.Graphics.OpenGL4;
using Robust.Shared3D;

namespace Robust.Client3D.Graphics;

/// <summary>Read elapsed time only after the driver reports the result is available.</summary>
internal sealed class GpuTimers3D : IDisposable
{
    private readonly int[] _queries = new int[8];
    private readonly long[] _issued = new long[8];
    private int _slot;

    public GpuTimers3D()
    {
        for (var i = 0; i < _queries.Length; i++)
            _queries[i] = GL.GenQuery();
    }

    public bool Begin(long frame)
    {
        var query = _queries[_slot];
        if (_issued[_slot] > 0)
        {
            GL.GetQueryObject(query, GetQueryObjectParam.QueryResultAvailable, out int ready);
            if (ready == 0)
            {
                Perf3D.Mark("gpu_busy", 0, frame: frame);
                return false;
            }

            GL.GetQueryObject(query, GetQueryObjectParam.QueryResult, out long ns);
            Perf3D.Mark("gpu_us", 0, frame: _issued[_slot], value: ns / 1000);
        }

        GL.BeginQuery(QueryTarget.TimeElapsed, query);
        _issued[_slot] = frame;
        return true;
    }

    public void End()
    {
        GL.EndQuery(QueryTarget.TimeElapsed);
        _slot = (_slot + 1) % _queries.Length;
    }

    public void Dispose()
    {
        foreach (var query in _queries)
            GL.DeleteQuery(query);
    }
}
