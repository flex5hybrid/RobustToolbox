using System.Numerics;
using BenchmarkDotNet.Attributes;
using BenchmarkDotNet.Running;
using Robust.Client3D.Assets;
using Robust.Shared.Maths;
using Robust.Shared3D;

BenchmarkSwitcher.FromAssembly(typeof(Work3D).Assembly).Run(args);

[MemoryDiagnoser]
public class Work3D
{
    private readonly AuthoritativeWorld3D _world = new();
    private readonly List<int> _hits = new();
    private readonly LinearSpatialIndex3<int> _index = new();
    private SnapshotMessage3D _snapshot = default!;
    private byte[] _gltf = default!;

    [GlobalSetup]
    public void Setup()
    {
        for (int i = 1; i <= 32; i++)
            _world.AddPlayer(i);
        _snapshot = _world.CreateSnapshot();
        for (int i = 0; i < 1024; i++)
            _index.Add(i, Box3.CenteredAround(new Vector3(i,0,0), Vector3.One));
        _gltf = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "demo.gltf"));
    }

    [Benchmark] public SnapshotMessage3D Snapshot() => _world.CreateSnapshot();
    [Benchmark] public string Encode() => NetworkProtocol3D.Serialize(_snapshot);
    [Benchmark] public MeshData3D Mesh() => GltfStaticMeshLoader3D.Load(_gltf);
    [Benchmark] public int Query()
    {
        _hits.Clear();
        _index.Query(Box3.CenteredAround(Vector3.Zero, Vector3.One), _hits);
        return _hits.Count;
    }
}
