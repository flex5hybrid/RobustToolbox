using NUnit.Framework;

namespace Robust.Client.Tests;

public sealed class RuntimeAssemblyTest
{
    [TestCase("Robust.Client")]
    [TestCase(null)]
    public void AllowsEngineAssemblies(string? name)
    {
        Assert.DoesNotThrow(() => GameController.ValidateRuntimeAssembly(name));
    }

    [Test]
    public void RejectedAssemblyProducesDiagnostic()
    {
        var exception = Assert.Throws<NotSupportedException>(() => GameController.ValidateRuntimeAssembly("0Harmony"));
        Assert.That(exception!.Message, Does.Contain("0Harmony"));
    }
}
