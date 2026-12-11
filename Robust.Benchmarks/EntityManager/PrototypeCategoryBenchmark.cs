using System;
using System.Collections.Generic;
using System.Text;
using BenchmarkDotNet.Attributes;
using Robust.Shared.Prototypes;
using Robust.UnitTesting.Server;

namespace Robust.Benchmarks.EntityManager;

[MemoryDiagnoser]
public class PrototypeCategoryBenchmark
{
    private readonly Dictionary<Type, HashSet<string>> _modified = new()
    {
        [typeof(EntityCategoryPrototype)] = ["Shared"]
    };

    private IPrototypeManager _prototypes = default!;

    [Params(1, 6)]
    public int Depth { get; set; }

    [GlobalSetup]
    public void Setup()
    {
        var yaml = new StringBuilder("- type: entityCategory\n  id: Shared\n");
        yaml.Append("- type: entity\n  id: Root\n  abstract: true\n  categories: [Shared]\n");

        var parents = "Root";
        for (var i = 0; i < Depth; i++)
        {
            foreach (var side in new[] { "Left", "Right" })
                yaml.Append($"- type: entity\n  id: {side}{i}\n  abstract: true\n  parent: {parents}\n");

            parents = $"[Left{i}, Right{i}]";
        }

        for (var leaf = 0; leaf < 256; leaf++)
            yaml.Append($"- type: entity\n  id: Leaf{leaf}\n  parent: {parents}\n");

        var sim = RobustServerSimulation.NewSimulation().RegisterPrototypes(pm => pm.LoadString(yaml.ToString())).InitializeInstance();
        _prototypes = sim.Resolve<IPrototypeManager>();
    }

    [Benchmark]
    public void ReloadCategory() => _prototypes.ReloadPrototypes(_modified);
}
