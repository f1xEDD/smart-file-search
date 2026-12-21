using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Runtime.Loader;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using AwesomeAssertions;
using Xunit;

namespace SmartFileSearch.UnitTests;

[Trait("AC", "AC-12")]
[Trait("AC", "AC-13'")]
public sealed partial class DependencyPolicyTests(ITestOutputHelper output)
{
    [Fact]
    public void CheckPackages_CentralVersions_AreAllowlistedAndUsePermittedIds()
    {
        string root = FindRepositoryRoot();
        var allowedIds = File.ReadLines(Path.Combine(root, "config", "allowed-packages.txt"))
            .Select(line => line.Trim())
            .Where(line => line.Length > 0)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var declaredIds = XDocument.Load(Path.Combine(root, "Directory.Packages.props"))
            .Descendants("PackageVersion")
            .Select(entry => (string?)entry.Attribute("Include") ?? string.Empty)
            .ToArray();
        declaredIds.Should().NotBeEmpty();
        declaredIds.Except(allowedIds, StringComparer.OrdinalIgnoreCase).Should().BeEmpty();
        declaredIds.Where(id => ForbiddenPackageId().IsMatch(id)).Should().BeEmpty();
    }

    [Fact]
    public void CheckResolvedPackages_AllProductProjects_UseOnlyPinnedOfflinePackages()
    {
        string root = FindRepositoryRoot();
        var allowed = File.ReadAllLines(Path.Combine(root, "tests", "SmartFileSearch.UnitTests",
            "AllowedProductDependencies.txt")).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (string project in SourceProjects(root))
        {
            string assets = Path.Combine(root, Path.GetDirectoryName(project)!, "obj", "project.assets.json");
            using var json = JsonDocument.Parse(File.ReadAllText(assets));
            var packages = json.RootElement.GetProperty("libraries").EnumerateObject()
                .Where(entry => entry.Value.GetProperty("type").GetString() == "package")
                .Select(entry => entry.Name).ToArray();
            packages.Except(allowed, StringComparer.OrdinalIgnoreCase).Should().BeEmpty("{0} must use approved versions", project);
            packages.Where(package => ForbiddenPackageId().IsMatch(package.Split('/')[0])).Should().BeEmpty();
        }

        var answerProject = XDocument.Load(Path.Combine(root, "src", "SmartFileSearch.Answers", "SmartFileSearch.Answers.csproj"));
        answerProject.Descendants("PackageReference").Select(entry => (string?)entry.Attribute("Include"))
            .Should().BeEquivalentTo(["LLamaSharp", "LLamaSharp.Backend.Cpu", "LLamaSharp.Backend.Vulkan"]);
        answerProject.Descendants("ProjectReference")
            .Select(entry => Path.GetFileNameWithoutExtension((string?)entry.Attribute("Include")))
            .Should().Equal("SmartFileSearch.Core");
    }

    [Fact]
    public void CheckDesktopDependencies_DesktopProject_UsesOnlyApplicationAndCore()
    {
        string desktop = Path.Combine(FindRepositoryRoot(), "src", "SmartFileSearch.Desktop");
        var project = XDocument.Load(Path.Combine(desktop, "SmartFileSearch.Desktop.csproj"));
        project.Descendants("ProjectReference")
            .Select(reference => Path.GetFileNameWithoutExtension((string?)reference.Attribute("Include")))
            .Should().Equal("SmartFileSearch.Application");

        var assembly = AssemblyLoadContext.Default.LoadFromAssemblyPath(
            Path.Combine(AppContext.BaseDirectory, "SmartFileSearch.Desktop.dll"));
        assembly.GetReferencedAssemblies().Select(reference => reference.Name!)
            .Where(name => name.StartsWith("SmartFileSearch.", StringComparison.Ordinal))
            .Should().OnlyContain(name => name == "SmartFileSearch.Application" || name == "SmartFileSearch.Core");

        foreach (string source in Directory.EnumerateFiles(desktop, "*", SearchOption.AllDirectories)
                     .Where(path => Path.GetExtension(path) is ".cs" or ".axaml")
                     .Where(path => !Path.GetRelativePath(desktop, path).Split(Path.DirectorySeparatorChar)
                         .Any(part => part is "obj" or "bin")))
        {
            File.ReadAllText(source).Should().NotMatchRegex(ForbiddenDesktopNamespaces(),
                "{0} must use public application services and Core contracts", Path.GetRelativePath(desktop, source));
        }
    }

    [Fact]
    public void CheckAssemblyReferences_BuiltSourceProjects_HaveNoNetworkReferences()
    {
        string root = FindRepositoryRoot();
        var sourceProjects = SourceProjects(root);
        var forbiddenAssemblies = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "System.Net.Http",
            "System.Net.Sockets",
            "System.Net.WebClient",
        };

