using System;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using NUnit.Framework;
using Robust.Client.GameObjects;
using Robust.Shared.GameObjects;

namespace Robust.Client.Tests.SimulationEnhanced;

/// <summary>
/// RuCM Simulation Enhanced: a <c>params ReadOnlySpan&lt;T&gt;</c>/<c>params Span&lt;T&gt;</c> member that content can
/// see changes overload resolution in content assemblies. Roslyn then emits <c>InlineArray</c> helpers
/// (<c>&lt;PrivateImplementationDetails&gt;.InlineArrayAsReadOnlySpan</c>) into Content.Shared, which the client sandbox
/// type checker (ILVerify) rejects, so the real client fails to load content. Such overloads must stay engine-internal.
/// </summary>
[TestFixture]
internal sealed class SandboxApiSurfaceTest
{
    [Test]
    [TestCase(typeof(EntityManager))]        // Robust.Shared
    [TestCase(typeof(ClientEntityManager))]  // Robust.Client
    public void NoContentVisibleParamsSpanMembers(Type marker)
    {
        const BindingFlags flags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance |
                                   BindingFlags.Static | BindingFlags.DeclaredOnly;

        var offenders = marker.Assembly.GetTypes()
            .Where(t => IsContentVisible(t))
            .SelectMany(t => t.GetMethods(flags).Cast<MethodBase>().Concat(t.GetConstructors(flags)))
            .Where(m => m.IsPublic || m.IsFamily || m.IsFamilyOrAssembly)
            .Where(m => m.GetParameters().Any(p =>
                p.IsDefined(typeof(ParamCollectionAttribute)) &&
                p.ParameterType.IsGenericType &&
                (p.ParameterType.GetGenericTypeDefinition() == typeof(ReadOnlySpan<>) ||
                 p.ParameterType.GetGenericTypeDefinition() == typeof(Span<>))))
            .Select(m => $"{m.DeclaringType}.{m.Name}")
            .ToList();

        Assert.That(offenders, Is.Empty,
            "params span members visible to content break the client sandbox type check of content assemblies");
    }

    private static bool IsContentVisible(Type t)
    {
        for (var cur = t; cur != null; cur = cur.DeclaringType)
        {
            if (!(cur.IsPublic || cur.IsNestedPublic || cur.IsNestedFamily || cur.IsNestedFamORAssem))
                return false;
        }

        return true;
    }
}
