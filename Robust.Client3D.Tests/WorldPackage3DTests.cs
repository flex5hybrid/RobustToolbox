using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using NUnit.Framework;
using Robust.Shared3D;

namespace Robust.Client3D.Tests;

[TestFixture]
public sealed class WorldPackage3DTests
{
    private const string First = "Worlds/first.json";
    private const string Second = "Worlds/second.json";
    private const string Model = "Assets/Models/objects/pyramid.gltf";
    private const string Buffer = "Assets/Models/buffers/mesh.bin";
    private const string Image = "Assets/Models/textures/base color.png";
    private DirectoryInfo _root = default!;

    [SetUp]
    public void SetUp()
    {
        _root = Directory.CreateTempSubdirectory("RobustWorld3D-");
        var source = Path.Combine(AppContext.BaseDirectory, "Assets", "Models", "bootstrap-pyramid.gltf");
        var model = JsonNode.Parse(File.ReadAllBytes(source))!;
        WriteSidecar("buffers", Buffer, "../buffers/mesh.bin");
        WriteSidecar("images", Image, "../textures/base%20color.png");
        Write(Model, Encoding.UTF8.GetBytes(model.ToJsonString()));
        WriteWorld(First, Model);
        WriteWorld(Second, Model);

        void WriteSidecar(string property, string path, string uri)
        {
            var node = model[property]![0]!;
            var inline = node["uri"]!.GetValue<string>();
            Write(path, Convert.FromBase64String(inline[(inline.IndexOf(',') + 1)..]));
            node["uri"] = uri;
        }
    }

    [TearDown]
    public void TearDown() => _root.Delete(recursive: true);

    [Test]
    public void SharedModelAndSidecarsHaveStableIdentityAcrossScenes()
    {
        var read = new HashSet<string>();
        var first = WorldPackage3D.Load(First, path =>
        {
            Assert.That(read.Add(path), Is.True, $"Repeated file read: {path}");
            return Read(path);
        });
        var second = WorldPackage3D.Load(Second, Read);
        Assert.That(second.Manifest.ContentSha256, Is.Not.EqualTo(first.Manifest.ContentSha256));
        Assert.That(second.Manifest.Dependencies, Is.EqualTo(first.Manifest.Dependencies));
        Assert.That(read, Is.EquivalentTo(new[] { First, Model, Buffer, Image }));
        Assert.That(first.Manifest.Dependencies.Select(entry => entry.Path), Is.EqualTo(new[] { Buffer, Model, Image }));
        foreach (var entry in first.Manifest.Dependencies)
        {
            var bytes = Read(entry.Path);
            Assert.That(entry.Size, Is.EqualTo(bytes.LongLength));
            Assert.That(entry.Sha256, Is.EqualTo(Convert.ToHexString(SHA256.HashData(bytes))));
        }

        var wire = NetworkProtocol3D.Serialize(new HelloMessage3D { Manifest = first.Manifest });
        var hello = NetworkProtocol3D.Deserialize<HelloMessage3D>(wire)!;
        var verified = ClientWorldSession3D.LoadAndVerify(_root.FullName, hello.Manifest!);
        Assert.That(verified.Definition.Objects, Has.Count.EqualTo(2));
        Assert.That(WorldPackage3D.Load(First, Read).Manifest.ContentSha256, Is.EqualTo(first.Manifest.ContentSha256));
    }

    [TestCase(Buffer)]
    [TestCase(Image)]
    [TestCase(Model)]
    public void ChangedBytesOfSameLengthIdentifyTheDependency(string path)
    {
        var manifest = WorldPackage3D.Load(First, Read).Manifest;
        var bytes = Read(path);
        bytes[0] ^= 1;
        Write(path, bytes);
        Assert.That(() => ClientWorldSession3D.LoadAndVerify(_root.FullName, manifest),
            Throws.TypeOf<InvalidDataException>().With.Message.Contains($"dependency hash mismatch for '{path}'")
                .And.Message.Contains(Convert.ToHexString(SHA256.HashData(bytes))));
    }

