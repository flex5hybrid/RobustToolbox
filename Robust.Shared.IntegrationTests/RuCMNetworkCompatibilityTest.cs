using System;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using Moq;
using NUnit.Framework;
using Robust.Server;
using Robust.Server.Configuration;
using Robust.Server.Network.Transfer;
using Robust.Server.Reflection;
using Robust.Server.Serialization;
using Robust.Server.ServerStatus;
using Robust.Shared.Configuration;
using Robust.Shared.GameObjects;
using Robust.Shared.GameStates;
using Robust.Shared.IoC;
using Robust.Shared.Log;
using Robust.Shared.Map.Components;
using Robust.Shared.Maths;
using Robust.Shared.Network;
using Robust.Shared.Network.Transfer;
using Robust.Shared.Profiling;
using Robust.Shared.Reflection;
using Robust.Shared.Replays;
using Robust.Shared.Serialization;
using Robust.Shared.Timing;

namespace Robust.UnitTesting.Shared;

/// <summary>
/// Compare with the pinned 298 integration base (#45) and, in the migration job,
/// with the 297.0.1 contract. Both baselines were measured on the original engine
/// revisions using this exact fixture. Never derive expectations from the build under test.
/// </summary>
[TestFixture, NonParallelizable]
internal sealed class RuCMNetworkCompatibilityTest
{
    // Robust.Shared [NetSerializable] type set as seen by NetSerializer (type ids and names).
    private const string SerializerTypesHash = "9360BCA8121952692B9D8678684DC179CA544443BA1186C6DBD768ADBDBDE796";

    // Bytes of a fixed GameState with full and delta transform states and a map grid delta.
    private const string GameStateWireHash = "9BAB9ED341BE1A5189DE483595DFB3BCB7CF4E8B42DFEDD80F9F3FEBB4FC62FB";

    // Concrete NetMessage types in Robust.Shared.
    private const string NetMessagesHash = "E93843AB49A5ECD91D3355647702BBBE32B5B0DF1479D6785AC365889447486E";

    // Every CVar in Robust.Shared that is not CLIENTONLY: name, flags, value type.
    private const string SharedCVarsHash = "BCFD44EAFA882E8224FC405D914192AC9D52D3341D7466870EA7C7925F638A4E";

    private DependencyCollection _container = default!;
    private IRobustSerializer _serializer = default!;

    [OneTimeSetUp]
    public void Setup()
    {
        _container = new DependencyCollection();
        _container.Register<ILogManager, LogManager>();
        _container.Register<IConfigurationManager, ServerNetConfigurationManager>();
        _container.Register<IConfigurationManagerInternal, ServerNetConfigurationManager>();
        _container.Register<INetManager, NetManager>();
        _container.Register<IHWId, DummyHWId>();
        _container.Register<IReflectionManager, ServerReflectionManager>();
        _container.Register<IRobustSerializer, ServerRobustSerializer>();
        _container.Register<IRobustMappedStringSerializer, RobustMappedStringSerializer>();
        _container.Register<IAuthManager, AuthManager>();
        _container.Register<IGameTiming, GameTiming>();
        _container.Register<ProfManager, ProfManager>();
        _container.RegisterInstance<ITransferManager>(Mock.Of<ITransferManager>());
        _container.Register<HttpClientHolder>();
        _container.RegisterInstance<IReplayRecordingManager>(new Mock<IReplayRecordingManager>().Object);
        _container.BuildGraph();

        var cfg = _container.Resolve<IConfigurationManagerInternal>();
        cfg.Initialize(true);
        cfg.LoadCVarsFromAssembly(typeof(IConfigurationManager).Assembly);

        _container.Resolve<IReflectionManager>().LoadAssemblies(typeof(IRobustSerializer).Assembly);
        IoCManager.InitThread(_container, replaceExisting: true);
        _container.Resolve<INetManager>().Initialize(true);

        _serializer = _container.Resolve<IRobustSerializer>();
        _serializer.Initialize();
        _container.Resolve<IRobustMappedStringSerializer>().LockStrings();
    }

    [OneTimeTearDown]
    public void TearDown()
    {
        IoCManager.Clear();
    }

    [Test]
    public void SerializerTypeSetUnchanged()
    {
        Check(nameof(SerializerTypesHash), SerializerTypesHash, _serializer.GetSerializableTypesHashString());
    }

