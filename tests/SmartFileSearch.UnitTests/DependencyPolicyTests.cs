using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Runtime.Loader;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using AwesomeAssertions;
using Xunit;

namespace SmartFileSearch.UnitTests;

[Trait("AC", "AC-12")]
[Trait("AC", "AC-13")]
public sealed partial class DependencyPolicyTests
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
        var sourceProjects = XDocument.Load(Path.Combine(root, "SmartFileSearch.slnx"))
            .Descendants("Project")
            .Select(project => (string?)project.Attribute("Path") ?? string.Empty)
            .Where(path => path.StartsWith("src/", StringComparison.Ordinal))
            .ToArray();
        var forbiddenAssemblies = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "System.Net.Http",
            "System.Net.Sockets",
            "System.Net.WebClient",
        };

        sourceProjects.Should().NotBeEmpty();
        foreach (string project in sourceProjects)
        {
            string assemblyName = XDocument.Load(Path.Combine(root, project))
                .Descendants("AssemblyName")
                .SingleOrDefault()?.Value ?? Path.GetFileNameWithoutExtension(project);
            string assemblyPath = Path.Combine(AppContext.BaseDirectory, assemblyName + ".dll");
            File.Exists(assemblyPath).Should().BeTrue("a source project reference must copy {0} into the test output", assemblyName);

            Assembly assembly = AssemblyLoadContext.Default.LoadFromAssemblyPath(assemblyPath);
            assembly.GetReferencedAssemblies()
                .Select(reference => reference.Name!)
                .Where(forbiddenAssemblies.Contains)
                .Should().BeEmpty("{0} must run offline", assemblyName);

            using var stream = File.OpenRead(assemblyPath);
            using var pe = new PEReader(stream);
            var metadata = pe.GetMetadataReader();
            metadata.TypeReferences.Select(metadata.GetTypeReference)
                .Select(reference => (Namespace: metadata.GetString(reference.Namespace), Name: metadata.GetString(reference.Name)))
                .Where(type =>
                    (type.Namespace.StartsWith("System.Net.", StringComparison.Ordinal) || type.Namespace == "System.Net") &&
                    type != ("System.Net", "WebUtility") ||
                    type.Namespace is "System.Diagnostics.Metrics" or "System.Diagnostics.Tracing" ||
                    type.Namespace == "System.Diagnostics" && type.Name is "ActivitySource" or "Activity" or "DiagnosticListener")
                .Should().BeEmpty("{0} must not use network or telemetry APIs", assemblyName);
        }
    }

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
    [GeneratedRegex(@"FluentAssertions|(?:^|[._-])ML|Onnx|Torch|TensorFlow|OpenAI|Anthropic|Azure\.AI|SemanticKernel|LangChain|Telemetry|ApplicationInsights|Sentry|Microsoft\.Extensions\.Http",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ForbiddenPackageId();

    [GeneratedRegex(@"\bSmartFileSearch\.(Search|DocumentProcessing|Infrastructure)\b",
        RegexOptions.CultureInvariant)]
    private static partial Regex ForbiddenDesktopNamespaces();
}
