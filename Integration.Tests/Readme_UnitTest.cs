using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Xunit;

namespace FastCSharp.Integration.Tests;

/// <summary>
/// Compiles the examples of the READMEs with the packages of this version. They don't need a broker.
/// The C# blocks of the section about how to start are the files of one application, so they must be complete.
/// The blocks of the other sections are only fragments: their syntax is checked, but not the types they use.
/// </summary>
public class Readme_UnitTest
{
    // What a web project, or a worker, has by default.
    private const string ImplicitUsings = """
        global using System;
        global using System.Collections.Generic;
        global using System.IO;
        global using System.Linq;
        global using System.Net.Http;
        global using System.Threading;
        global using System.Threading.Tasks;
        global using Microsoft.AspNetCore.Builder;
        global using Microsoft.AspNetCore.Http;
        global using Microsoft.Extensions.Configuration;
        global using Microsoft.Extensions.DependencyInjection;
        global using Microsoft.Extensions.Hosting;
        global using Microsoft.Extensions.Logging;
        """;

    private static readonly string root = FindRoot();

    // Everything that this project references, including ASP.NET Core and all the packages of FastCSharp.
    private static readonly List<PortableExecutableReference> references = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!)
        .Split(Path.PathSeparator).Select(path => MetadataReference.CreateFromFile(path)).ToList();

    private static string FindRoot()
    {
        var folder = new DirectoryInfo(AppContext.BaseDirectory);
        while (!File.Exists(Path.Combine(folder.FullName, "CHANGELOG.md"))) folder = folder.Parent!;
        return folder.FullName;
    }

    // Finds the packages by their projects, so that a new one can't be forgotten.
    public static TheoryData<string> Readmes() => new(Directory.GetDirectories(root, "*.sln")
        .Select(solution => $"{Path.GetFileName(solution)}/{Path.GetFileNameWithoutExtension(solution)}/README.md")
        .Append("README.md"));

    private static List<SyntaxTree> Parse(string markdown) => Regex
        .Matches(markdown, @"^```csharp[ \t]*\n(.*?)^```", RegexOptions.Singleline | RegexOptions.Multiline, TimeSpan.FromSeconds(5))
        .Select(block => CSharpSyntaxTree.ParseText(block.Groups[1].Value))
        .ToList();

    private static string Read(string readme) => File.ReadAllText(Path.Combine(root, readme)).ReplaceLineEndings("\n");

    private static void AssertNoErrors(string readme, IEnumerable<Diagnostic> diagnostics) =>
        Assert.True(!diagnostics.Any(d => d.Severity == DiagnosticSeverity.Error), $"{readme}:\n{string.Join("\n", diagnostics
            .Where(d => d.Severity == DiagnosticSeverity.Error)
            .Select(d => $"{d.GetMessage()} In: {d.Location.SourceTree?.GetText().Lines[d.Location.GetLineSpan().StartLinePosition.Line]}"))}");

    [Theory]
    [MemberData(nameof(Readmes))]
    public void TheFirstExampleCompiles(string readme)
    {
        var start = Regex.Match(Read(readme), @"^## (Usage|Quick start)\n(.*?)(?=^##+ |\z)", RegexOptions.Singleline | RegexOptions.Multiline, TimeSpan.FromSeconds(5));
        var files = Parse(start.Groups[2].Value);
        Assert.NotEmpty(files);

        var isProgram = files.Any(file => file.GetRoot().ChildNodes().OfType<GlobalStatementSyntax>().Any());
        var compilation = CSharpCompilation.Create("Example", files.Prepend(CSharpSyntaxTree.ParseText(ImplicitUsings)), references,
            new(isProgram ? OutputKind.ConsoleApplication : OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable));
        AssertNoErrors(readme, compilation.GetDiagnostics());
    }

    [Theory]
    [MemberData(nameof(Readmes))]
    public void TheOtherExamplesHaveValidSyntax(string readme)
    {
        // The ellipsis tells the reader that something was left out.
        var text = Regex.Replace(Read(readme), @"^\.\.\.$|(?<={ )\.\.\.(?= })", "", RegexOptions.Multiline, TimeSpan.FromSeconds(5));
        // CS8803: a fragment may have a type followed by the code that registers it, which are in different files.
        Assert.All(Parse(text), file => AssertNoErrors(readme, file.GetDiagnostics().Where(d => d.Id != "CS8803")));
    }
}
