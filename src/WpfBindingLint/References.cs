using System.Collections.Immutable;
using System.Text;
using System.Text.Json;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace WpfBindingLint;

/// <summary>
/// The WPF types as references. The stubs are one library; in front of it stand empty libraries with the names and keys
/// of the real ones that forward every type to it, so that a package built against PresentationFramework finds its Window there.
/// </summary>
internal static class WpfReferences
{
    private const string MicrosoftKey =
        "0024000004800000940000000602000000240000525341310004000001000100B5FC90E7027F67871E773A8FDE8938C81DD402BA65B9201D60593E96C492651E" +
        "889CC13F1415EBB53FAC1131AE0BD333C5EE6021672D9718EA31A8AEBD0DA0072F25D87DBA6FC90FFD598ED4DA35E44C398C454307E8E33B8426143DAEC9F596" +
        "836F97C8F74750E5975C64E2189F45DEF46B2A2B1247ADC3652BF5C308055DA9";
    private const string EcmaKey = "00000000000000000400000000000000";

    private static readonly (string Name, string Key)[] Libraries =
    [
        ("WindowsBase", MicrosoftKey), ("PresentationCore", MicrosoftKey), ("PresentationFramework", MicrosoftKey),
        ("System.Xaml", EcmaKey), ("System.Windows.Controls.Ribbon", EcmaKey),
    ];

    // Not a property holder like the generated stubs, but needed to read the attribute from a package.
    private const string Attributes = """
        namespace System.Windows.Markup {
            [System.AttributeUsage(System.AttributeTargets.Assembly, AllowMultiple = true)]
            public sealed class XmlnsDefinitionAttribute : System.Attribute { public XmlnsDefinitionAttribute(string xmlNamespace, string clrNamespace) { } }
        }
        """;

    public static readonly Lazy<MetadataReference[]> Framework = new(() =>
        ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator)
            .Where(p => Path.GetFileName(p) is var f && (f.StartsWith("System.") || f is "netstandard.dll" or "mscorlib.dll"))
            .Select(p => (MetadataReference)MetadataReference.CreateFromFile(p)).ToArray());

    public static readonly Lazy<HashSet<string>> FrameworkNames = new(() =>
        Framework.Value.Select(r => Path.GetFileName(r.Display!)).Concat(Libraries.Select(l => l.Name + ".dll")).ToHashSet(StringComparer.OrdinalIgnoreCase));

    public static readonly Lazy<MetadataReference[]> All = new(() =>
    {
        using var stream = typeof(CodeModel).Assembly.GetManifestResourceStream("WpfStubs.txt")!;
        using var reader = new StreamReader(stream);
        var library = new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary);
        var stubs = CSharpCompilation.Create("WpfStubs",
            [CSharpSyntaxTree.ParseText(reader.ReadToEnd()), CSharpSyntaxTree.ParseText(Attributes)], Framework.Value, library);

        var forwards = new StringBuilder();
        void Forward(INamespaceSymbol ns)
        {
            foreach (var type in ns.GetTypeMembers())
                forwards.Append("[assembly:System.Runtime.CompilerServices.TypeForwardedTo(typeof(")
                    .Append(type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat)).Append("))]\n");
            foreach (var child in ns.GetNamespaceMembers()) Forward(child);
        }
        Forward(stubs.Assembly.GlobalNamespace);
        var stubsReference = stubs.ToMetadataReference();
        MetadataReference[] references = [stubsReference, .. Framework.Value];
        var version = CSharpSyntaxTree.ParseText("[assembly:System.Reflection.AssemblyVersion(\"99.0.0.0\")]");
        var tree = CSharpSyntaxTree.ParseText(forwards.ToString());
        return [stubsReference, .. Libraries.Select(l => CSharpCompilation.Create(l.Name, [version, tree], references,
            library.WithPublicSign(true).WithCryptoPublicKey([.. Convert.FromHexString(l.Key)])).ToMetadataReference())];
    });
}

