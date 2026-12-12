using Microsoft.CodeAnalysis;
using NUnit.Framework;

namespace Robust.Generators.UnitTesting;

[TestFixture]
public sealed class DataClassTests : AnalyzerTest
{
    [Test]
    public void SpatialFieldsAndTagsSurviveGeneration()
    {
        var (compilation, result) = Generate("""
            using System.Numerics;
            using Robust.Shared.Serialization.Manager.Attributes;

            namespace Test;

            [DataDefinition]
            public sealed partial class Pose
            {
                [DataField("pos")] public Vector3 Position;
                [DataField("rot")] public Quaternion Rotation;
                [DataField("scale")] public Vector3 Scale;
                public int Transient;
            }
            """);

        Assert.That(result.GeneratedTrees, Has.Length.EqualTo(1));
        var generated = result.GeneratedTrees[0].ToString();
        var type = compilation.GetTypeByMetadataName("Test.Pose");
        Assert.That(type, Is.Not.Null);
        foreach (var (member, tag) in new[] { ("Position", "pos"), ("Rotation", "rot"), ("Scale", "scale") })
        {
            var field = type!.GetMembers(member).OfType<IFieldSymbol>().Single();
            var data = field.GetAttributes().Single(a => a.AttributeClass?.Name == "DataFieldAttribute");
            Assert.That(data.ConstructorArguments[0].Value, Is.EqualTo(tag));
            Assert.That(generated, Does.Contain(member));
        }
        Assert.That(generated, Does.Not.Contain("Transient"));
    }

    [Test]
    public void UnmarkedTypeDoesNotGenerateSerializationCode()
    {
        var (_, result) = Generate("namespace Test; public sealed partial class Plain { public int X; }");
        Assert.That(result.GeneratedTrees, Is.Empty);
    }
}
