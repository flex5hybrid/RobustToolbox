using System.Collections.Frozen;
using System.Collections.Generic;
using NUnit.Framework;
using Robust.Shared.Maths;
using Robust.Shared.Serialization.Manager;
using Robust.Shared.Serialization.Manager.Attributes;
using Robust.Shared.SimulationEnhanced;

namespace Robust.UnitTesting.Shared.Serialization.SerializationTests;

/// <summary>sim.direct_copy_delegates: copies are the same with and without it.</summary>
[TestFixture(false)]
[TestFixture(true)]
[NonParallelizable]
internal sealed partial class DirectCopyDelegatesTest(bool direct) : OurSerializationTest
{
    private bool _previous;

    [SetUp]
    public void SetOption()
    {
        _previous = SimOptions.DirectCopyDelegates;
        SimOptions.DirectCopyDelegates = direct;
    }

    [TearDown]
    public void ResetOption()
    {
        SimOptions.DirectCopyDelegates = _previous;
    }

    private static Outer Source()
    {
        var plain = new Plain { Value = 5 };
        return new Outer
        {
            Number = 7,
            Maybe = 3,
            Color = Color.Red,
            Inner = new DerivedA { Name = "a", Values = [1, 2, 3] },
            Abstract = new DerivedB { Name = "b", Struct = new Value { X = 1, List = [9] } },
            Interface = new DerivedA { Name = "c", Values = [4] },
            Mixed = [new DerivedA { Name = "d" }, new DerivedB { Name = "e" }],
            Map = new Dictionary<string, DerivedA> { ["k"] = new() { Name = "f", Values = [5] } },
            Frozen = new Dictionary<string, int> { ["x"] = 1 }.ToFrozenDictionary(),
            FrozenSet = new HashSet<string> { "y" }.ToFrozenSet(),
            Plain = plain,
        };
    }

    private static void AssertCopy(Outer source, Outer result)
    {
        Assert.That(result, Is.Not.SameAs(source));
        Assert.That(result.Number, Is.EqualTo(7));
        Assert.That(result.Maybe, Is.EqualTo(3));
        Assert.That(result.Color, Is.EqualTo(Color.Red));
        Assert.That(result.Inner, Is.Not.SameAs(source.Inner));
        Assert.That(result.Inner!.Values, Is.EqualTo(new[] { 1, 2, 3 }));
        Assert.That(result.Inner.Values, Is.Not.SameAs(source.Inner!.Values));
        Assert.That(result.Abstract, Is.TypeOf<DerivedB>());
        Assert.That(result.Abstract, Is.Not.SameAs(source.Abstract));
        Assert.That(((DerivedB) result.Abstract!).Struct.List, Is.EqualTo(new[] { 9 }));
        Assert.That(result.Interface, Is.TypeOf<DerivedA>());
        Assert.That(result.Interface, Is.Not.SameAs(source.Interface));
        Assert.That(result.Mixed[0], Is.TypeOf<DerivedA>());
        Assert.That(result.Mixed[1], Is.TypeOf<DerivedB>());
        Assert.That(result.Mixed[1].Name, Is.EqualTo("e"));
        Assert.That(result.Map["k"].Values, Is.EqualTo(new[] { 5 }));
        Assert.That(result.Map["k"], Is.Not.SameAs(source.Map["k"]));
        Assert.That(result.Frozen["x"], Is.EqualTo(1));
        Assert.That(result.FrozenSet.Contains("y"));
        Assert.That(result.Plain, Is.SameAs(source.Plain));
        Assert.That(result.Nothing, Is.Null);
    }

    [Test]
    public void CreateCopy()
    {
        var source = Source();
        AssertCopy(source, Serialization.CreateCopy(source, notNullableOverride: true));
    }

    [Test]
    public void CopyToExisting()
    {
        var source = Source();
        // Targets of other runtime types than the source's, and non-null where the source is null.
        var target = new Outer
        {
            Abstract = new DerivedB { Name = "old" },
            Interface = new DerivedA { Name = "old", Values = [8] },
            Nothing = new DerivedA(),
        };
        Serialization.CopyTo(source, ref target, notNullableOverride: true);
        AssertCopy(source, target!);
    }

    [Test]
    public void CopyThroughBaseAndInterface()
    {
        Base source = new DerivedB { Name = "s", Struct = new Value { X = 2 } };
        Base target = new DerivedB { Name = "t" };
        var before = target;
        Serialization.CopyTo(source, ref target, notNullableOverride: true);
        Assert.That(target, Is.SameAs(before));
        Assert.That(target!.Name, Is.EqualTo("s"));
        Assert.That(((DerivedB) target).Struct.X, Is.EqualTo(2));

        INamed iSource = new DerivedA { Name = "i", Values = [1] };
        INamed iTarget = new DerivedA();
        Serialization.CopyTo(iSource, ref iTarget, notNullableOverride: true);
        Assert.That(((DerivedA) iTarget!).Values, Is.EqualTo(new[] { 1 }));
    }

    public interface INamed;

    public sealed class Plain
    {
        public int Value;
    }

    [DataDefinition]
    public sealed partial class Outer
    {
        [DataField] public int Number;
        [DataField] public int? Maybe;
        [DataField] public Color Color;
        [DataField] public DerivedA? Inner;
        [DataField] public Base? Abstract;
        [DataField] public INamed? Interface;
        [DataField] public List<Base> Mixed = new();
        [DataField] public Dictionary<string, DerivedA> Map = new();
        [DataField] public FrozenDictionary<string, int> Frozen = FrozenDictionary<string, int>.Empty;
        [DataField] public FrozenSet<string> FrozenSet = FrozenSet<string>.Empty;
        [DataField] public Plain? Plain;
        [DataField] public DerivedA? Nothing;
    }

    [ImplicitDataDefinitionForInheritors]
    public abstract partial class Base : INamed
    {
        [DataField] public string Name = "";
    }

    public sealed partial class DerivedA : Base
    {
        [DataField] public List<int> Values = new();
    }

    public sealed partial class DerivedB : Base
    {
        [DataField] public Value Struct;
    }

    [DataDefinition]
    public partial struct Value
    {
        [DataField] public int X;
        [DataField] public List<int>? List;
    }
}