/// <summary>The libraries of the restored NuGet packages. Only read, never loaded or run.</summary>
internal sealed record PackageSet(IReadOnlyList<string> Libraries, bool NotRestored)
{
    public static readonly PackageSet Empty = new([], false);

    /// <param name="files">The files of the scan; packages are looked up for each project among them.</param>
    public static PackageSet Load(string root, IEnumerable<string> files)
    {
        var found = new Dictionary<string, (Version Version, string Path)>(StringComparer.OrdinalIgnoreCase);
        var assets = new List<string>();
        bool notRestored = false;
        foreach (var project in files.Where(f => f.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase)))
        {
            string file = Path.Combine(Path.GetDirectoryName(project)!, "obj", "project.assets.json");
            if (File.Exists(file)) assets.Add(file);
            else if (ArtifactsFile(root, project) is { } artifact) assets.Add(artifact);
            else notRestored |= File.ReadAllText(project).Contains("<PackageReference");
        }

        foreach (var file in assets.Distinct(StringComparer.OrdinalIgnoreCase))
            foreach (var (version, path) in Read(file))
            {
                string name = Path.GetFileName(path);
                if (WpfReferences.FrameworkNames.Value.Contains(name)) continue;
                // Two projects can use different versions, and all code is one compilation here: the newest has the most members.
                if (!found.TryGetValue(name, out var old) || version > old.Version) found[name] = (version, path);
            }
        return new PackageSet(found.Values.Select(f => f.Path).Order(StringComparer.Ordinal).ToList(), notRestored);
    }

    /// <summary>With UseArtifactsOutput, obj is not next to the project but in artifacts/obj/Name at the top.</summary>
    private static string? ArtifactsFile(string root, string project)
    {
        string name = Path.GetFileNameWithoutExtension(project);
        for (var dir = Path.GetDirectoryName(project); dir != null && dir.Length >= root.Length; dir = Path.GetDirectoryName(dir))
            if (Path.Combine(dir, "artifacts", "obj", name, "project.assets.json") is var file && File.Exists(file)) return file;
        return null;
    }

    private static List<(Version Version, string Path)> Read(string file)
    {
        var result = new List<(Version, string)>();
        try
        {
            using var json = JsonDocument.Parse(File.ReadAllBytes(file));
            var root = json.RootElement;
            var folders = root.GetProperty("packageFolders").EnumerateObject().Select(f => f.Name).ToList();
            var libraries = root.GetProperty("libraries");
            // "net8.0-windows7.0" and "net8.0-windows7.0/win-x64" list the same libraries to compile against.
            var targets = root.GetProperty("targets").EnumerateObject().Where(t => !t.Name.Contains('/')).ToList();
            if (targets.Count == 0) return result;
            var target = targets.OrderByDescending(t => Rank(t.Name)).First().Value;

            foreach (var package in target.EnumerateObject())
            {
                if (package.Value.GetProperty("type").GetString() != "package" || !package.Value.TryGetProperty("compile", out var compile)) continue;
                string folder = libraries.GetProperty(package.Name).GetProperty("path").GetString()!;
                Version.TryParse(package.Name[(package.Name.IndexOf('/') + 1)..].Split('-', '+')[0], out var version);
                foreach (var item in compile.EnumerateObject().Where(i => i.Name.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)))
                    if (folders.Select(f => Path.Combine(f, folder, item.Name)).FirstOrDefault(File.Exists) is { } path)
                        result.Add((version ?? new Version(), Path.GetFullPath(path)));
            }
        }
        catch (Exception e) when (e is JsonException or KeyNotFoundException or InvalidOperationException or IOException or UnauthorizedAccessException)
        {
            // A half-written or unknown assets file is the same as no restore: fewer bindings are checked.
            result.Clear();
        }
        return result;
    }

    /// <summary>The target closest to what the scan assumes: .NET on Windows, the newest one.</summary>
    private static (bool Windows, bool Modern, string Name) Rank(string target) =>
        (target.Contains("-windows"), target.StartsWith("net") && target.Contains('.') && !target.StartsWith("netstandard"), target.PadLeft(24));
}