        sourceProjects.Should().NotBeEmpty();
        foreach (string project in sourceProjects)
        {
            const string setup = "src/SmartFileSearch.ModelSetup/SmartFileSearch.ModelSetup.csproj";
            var definition = XDocument.Load(Path.Combine(root, project));
            var references = definition.Descendants("ProjectReference");
            if (project == setup)
            {
                references.Should().BeEmpty();
                continue; // ADR §113 — only the standalone installer may use HTTP.
            }
            references.Select(r => Path.GetFileName((string?)r.Attribute("Include")))
                .Should().NotContain("SmartFileSearch.ModelSetup.csproj");
            string assemblyName = definition
                .Descendants("AssemblyName")
                .SingleOrDefault()?.Value ?? Path.GetFileNameWithoutExtension(project);
            string assemblyPath = Path.Combine(AppContext.BaseDirectory, assemblyName + ".dll");
            File.Exists(assemblyPath).Should().BeTrue("a source project reference must copy {0} into the test output", assemblyName);

            Assembly assembly = AssemblyLoadContext.Default.LoadFromAssemblyPath(assemblyPath);
            assembly.GetReferencedAssemblies()
                .Select(reference => reference.Name!)
                .Where(forbiddenAssemblies.Contains)
                .Should().BeEmpty("{0} must run offline", assemblyName);

            FindNetworkAndTelemetryTypes(assemblyPath)
                .Should().BeEmpty("{0} must not use network or telemetry APIs", assemblyName);
        }
    }

    [Theory]
    [InlineData("LLamaSharp")]
    [InlineData("Microsoft.Extensions.AI.Abstractions")]
    public void ScanDependencies_AnswerAssemblies_ReportsNetworkAndTelemetryReferences(string assemblyName)
    {
        string path = Path.Combine(AppContext.BaseDirectory, assemblyName + ".dll");
        var matches = FindNetworkAndTelemetryTypes(path);
        output.WriteLine("{0}: {1}", assemblyName, matches.Length == 0 ? "no matching references" :
            string.Join(", ", matches.Select(type => $"{type.Namespace}.{type.Name}")));
    }

    [Theory]
    [InlineData(typeof(SmartFileSearch.Core.Search.IDocumentIndexWriter),
        typeof(SmartFileSearch.Search.Indexing.LuceneDocumentIndex), "BuildAsync")]
    [InlineData(typeof(SmartFileSearch.Core.Documents.IDocumentFormatDetector),
        typeof(SmartFileSearch.DocumentProcessing.FormatDetection.DocumentFormatDetector), "Detect")]
    public void GetInterfaceMap_ProductionImplementations_OverrideResolvedPathDefault(Type contract, Type implementation, string name)
    {
        var map = implementation.GetInterfaceMap(contract);
        var method = Assert.Single(map.InterfaceMethods, method => method.Name == name && !method.IsPublic);
        Assert.Equal(implementation, map.TargetMethods[Array.IndexOf(map.InterfaceMethods, method)].DeclaringType);
    }

    private static (string Namespace, string Name)[] FindNetworkAndTelemetryTypes(string assemblyPath)
    {
        using var stream = File.OpenRead(assemblyPath);
        using var pe = new PEReader(stream);
        var metadata = pe.GetMetadataReader();
        return metadata.TypeReferences.Select(metadata.GetTypeReference)
            .Select(reference => (Namespace: metadata.GetString(reference.Namespace), Name: metadata.GetString(reference.Name)))
            .Where(type =>
                (type.Namespace.StartsWith("System.Net.", StringComparison.Ordinal) || type.Namespace == "System.Net") &&
                type != ("System.Net", "WebUtility") ||
                type.Namespace is "System.Diagnostics.Metrics" or "System.Diagnostics.Tracing" ||
                type.Namespace == "System.Diagnostics" && type.Name is "ActivitySource" or "Activity" or "DiagnosticListener")
            .Distinct().Order().ToArray();
    }

    private static string[] SourceProjects(string root) => XDocument.Load(Path.Combine(root, "SmartFileSearch.slnx"))
        .Descendants("Project")
        .Select(project => (string?)project.Attribute("Path") ?? string.Empty)
        .Where(path => path.StartsWith("src/", StringComparison.Ordinal))
        .ToArray();

    private static string FindRepositoryRoot()
    {
        for (DirectoryInfo? directory = new(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            if (File.Exists(Path.Combine(directory.FullName, "SmartFileSearch.slnx")))
            {
                return directory.FullName;
            }
        }

        throw new DirectoryNotFoundException("Could not locate SmartFileSearch.slnx above the test output.");
    }

    // Match ML at the start of a package ID segment so OpenXml still passes.
    [GeneratedRegex(@"FluentAssertions|(?:^|[._-])ML|Onnx|Torch|TensorFlow|OpenAI|Ollama|Anthropic|Azure\.AI|SemanticKernel|LangChain|Telemetry|ApplicationInsights|Sentry|Http|Polly|Grpc|^Microsoft\.Extensions\.AI(?!\.Abstractions$)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ForbiddenPackageId();

    [GeneratedRegex(@"\bSmartFileSearch\.(Search|DocumentProcessing|Infrastructure|Answers)\b",
        RegexOptions.CultureInvariant)]
    private static partial Regex ForbiddenDesktopNamespaces();
}
