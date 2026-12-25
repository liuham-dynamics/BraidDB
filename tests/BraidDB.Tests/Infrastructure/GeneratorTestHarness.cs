using System.Reflection;
using System.Threading;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace BraidDB.Tests.Infrastructure;

public sealed record GeneratorRunResult(Compilation OutputCompilation, IReadOnlyList<string> GeneratedSources, IReadOnlyList<Diagnostic> GeneratorDiagnostics);

/// <summary>Roslyn generator test harness: compiles source with a generator and can emit the result to a dynamic assembly.</summary>
public static class GeneratorTestHarness
{
    private static readonly Lazy<PortableExecutableReference[]> References = new(CreateReferences);
    private static int _assemblyCounter;

    public static GeneratorRunResult RunIncremental(IIncrementalGenerator generator, string source)
    {
        ArgumentNullException.ThrowIfNull(generator);
        ArgumentNullException.ThrowIfNull(source);

        var syntaxTree = CSharpSyntaxTree.ParseText(
            source,
            new CSharpParseOptions(LanguageVersion.Latest));

        var compilation = CSharpCompilation.Create(
            assemblyName: "BraidDB.GeneratorHarness.Tests." + Interlocked.Increment(ref _assemblyCounter),
            syntaxTrees: [syntaxTree],
            references: References.Value,
            options: new CSharpCompilationOptions(
                OutputKind.DynamicallyLinkedLibrary,
                nullableContextOptions: NullableContextOptions.Enable));

        GeneratorDriver driver = CSharpGeneratorDriver.Create(
            generators: [generator.AsSourceGenerator()],
            parseOptions: (CSharpParseOptions)syntaxTree.Options);
        driver = driver.RunGeneratorsAndUpdateCompilation(compilation, out var outputCompilation, out var diagnostics);
        var generatedSources = outputCompilation.SyntaxTrees
            .Skip(1)
            .Select(tree => tree.ToString())
            .ToArray();

        return new GeneratorRunResult(outputCompilation, generatedSources, diagnostics.ToArray());
    }

    public static Assembly EmitAssembly(Compilation compilation)
    {
        ArgumentNullException.ThrowIfNull(compilation);
        using var stream = new MemoryStream();
        var result = compilation.Emit(stream);
        if (!result.Success)
        {
            var errors = result.Diagnostics
                .Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error)
                .Select(diagnostic => diagnostic.ToString());
            throw new InvalidOperationException("Generated compilation failed:\n" + string.Join("\n", errors));
        }

        return Assembly.Load(stream.ToArray());
    }

    private static PortableExecutableReference[] CreateReferences()
    {
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES") is string trusted && trusted.Length > 0)
        {
            foreach (var path in trusted.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
                paths.Add(path);
        }

        paths.Add(typeof(object).Assembly.Location);
        paths.Add(typeof(Enumerable).Assembly.Location);
        paths.Add(typeof(GraphModel).Assembly.Location);
        return paths
            .Where(File.Exists)
            .Select(path => MetadataReference.CreateFromFile(path))
            .ToArray();
    }
}
