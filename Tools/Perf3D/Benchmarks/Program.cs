using System.Numerics;
using BenchmarkDotNet.Attributes;
using BenchmarkDotNet.Running;
using Robust.Client3D;
using Robust.Client3D.Assets;
using Robust.Shared.Maths;
using Robust.Shared3D;

if (args.Length != 0 && args[0] == "--spatial")
{
    SpatialProbe.Run(args[1..]);
    return;
}

BenchmarkSwitcher.FromAssembly(typeof(Work3D).Assembly).Run(args);

[MemoryDiagnoser]
public class Work3D
{
    private readonly AuthoritativeWorld3D _world = new();
    private readonly List<int> _hits = new();
    private readonly LinearSpatialIndex3<int> _index = new();
    private Box3[] _bounds = default!;
    private StaticCollisionIndex3D _tree = default!;
    private PredictedPlayer3D _prediction = default!;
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
        _bounds = Enumerable.Range(0, 1024)
            .Select(i => Box3.CenteredAround(new Vector3(i,0,0), Vector3.One)).ToArray();
        _tree = new StaticCollisionIndex3D(_bounds);
        _prediction = new PredictedPlayer3D(DemoWorld3D.SpawnPosition);
        for (var i = 0; i < 12; i++)
            _prediction.Step(Vector2.UnitY, i == 6, 0, AuthoritativeWorld3D.FixedDelta);
        _gltf = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "demo.gltf"));
    }

    [Benchmark] public SnapshotMessage3D Snapshot() => _world.CreateSnapshot();
    [Benchmark] public string Encode() => NetworkProtocol3D.Serialize(_snapshot);
    [Benchmark] public MeshData3D Mesh() => GltfStaticMeshLoader3D.Load(_gltf);
    [Benchmark] public void Reconcile() => _prediction.Reconcile(_snapshot.Players[0]);
    [Benchmark] public StaticCollisionIndex3D BuildTree() => new(_bounds);
    [Benchmark] public int QueryTree()
    {
        _tree.Query(Box3.CenteredAround(Vector3.Zero, Vector3.One), _hits);
        return _hits.Count;
    }

    [Benchmark] public int Query()
    {
        _hits.Clear();
        _index.Query(Box3.CenteredAround(Vector3.Zero, Vector3.One), _hits);
        return _hits.Count;
    }
}