    [Test]
    public void GlbIncludesExternalBuffersAndImagesButNotEmbeddedChunks()
    {
        const string model = "Assets/Models/objects/alternate.glb";
        var json = JsonNode.Parse(Read(Model))!;
        var buffers = json["buffers"]!.AsArray();
        buffers.Add(buffers[0]!.DeepClone());
        buffers[0]!.AsObject().Remove("uri");
        Write(model, GlbStaticMeshLoader3DTests.BuildGlb(json.ToJsonString(), Read(Buffer)));
        WriteWorld(Second, model);
        var package = WorldPackage3D.Load(Second, Read);
        Assert.That(package.Manifest.Dependencies.Select(entry => entry.Path), Is.EqualTo(new[] { Buffer, model, Image }));
        Assert.That(ClientWorldSession3D.LoadAndVerify(_root.FullName, package.Manifest).Definition.Name, Is.EqualTo(Second));
    }

    [Test]
    public void MissingFileAndUnexpectedManifestEntryIdentifyTheResource()
    {
        var manifest = WorldPackage3D.Load(First, Read).Manifest;
        var extra = new WorldResourceDigest3D("missing-from-world.bin", 0, "00");
        var injected = manifest with { Dependencies = [.. manifest.Dependencies, extra] };
        Assert.That(() => ClientWorldSession3D.LoadAndVerify(_root.FullName, injected),
            Throws.TypeOf<InvalidDataException>().With.Message.Contains("unreferenced").And.Message.Contains(extra.Path));
        File.Delete(Path.Combine(_root.FullName, Buffer));
        Assert.That(() => ClientWorldSession3D.LoadAndVerify(_root.FullName, manifest),
            Throws.TypeOf<InvalidDataException>().With.Message.Contains(Buffer).And.Message.Contains(First));
    }

    [Test]
    public void ManifestVersionAndContentIdentityMustMatch()
    {
        var manifest = WorldPackage3D.Load(First, Read).Manifest;
        Assert.That(() => ClientWorldSession3D.LoadAndVerify(_root.FullName, manifest with { Version = 0 }),
            Throws.TypeOf<InvalidDataException>().With.Message.Contains("version 0"));
        Assert.That(() => ClientWorldSession3D.LoadAndVerify(_root.FullName, manifest with { ContentSha256 = "wrong" }),
            Throws.TypeOf<InvalidDataException>().With.Message.Contains("package identity mismatch"));
    }

    [Test]
    public void EmptyWorldMatchesV1CanonicalDigest()
    {
        var package = WorldPackage3D.Load("Worlds/fixture.json", _ => """{"version":1,"spawns":[[0,0,1]]}"""u8.ToArray());
        Assert.That(package.Manifest.ContentSha256, Is.EqualTo("3291131FB518EDE3BB6B3796D596F169E7651AAB5FA1418BDFBDF4D98223AA75"));
    }

    [TestCase("../../../../outside.png")]
    [TestCase("%2Frooted.png")]
    [TestCase("file:///rooted.png")]
    public void ExternalModelsStayInsideThePackage(string uri)
    {
        Assert.That(() => WorldResourceIdentity3D.ResolveModelUri(Model, uri), Throws.ArgumentException);
    }

    private void WriteWorld(string path, string model)
    {
        var json = $$"""
            {"version":1,"name":"{{path}}","spawns":[[0,0,1]],"objects":[
                {"id":"first","model":"{{model}}"},{"id":"second","model":"{{model}}"}]}
            """;
        Write(path, Encoding.UTF8.GetBytes(json));
    }

    private void Write(string path, byte[] bytes)
    {
        var file = Path.Combine(_root.FullName, path);
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllBytes(file, bytes);
    }

    private byte[] Read(string path) => File.ReadAllBytes(Path.Combine(_root.FullName, path));
}
