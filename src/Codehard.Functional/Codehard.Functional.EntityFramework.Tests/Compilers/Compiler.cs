using System.Reflection;
using LanguageExt;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.EntityFrameworkCore;

namespace Codehard.Functional.EntityFramework.Tests.Compilers;

internal sealed class Compiler<TCodeGenerator>
    where TCodeGenerator : IIncrementalGenerator, new()
{
    public static CompilationResult Compile(params string[] sources)
    {
        var baseCompilation = CreateCompilation(sources);
        var (outputCompilation, compilationDiagnostics, generationDiagnostics) = RunGenerator(baseCompilation);

        using var ms = new MemoryStream();
        Assembly? assembly = null;

        try
        {
            outputCompilation.Emit(ms);
            assembly = Assembly.Load(ms.ToArray());
        }
        catch
        {
            // Do nothing since we want to inspect the diagnostics when compilation fails.
        }

        return new(
            Assembly: assembly,
            CompilationDiagnostics: compilationDiagnostics,
            GenerationDiagnostics: generationDiagnostics
        );
    }

    private static GenerationResult RunGenerator(Compilation compilation)
    {
        var codeGenerator = new TCodeGenerator();

        CSharpGeneratorDriver
            .Create(codeGenerator)
            .RunGeneratorsAndUpdateCompilation(
                compilation,
                out var outputCompilation,
                out var generationDiagnostics
            );

        return new(
            Compilation: outputCompilation,
            CompilationDiagnostics: outputCompilation.GetDiagnostics(),
            GenerationDiagnostics: generationDiagnostics
        );
    }

    private static Compilation CreateCompilation(params string[] sources)
    {
        return
            CSharpCompilation.Create(
                "compilation",
                sources.Select(static source => CSharpSyntaxTree.ParseText(source)),
                new[]
                {
                    MetadataReference.CreateFromFile(typeof(object).GetTypeInfo().Assembly.Location),
                    MetadataReference.CreateFromFile(typeof(Eff<>).GetTypeInfo().Assembly.Location),
                    MetadataReference.CreateFromFile(typeof(DbContext).GetTypeInfo().Assembly.Location),
                    MetadataReference.CreateFromFile(Assembly.Load("netstandard").Location),
                    MetadataReference.CreateFromFile(Assembly.Load("System.Runtime").Location),
                },
                new CSharpCompilationOptions(OutputKind.ConsoleApplication)
            );
    }
        
}
