using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using NUnit.Framework;
using Robust.Shared.Serialization.Manager.Attributes;

namespace Robust.Generators.UnitTesting;

public abstract class AnalyzerTest
{
    private static readonly MetadataReference[] References =
        ((string) AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!)
        .Split(Path.PathSeparator)
        .Append(typeof(DataFieldAttribute).Assembly.Location)
        .Distinct()
        .Select(static path => MetadataReference.CreateFromFile(path))
        .ToArray();

    protected static (Compilation Compilation, GeneratorDriverRunResult Result) Generate(string source)
    {
        var syntax = CSharpSyntaxTree.ParseText(source);
        var input = CSharpCompilation.Create("GeneratorFixture", [syntax], References,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        GeneratorDriver driver = CSharpGeneratorDriver.Create(
            new Robust.Serialization.Generator.Generator().AsSourceGenerator());
        driver = driver.RunGeneratorsAndUpdateCompilation(input, out var output, out var diagnostics);
        Assert.That(diagnostics, Is.Empty);
        var errors = output.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error);
        Assert.That(errors, Is.Empty);
        return (output, driver.GetRunResult());
    }
}