    [Test]
    public void GameStateWireFormatUnchanged()
    {
        var full = new TransformComponentState(new Vector2(1.5f, -2.25f), new Angle(0.75), new NetEntity(2), false, true);
        var delta = new TransformComponentDeltaState
        {
            ChangedFields = (1UL << SharedTransformSystem.TransformLocalPositionIndex)
                            | (1UL << SharedTransformSystem.TransformLocalRotationIndex)
                            | (1UL << SharedTransformSystem.TransformAnchoredIndex),
            LocalPosition = new Vector2(-3f, 4.5f),
            Rotation = new Angle(-1.25),
            Anchored = true,
        };
        var allFields = new TransformComponentDeltaState
        {
            ChangedFields = ulong.MaxValue >> (64 - 5),
            LocalPosition = new Vector2(7f, 8f),
            Rotation = new Angle(2.5),
            ParentID = new NetEntity(9),
            NoLocalRotation = true,
            Anchored = false,
        };

        var state = new Robust.Shared.GameStates.GameState(
            new GameTick(100),
            new GameTick(101),
            7,
            new[]
            {
                new EntityState(new NetEntity(5), new[] { new ComponentChange(1, full, new GameTick(101)) }, new GameTick(101)),
                new EntityState(new NetEntity(6), new[]
                {
                    new ComponentChange(1, delta, new GameTick(101)),
                    new ComponentChange(2, new MapGridComponentDeltaState(16, chunkData: null, default), new GameTick(99)),
                }, new GameTick(101)),
                new EntityState(new NetEntity(8), new[] { new ComponentChange(1, allFields, new GameTick(100)) }, new GameTick(100)),
                new EntityState(new NetEntity(10), Array.Empty<ComponentChange>(), new GameTick(50)),
            },
            Array.Empty<SessionState>(),
            new[] { new NetEntity(11), new NetEntity(12) });

        using var stream = new MemoryStream();
        _serializer.Serialize(stream, state);
        Check(nameof(GameStateWireHash), GameStateWireHash, Sha(stream.ToArray()));
    }

    [Test]
    public void NetMessageSetUnchanged()
    {
        var names = typeof(NetMessage).Assembly.GetTypes()
            .Where(t => t.IsSubclassOf(typeof(NetMessage)) && !t.IsAbstract)
            .Select(t => t.FullName!)
            .OrderBy(n => n, StringComparer.Ordinal);

        Check(nameof(NetMessagesHash), NetMessagesHash, Sha(string.Join("\n", names)));
    }

    [Test]
    public void NetworkVisibleCVarsUnchanged()
    {
        var defs = typeof(CVarDef).Assembly.GetTypes()
            .Where(t => t.GetCustomAttribute<CVarDefsAttribute>() != null)
            .SelectMany(t => t.GetFields(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static))
            .Where(f => typeof(CVarDef).IsAssignableFrom(f.FieldType))
            .Select(f => (CVarDef) f.GetValue(null)!)
            .Where(d => (d.Flags & CVar.CLIENTONLY) == 0)
            .Select(d => $"{d.Name}|{(int) d.Flags}|{d.DefaultValue.GetType().FullName}")
            .OrderBy(n => n, StringComparer.Ordinal);

        Check(nameof(SharedCVarsHash), SharedCVarsHash, Sha(string.Join("\n", defs)));
    }

    private static string Sha(string text) => Sha(Encoding.UTF8.GetBytes(text));

    private static string Sha(byte[] data) => Convert.ToHexString(SHA256.HashData(data));

    private static void Check(string name, string expected, string actual)
    {
        var target = Environment.GetEnvironmentVariable("RUCM_PROTOCOL_TARGET") ?? "298";
        var reference = target switch
        {
            "297" => "818cb39a9",
            "298" => "c056f126a",
            _ => throw new ArgumentException($"Unknown RuCM reference {target}"),
        };
        // Keep all four original 297 expected values above, including the shared wire fixture.
        if (target == "298")
            expected = name switch
            {
                nameof(SerializerTypesHash) => "F1BB8AD3190BD4AC0C7EDB9AB18178DFDE6D0755ED48026BCBDE56E010452158",
                nameof(NetMessagesHash) => "BC7FBC6D702522E531943936E800616EC0536C62D96DD896EBE081FEAE923DC4",
                nameof(SharedCVarsHash) => "EC2A565DCDD276FC5F9269AF4F2A460B8414639C3E746FC68E11C7D0BFD8E047",
                nameof(GameStateWireHash) => GameStateWireHash,
                _ => throw new ArgumentException(name),
            };

        TestContext.Out.WriteLine($"{reference} {name} = {actual}");
        Assert.That(actual, Is.EqualTo(expected),
            $"{name} differs from the RuCM server engine ({reference}): the change is not network compatible.");
    }
}
