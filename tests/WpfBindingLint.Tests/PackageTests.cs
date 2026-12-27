using System.Text.Json;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Xunit;

namespace WpfBindingLint.Tests;

/// <summary>Packages are compiled here and laid out as "dotnet restore" would, so the tests need no network.</summary>
public sealed class PackageTests : IDisposable
{
    private const string MicrosoftKey =
        "0024000004800000940000000602000000240000525341310004000001000100B5FC90E7027F67871E773A8FDE8938C81DD402BA65B9201D60593E96C492651E" +
        "889CC13F1415EBB53FAC1131AE0BD333C5EE6021672D9718EA31A8AEBD0DA0072F25D87DBA6FC90FFD598ED4DA35E44C398C454307E8E33B8426143DAEC9F596" +
        "836F97C8F74750E5975C64E2189F45DEF46B2A2B1247ADC3652BF5C308055DA9";

    private readonly string _dir = Directory.CreateTempSubdirectory("wblp").FullName;
    private readonly string _cache = Directory.CreateTempSubdirectory("wblc").FullName;

    public void Dispose()
    {
        // The libraries stay mapped until the references are collected.
        GC.Collect();
        GC.WaitForPendingFinalizers();
        foreach (var dir in new[] { _dir, _cache })
            try { Directory.Delete(dir, recursive: true); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    private static CSharpCompilation Compile(string name, string code, string? key = null, params MetadataReference[] references)
    {
        var options = new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary);
        if (key != null) options = options.WithPublicSign(true).WithCryptoPublicKey([.. Convert.FromHexString(key)]);
        return CSharpCompilation.Create(name, [CSharpSyntaxTree.ParseText(code)], [.. WpfReferences.Framework.Value, .. references], options);
    }

    /// <summary>Puts a library in the package cache.</summary>
    private void Package(string name, string version, string code, params MetadataReference[] references)
    {
        string folder = Path.Combine(_cache, name.ToLowerInvariant(), version, "lib", "net8.0");
        Directory.CreateDirectory(folder);
        var result = Compile(name, code, null, references).Emit(Path.Combine(folder, name + ".dll"));
        Assert.True(result.Success, string.Join("\n", result.Diagnostics));
    }

    private void Restore(string project, params (string Name, string Version)[] packages)
    {
        string obj = Path.Combine(_dir, project, "obj");
        Directory.CreateDirectory(obj);
        File.WriteAllText(Path.Combine(_dir, project, project + ".csproj"), "<Project><ItemGroup><PackageReference Include=\"x\" /></ItemGroup></Project>");
        File.WriteAllText(Path.Combine(obj, "project.assets.json"), JsonSerializer.Serialize(new
        {
            version = 3,
            targets = new Dictionary<string, object>
            {
                ["net8.0-windows7.0"] = packages.ToDictionary(p => $"{p.Name}/{p.Version}", p => new
                {
                    type = "package",
                    compile = new Dictionary<string, object> { [$"lib/net8.0/{p.Name}.dll"] = new { } },
                }),
            },
            libraries = packages.ToDictionary(p => $"{p.Name}/{p.Version}", p => new { type = "package", path = $"{p.Name.ToLowerInvariant()}/{p.Version}" }),
            packageFolders = new Dictionary<string, object> { [_cache + Path.DirectorySeparatorChar] = new { } },
        }));
    }

    private ScanResult Scan(string body, string code, string root = "Window", string xmlns = "")
    {
        Directory.CreateDirectory(Path.Combine(_dir, "App"));
        File.WriteAllText(Path.Combine(_dir, "App", "Main.xaml"),
            $"<{root} x:Class=\"App.Main\" xmlns=\"http://schemas.microsoft.com/winfx/2006/xaml/presentation\" xmlns:x=\"http://schemas.microsoft.com/winfx/2006/xaml\" {xmlns}>{body}</{root}>");
        File.WriteAllText(Path.Combine(_dir, "App", "Main.xaml.cs"), "namespace App; " + code);
        return new Scanner().Scan(_dir);
    }

    private const string Main = "public partial class Main { public Main() { DataContext = new Vm(); } } ";

    [Fact]
    public void MembersOfAPackageBaseClassAreKnown()
    {
        Package("Mvvm", "1.0.0", "namespace Mvvm { public class Screen { public string DisplayName { get; set; } } }");
        Restore("App", ("Mvvm", "1.0.0"));
        var result = Scan("<TextBlock Text='{Binding DisplayName}'/><TextBlock Text='{Binding DisplayNme}'/>", Main + "public class Vm : Mvvm.Screen { }");
        Assert.Equal("Vm has no property 'DisplayNme'. Did you mean 'DisplayName'?", Assert.Single(result.Findings).Message);
        Assert.Equal((2, 1, false), (result.Checked, result.PackageLibraries, result.NotRestored));
    }

    [Fact]
    public void WithoutARestoreTheBindingIsSkippedAndTheReportSaysWhy()
    {
        Restore("App", ("Mvvm", "1.0.0"));
        Directory.Delete(Path.Combine(_dir, "App", "obj"), recursive: true);
        var result = Scan("<TextBlock Text='{Binding DisplayNme}'/>", Main + "public class Vm : Mvvm.Screen { }");
        Assert.Equal((0, 0, true), (result.Findings.Count, result.Checked, result.NotRestored));
        var output = new StringWriter();
        Program.Run([_dir], output);
        Assert.Contains("dotnet restore", output.ToString());
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("not json")]
    [InlineData("{\"packageFolders\":{},\"libraries\":{},\"targets\":{\"net8.0\":{\"A/1.0\":{\"type\":\"package\",\"compile\":{\"a.dll\":{}}}}}}")]
    public void ABrokenAssetsFileIsNotAnError(string text)
    {
        Restore("App");
        File.WriteAllText(Path.Combine(_dir, "App", "obj", "project.assets.json"), text);
        Assert.Empty(Scan("<TextBlock Text='{Binding X}'/>", Main + "public class Vm : Mvvm.Screen { }").Findings);
    }

    /// <summary>The package is built against a signed PresentationFramework, as real ones are.</summary>
    [Fact]
    public void APackageWindowIsAWpfWindow()
    {
        var xaml = Compile("System.Xaml", """
            namespace System.Windows.Markup { [System.AttributeUsage(System.AttributeTargets.Assembly)] public class XmlnsDefinitionAttribute : System.Attribute { public XmlnsDefinitionAttribute(string a, string b) { } } }
            """, "00000000000000000400000000000000").ToMetadataReference();
        var wpf = Compile("PresentationFramework", "[assembly: System.Reflection.AssemblyVersion(\"8.0.0.0\")] namespace System.Windows { public class Window { } }", MicrosoftKey).ToMetadataReference();
        Package("Fancy", "2.0.0", "[assembly: System.Windows.Markup.XmlnsDefinition(\"http://fancy\", \"Fancy.Controls\")] namespace Fancy.Controls { public class FancyWindow : System.Windows.Window { public string Badge { get; set; } } }", xaml, wpf);
        Restore("App", ("Fancy", "2.0.0"));
        var result = Scan("<TextBlock Text='{Binding Title}'/><TextBlock Text='{Binding Badge}'/><TextBlock Text='{Binding Titel}'/>",
            "public partial class Main { public Main() { DataContext = this; } }", "f:FancyWindow", "xmlns:f=\"http://fancy\"");
        Assert.Equal("Main has no property 'Titel'. Did you mean 'Title'?", Assert.Single(result.Findings).Message);
        Assert.Equal(3, result.Checked);
    }

    [Fact]
    public void NothingIsReportedWhenALibraryIsMissing()
    {
        var other = Compile("Other", "namespace Other { public class Base { public int Missing { get; } } }").ToMetadataReference();
        Package("Mvvm", "1.0.0", "namespace Mvvm { public class Screen : Other.Base { } }", other);
        Restore("App", ("Mvvm", "1.0.0"));
        Assert.Equal(0, Scan("<TextBlock Text='{Binding Missing}'/>", Main + "public class Vm : Mvvm.Screen { }").Checked);
    }

    [Fact]
    public void ADerivedPackageTypeCanHaveTheProperty()
    {
        Package("Mvvm", "1.0.0", "namespace Mvvm { public class Screen { } public class Dialog : Screen { public bool Result { get; } } }");
        Restore("App", ("Mvvm", "1.0.0"));
        var result = Scan("<TextBlock Text='{Binding Page.Result}'/><TextBlock Text='{Binding Page.Nope}'/>", Main + "public class Vm { public Mvvm.Screen Page { get; } }");
        Assert.Equal("Screen has no property 'Nope'.", Assert.Single(result.Findings).Message);
    }

    [Fact]
    public void AClassAttributeFromAPackageMayGenerateMembers()
    {
        Package("Gen", "1.0.0", "namespace Gen { public class GenerateAttribute : System.Attribute { } }");
        Restore("App", ("Gen", "1.0.0"));
        Assert.Empty(Scan("<TextBlock Text='{Binding Made}'/>", Main + "[Gen.Generate] public partial class Vm { }").Findings);
    }

    [Fact]
    public void TheNewestVersionInTheSolutionIsUsed()
    {
        Package("Mvvm", "1.9.0", "namespace Mvvm { public class Screen { } }");
        Package("Mvvm", "1.10.0", "namespace Mvvm { public class Screen { public int Added { get; } } }");
        Restore("App", ("Mvvm", "1.10.0"));
        Restore("Older", ("Mvvm", "1.9.0"));
        Assert.Empty(Scan("<TextBlock Text='{Binding Added}'/>", Main + "public class Vm : Mvvm.Screen { }").Findings);
    }
}
