using System.Numerics;
using System.Text;
using NUnit.Framework;
using Robust.Client3D.Assets;
using Robust.Client3D.Graphics;

namespace Robust.Client3D.Tests;

[TestFixture]
public sealed class GltfMaterialLoader3DTests
{
    [TestCase(true)]
    [TestCase(false)]
    public void WorldModelReadsEveryPrimitiveWithItsMaterial(bool binary)
    {
        var image = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAQAAAAECAYAAACp8Z5+AAAAJElEQVR4nGN82KT8P/qIPsNSm4sM0Uf0GZiQOUttLjIwElQBAIv9Ga2uq/9wAAAAAElFTkSuQmCC");
        var buffer = new byte[36 + image.Length];
        image.CopyTo(buffer, 36);
        var uri = binary ? "" : ", \"uri\": \"model.bin\"";
        var json = $$$$"""
            {
              "buffers":[{"byteLength":{{{{buffer.Length}}}}{{{{uri}}}}}],
              "bufferViews":[{"buffer":0,"byteLength":36},{"buffer":0,"byteOffset":36,"byteLength":{{{{image.Length}}}}}],
              "accessors":[{"bufferView":0,"componentType":5126,"count":3,"type":"VEC3"}],
              "meshes":[{"primitives":[{"attributes":{"POSITION":0},"material":1},
                {"attributes":{"POSITION":0},"material":0},{"attributes":{"POSITION":0},"material":1}]}],
              "materials":[{"pbrMetallicRoughness":{"baseColorFactor":[1,0,0,1]}},
                {"pbrMetallicRoughness":{"baseColorFactor":[0,1,0,1],"baseColorTexture":{"index":0}}}],
              "textures":[{"source":0}],"images":[{"bufferView":1,"mimeType":"image/png"}]
            }
            """;
        var path = binary ? "Models/test.glb" : "Models/test.gltf";
        var reads = 0;
        var file = binary ? GlbStaticMeshLoader3DTests.BuildGlb(json, buffer) : Encoding.UTF8.GetBytes(json);
        var parts = WorldSceneRenderer3D.LoadMesh(path, key =>
        {
            if (key == path)
                return file;
            Assert.That(key, Is.EqualTo("Models/model.bin"));
            reads++;
            return buffer;
        });
        Assert.That(reads, Is.EqualTo(binary ? 0 : 1));
        Assert.That(parts, Has.Length.EqualTo(3));
        Assert.That(parts[0].Mesh.Indices.Length, Is.EqualTo(3));
        Assert.That(parts[0].Material.BaseColorTexture!.Width, Is.EqualTo(4));
        Assert.That(parts[1].Material.BaseColorFactor, Is.EqualTo(new Vector4(1, 0, 0, 1)));
        Assert.That(parts[1].Material.BaseColorTexture, Is.Null);
        Assert.That(parts[2].Material, Is.SameAs(parts[0].Material));
    }

    [Test]
    public void LoadsBaseColorFactorAndDataUriTexture()
    {
        const string json = """
        {
          "meshes": [
            { "primitives": [ { "material": 0 } ] }
          ],
          "materials": [
            {
              "pbrMetallicRoughness": {
                "baseColorFactor": [0.5, 0.75, 1.0, 0.8],
                "baseColorTexture": { "index": 0 }
              }
            }
          ],
          "textures": [ { "source": 0 } ],
          "images": [
            {
              "uri": "data:image/png;base64,iVBORw0KGgoAAAANSUhEUgAAAAQAAAAECAYAAACp8Z5+AAAAJElEQVR4nGN82KT8P/qIPsNSm4sM0Uf0GZiQOUttLjIwElQBAIv9Ga2uq/9wAAAAAElFTkSuQmCC"
            }
          ]
        }
        """;

        var material = GltfMaterialLoader3D.Load(json);

        Assert.That(material.BaseColorFactor.X, Is.EqualTo(0.5f).Within(0.0001f));
        Assert.That(material.BaseColorFactor.Y, Is.EqualTo(0.75f).Within(0.0001f));
        Assert.That(material.BaseColorFactor.Z, Is.EqualTo(1f).Within(0.0001f));
        Assert.That(material.BaseColorFactor.W, Is.EqualTo(0.8f).Within(0.0001f));
        Assert.That(material.BaseColorTexture, Is.Not.Null);
        Assert.That(material.BaseColorTexture!.Width, Is.EqualTo(4));
        Assert.That(material.BaseColorTexture.Height, Is.EqualTo(4));
        Assert.That(material.BaseColorTexture.RgbaPixels, Has.Length.EqualTo(64));
    }

    [Test]
    public void MissingMaterialUsesDefault()
    {
        const string json = """
        {
          "meshes": [
            { "primitives": [ {} ] }
          ]
        }
        """;

        var material = GltfMaterialLoader3D.Load(json);

        Assert.That(material.BaseColorFactor, Is.EqualTo(Vector4.One));
        Assert.That(material.BaseColorTexture, Is.Null);
    }
}
