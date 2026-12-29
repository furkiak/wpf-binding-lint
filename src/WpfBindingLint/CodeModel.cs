using System.Xml;
using System.Xml.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace WpfBindingLint;

/// <summary>
/// The C# side: every .cs file in one compilation, with the .NET base library, stubs of the WPF types and the restored
/// NuGet packages. A type that needs something else counts as "open": nothing is reported about it.
/// </summary>
internal sealed class CodeModel
{
    private const string ImplicitUsings =
        "global using System; global using System.Collections.Generic; global using System.IO; global using System.Linq; " +
        "global using System.Threading; global using System.Threading.Tasks;";

    /// <summary>Base classes from well-known packages, with the public properties they add.</summary>
    private static readonly Dictionary<string, string[]> ToolkitBases = new()
    {
        ["ObservableObject"] = [],
        ["ObservableRecipient"] = ["IsActive"],
        ["ObservableValidator"] = ["HasErrors"],
        ["BindableBase"] = [],
        ["ReactiveObject"] = ["Changing", "Changed", "ThrownExceptions"],
    };

    private static readonly string[] OtherFrameworks = ["Avalonia", "Microsoft.UI.Xaml", "Windows.UI.Xaml", "Microsoft.Maui"];

    private static readonly HashSet<string> HarmlessTypeAttributes = ["ObservableObject", "INotifyPropertyChanged", "ObservableRecipient"];

    private readonly CSharpCompilation _compilation;
    private readonly List<INamedTypeSymbol> _types = [];
    private readonly HashSet<IAssemblySymbol> _packages = new(SymbolEqualityComparer.Default);
    private readonly Lazy<List<INamedTypeSymbol>> _libraryTypes;
    private readonly Dictionary<INamedTypeSymbol, List<INamedTypeSymbol>> _derived = new(SymbolEqualityComparer.Default);
    private readonly Lazy<ILookup<INamedTypeSymbol, INamedTypeSymbol>> _sourceChildren;
    private readonly Lazy<ILookup<INamedTypeSymbol, INamedTypeSymbol>> _libraryChildren;
    private readonly Dictionary<string, bool> _mentions = new(StringComparer.Ordinal);
    private readonly Dictionary<ITypeSymbol, bool> _open = new(SymbolEqualityComparer.Default);

    /// <summary>What the code assigns to the DataContext of a view, by view type. A null entry is something unknown.</summary>
    public Dictionary<INamedTypeSymbol, List<ITypeSymbol?>> AssignedContexts { get; } = new(SymbolEqualityComparer.Default);

    /// <summary>Named elements whose DataContext the code-behind sets, by view type.</summary>
    public Dictionary<INamedTypeSymbol, HashSet<string>> AssignedElements { get; } = new(SymbolEqualityComparer.Default);

    /// <summary>Types that the code creates with new.</summary>
    public HashSet<INamedTypeSymbol> CreatedInCode { get; } = new(SymbolEqualityComparer.Default);

    /// <summary>XML namespaces declared with [assembly: XmlnsDefinition].</summary>
    public ILookup<string, string> XmlNamespaces { get; }

    /// <param name="files">All files; the .cs files are compiled, the project files say what is imported.</param>
    /// <param name="xaml">The XAML files, for the partial classes the XAML compiler would generate.</param>
    /// <param name="packages">Paths of the package libraries.</param>
    public CodeModel(IReadOnlyCollection<string> files, IReadOnlyCollection<XamlSource> xaml, IReadOnlyList<string> packages)
    {
        // Class names of the views, to look for "new View()".
        var names = xaml.Select(x => x.ClassName).OfType<string>().ToHashSet();
        var options = CSharpParseOptions.Default.WithLanguageVersion(LanguageVersion.Preview)
            .WithPreprocessorSymbols("NET", "NETCOREAPP", "WINDOWS", "WPF", "DEBUG", "TRACE", "NET5_0_OR_GREATER", "NET6_0_OR_GREATER", "NET8_0_OR_GREATER");
        var projectUsings = files.Where(f => f.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase) || f.EndsWith(".props", StringComparison.OrdinalIgnoreCase))
            .Select(f => (Folder: Path.GetDirectoryName(f)! + Path.DirectorySeparatorChar, Usings: ProjectUsings(f))).Where(p => p.Usings.Length > 0).ToArray();
        var trees = files.Where(f => f.EndsWith(".cs", StringComparison.OrdinalIgnoreCase)).AsParallel().AsOrdered().Select(f =>
        {
            var tree = CSharpSyntaxTree.ParseText(File.ReadAllText(f), options, f);
            // Global usings would reach the other projects too, so they go into the files of the project.
            var usings = projectUsings.Where(p => f.StartsWith(p.Folder, StringComparison.Ordinal)).SelectMany(p => p.Usings).ToArray();
            return usings.Length == 0 ? tree : tree.WithRootAndOptions(((CompilationUnitSyntax)tree.GetRoot()).AddUsings(usings), options);
        }).Where(t => !IsOtherFramework(t)).ToArray();

        var packageReferences = packages.Select(p => (MetadataReference)MetadataReference.CreateFromFile(p)).ToArray();
        var empty = CSharpCompilation.Create("scan", [CSharpSyntaxTree.ParseText(ImplicitUsings, options)],
            [.. WpfReferences.Framework.Value, .. WpfReferences.All.Value, .. packageReferences],
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, allowUnsafe: true, metadataImportOptions: MetadataImportOptions.Public));

        var xmlns = new List<(string Uri, string Namespace)>();
        foreach (var reference in packageReferences)
        {
            if (empty.GetAssemblyOrModuleSymbol(reference) is not IAssemblySymbol assembly) continue;
            _packages.Add(assembly);
            foreach (var attribute in assembly.GetAttributes())
                if (attribute.AttributeClass?.Name == "XmlnsDefinitionAttribute" &&
                    attribute.ConstructorArguments is [{ Value: string uri }, { Value: string ns }]) xmlns.Add((uri, ns));
        }
        foreach (var attribute in trees.SelectMany(t => t.GetRoot().ChildNodes()).OfType<AttributeListSyntax>().SelectMany(l => l.Attributes))
            if (attribute.Name.ToString().EndsWith("XmlnsDefinition") && attribute.ArgumentList?.Arguments is { Count: >= 2 } a &&
                a[0].Expression is LiteralExpressionSyntax uriText && a[1].Expression is LiteralExpressionSyntax nsText)
                xmlns.Add((uriText.Token.ValueText, nsText.Token.ValueText));
        XmlNamespaces = xmlns.ToLookup(x => x.Uri, x => x.Namespace);

        var source = empty.AddSyntaxTrees(trees);
        string generated = string.Concat(xaml.Select(x => x.GeneratedClass((uri, name) =>
            XmlNamespaces[uri].FirstOrDefault(ns => (source.Assembly.GetTypeByMetadataName(ns + "." + name) ?? source.GetTypeByMetadataName(ns + "." + name)) != null))));
        _compilation = source.AddSyntaxTrees(CSharpSyntaxTree.ParseText(generated, options, "Xaml.g.cs"));

        CollectTypes(_compilation.Assembly.GlobalNamespace, _types);
        _libraryTypes = new(() =>
        {
            var types = new List<INamedTypeSymbol>();
            foreach (var assembly in _packages.Append((IAssemblySymbol)_compilation.GetAssemblyOrModuleSymbol(WpfReferences.All.Value[0])!))
                CollectTypes(assembly.GlobalNamespace, types);
            return types;
        });
        _sourceChildren = new(() => Children(_types));
        _libraryChildren = new(() => Children(_libraryTypes.Value));
        // Asking for types is the slow part of a scan, so the files are read side by side and their results joined in order.
        foreach (var found in trees.AsParallel().AsOrdered().Select(tree => CollectContexts(tree, names)))
        {
            CreatedInCode.UnionWith(found.Created);
            foreach (var (owner, element) in found.Elements)
            {
                if (!AssignedElements.TryGetValue(owner, out var elements)) AssignedElements[owner] = elements = [];
                elements.Add(element);
            }
            foreach (var (view, context) in found.Contexts)
            {
                if (!AssignedContexts.TryGetValue(view, out var contexts)) AssignedContexts[view] = contexts = [];
                contexts.Add(context);
            }
        }
       
    }

    /// <summary>
    /// A port to another XAML framework often has the same class names in the same namespaces. Its files would mix with the WPF ones.
    /// </summary>
    private static bool IsOtherFramework(SyntaxTree tree) =>
        ((CompilationUnitSyntax)tree.GetRoot()).DescendantNodes(n => n is CompilationUnitSyntax or BaseNamespaceDeclarationSyntax).OfType<UsingDirectiveSyntax>()
            .Any(u => u.Name?.ToString() is { } n && OtherFrameworks.Any(o => n == o || n.StartsWith(o + ".")));

    /// <summary>The &lt;Using Include="..." /&gt; items of a project file.</summary>
    private static UsingDirectiveSyntax[] ProjectUsings(string file)
    {
        try
        {
            return XDocument.Load(file).Descendants().Where(e => e.Name.LocalName == "Using" && e.Attribute("Include") != null).Select(e =>
            {
                string name = e.Attribute("Include")!.Value.Trim();
                string prefix = string.Equals(e.Attribute("Static")?.Value, "true", StringComparison.OrdinalIgnoreCase) ? "static "
                    : e.Attribute("Alias")?.Value is { } alias ? alias + " = " : "";
                return SyntaxFactory.ParseCompilationUnit($"using {prefix}{name};").Usings.FirstOrDefault();
            }).OfType<UsingDirectiveSyntax>().ToArray();
        }
        catch (XmlException)
        {
            return [];
        }
    }

    public INamedTypeSymbol? FindType(string ns, string name) =>
        _compilation.Assembly.GetTypeByMetadataName(ns.Length == 0 ? name : ns + "." + name) ??
        _compilation.GetTypeByMetadataName(ns.Length == 0 ? name : ns + "." + name);

    public static bool IsA(ITypeSymbol? type, ITypeSymbol target)
    {
        for (var t = type; t != null; t = t.BaseType)
            if (SymbolEqualityComparer.Default.Equals(t.OriginalDefinition, target.OriginalDefinition)) return true;
        return type != null && target.TypeKind == TypeKind.Interface &&
               type.AllInterfaces.Any(i => SymbolEqualityComparer.Default.Equals(i.OriginalDefinition, target.OriginalDefinition));
    }

    public static bool IsA(ITypeSymbol? type, string name)
    {
        for (var t = type; t != null; t = t.BaseType)
            if (t.Name == name) return true;
        return false;
    }

    /// <summary>T of IEnumerable&lt;T&gt;, or null when the type does not say.</summary>
    public static ITypeSymbol? ItemType(ITypeSymbol? type)
    {
        if (type is IArrayTypeSymbol array) return array.ElementType;
        if (type is not INamedTypeSymbol named || named.SpecialType == SpecialType.System_String) return null;
        var items = named.AllInterfaces.Prepend(named)
            .Where(i => i.OriginalDefinition.SpecialType == SpecialType.System_Collections_Generic_IEnumerable_T)
            .Select(i => i.TypeArguments[0]).Distinct<ITypeSymbol>(SymbolEqualityComparer.Default).ToList();
        return items.Count == 1 ? items[0] : null;
    }

    /// <summary>True when the type can have members that the source does not show.</summary>
    public bool IsOpen(ITypeSymbol type)
    {
        if (_open.TryGetValue(type, out bool open)) return open;
        return _open[type] = ComputeOpen(type);
    }

    private bool ComputeOpen(ITypeSymbol type)
    {
        if (type.TypeKind is TypeKind.Error or TypeKind.Dynamic or TypeKind.TypeParameter || type.SpecialType == SpecialType.System_Object) return true;
        if (type.OriginalDefinition.SpecialType == SpecialType.System_Nullable_T) return true;
        foreach (var i in type.AllInterfaces)
            if (i.Name is "IDynamicMetaObjectProvider" or "ICustomTypeDescriptor" or "ICustomTypeProvider") return true;

        for (var t = type; t != null; t = t.BaseType)
        {
            // The base class of a library type is in a library that is not here.
            if (t.BaseType is { TypeKind: TypeKind.Error } && !IsSource(t)) return true;
            if (!IsSource(t)) continue;
            // Two projects with a class of the same name: no telling which one is meant.
            if (t.DeclaringSyntaxReferences.Length > 1 && t.DeclaringSyntaxReferences.Any(r => r.GetSyntax() is TypeDeclarationSyntax d &&
                    !d.Modifiers.Any(SyntaxKind.PartialKeyword))) return true;
            bool partial = false;
            foreach (var syntax in t.DeclaringSyntaxReferences.Select(r => r.GetSyntax()).OfType<TypeDeclarationSyntax>())
            {
                partial |= syntax.Modifiers.Any(SyntaxKind.PartialKeyword);
                foreach (var b in syntax.BaseList?.Types ?? default)
                {
                    var symbol = _compilation.GetSemanticModel(syntax.SyntaxTree).GetTypeInfo(b.Type).Type;
                    if (symbol is not { TypeKind: TypeKind.Error }) continue;
                    // An unknown interface adds nothing to a class, but it does to an interface.
                    bool looksLikeInterface = symbol.Name.Length > 1 && symbol.Name[0] == 'I' && char.IsUpper(symbol.Name[1]);
                    if (looksLikeInterface ? t.TypeKind == TypeKind.Interface : !ToolkitBases.ContainsKey(symbol.Name)) return true;
                }
            }
            // A source generator may add members to a partial class that carries its attribute.
            if (partial && t.GetAttributes().Any(a => a.AttributeClass is { } c && (c.TypeKind == TypeKind.Error || _packages.Contains(c.ContainingAssembly)) &&
                                                      !HarmlessTypeAttributes.Contains(c.Name.Replace("Attribute", "")))) return true;
        }
        return false;
    }

    private bool IsSource(ITypeSymbol type) => SymbolEqualityComparer.Default.Equals(type.ContainingAssembly, _compilation.Assembly);

    /// <summary>Looks a name up the way WPF does. Found with a null type means: it exists, but nothing more is known.</summary>
    public Member Find(ITypeSymbol type, string name)
    {
        // WPF asks for a dependency property first, by its registered name: the C# property may be internal, read-only or missing.
        bool dependency = SelfAndBases(type).Any(t => t.GetMembers(name + "Property").Concat(t.GetMembers(name + "PropertyKey")).Any(m => m is IFieldSymbol { IsStatic: true }));
        ISymbol? hidden = null;
        foreach (var t in SelfAndBases(type))
        {
            foreach (var member in t.GetMembers(name))
            {
                if (member is IPropertySymbol { DeclaredAccessibility: Accessibility.Public, IsIndexer: false, GetMethod: not null } p)
                    return new Member(MemberKind.Property, p.Type, dependency ? null : p);
                hidden ??= member;
            }
            foreach (var member in t.GetMembers())
                if (Generated(member, name) is { } generated) return generated;
            if (t.BaseType is { TypeKind: TypeKind.Error } b && ToolkitBases.TryGetValue(b.Name, out var extra) && extra.Contains(name))
                return new Member(MemberKind.Property, null, null);
        }

        if (dependency) return new Member(MemberKind.Property, null, null);

        // The object can be of a derived type at run time, and WPF looks at the object.
        if (type is INamedTypeSymbol named && Derived(named).Any(d => IsOpen(d) || SelfAndBases(d).Any(b =>
                b.GetMembers(name).OfType<IPropertySymbol>().Any() || b.GetMembers().Any(m => Generated(m, name) != null))))
            return new Member(MemberKind.Property, null, null);

        if (InDisabledCode(type, name)) return new Member(MemberKind.Property, null, null);
        return new Member(hidden == null ? MemberKind.None : MemberKind.Hidden, null, hidden);
    }

    /// <summary>The closest public property name, for "did you mean".</summary>
    public string? Suggest(ITypeSymbol type, string name)
    {
        var names = SelfAndBases(type).SelectMany(t => t.GetMembers()).SelectMany(m => m switch
        {
            IPropertySymbol { DeclaredAccessibility: Accessibility.Public, IsIndexer: false } => [m.Name],
            IFieldSymbol f when Has(f, "ObservableProperty") => [PropertyName(f.Name)],
            IMethodSymbol c when Has(c, "RelayCommand") => [CommandName(c.Name)],
            _ => Array.Empty<string>(),
        }).Distinct();
        return Closest(name, names);
    }

    /// <summary>The candidate that looks most like the name, or null when none is close.</summary>
    public static string? Closest(string name, IEnumerable<string> names)
    {
        var best = names.Select(n => (Name: n, Distance: Distance(n.ToLowerInvariant(), name.ToLowerInvariant())))
            .OrderBy(x => x.Distance).ThenBy(x => x.Name, StringComparer.Ordinal).FirstOrDefault();
        return best.Name != null && best.Distance <= Math.Max(1, name.Length / 3) ? best.Name : null;
    }

    /// <summary>True when the text is somewhere in the C# code. Slow, so only for what is about to be reported.</summary>
    public bool Mentions(string text)
    {
        if (!_mentions.TryGetValue(text, out bool found))
            _mentions[text] = found = _compilation.SyntaxTrees.AsParallel().Any(t => t.GetText().ToString().Contains(text, StringComparison.Ordinal));
        return found;
    }

    private static IEnumerable<ITypeSymbol> SelfAndBases(ITypeSymbol type)
    {
        for (var t = type; t != null; t = t.BaseType) yield return t;
        if (type.TypeKind == TypeKind.Interface)
            foreach (var i in type.AllInterfaces) yield return i;
    }

    private List<INamedTypeSymbol> Derived(INamedTypeSymbol type)
    {
        type = type.OriginalDefinition;
        if (_derived.TryGetValue(type, out var list)) return list;
        _derived[type] = list = [];
        if (type.IsSealed || type.IsValueType) return list;

        // A library type cannot derive from a source type, so the libraries are only read for a library type.
        ILookup<INamedTypeSymbol, INamedTypeSymbol>[] children = IsSource(type) ? [_sourceChildren.Value] : [_sourceChildren.Value, _libraryChildren.Value];
        var seen = new HashSet<INamedTypeSymbol>(SymbolEqualityComparer.Default) { type };
        var queue = new Queue<INamedTypeSymbol>([type]);
        while (queue.TryDequeue(out var parent))
            foreach (var lookup in children)
                foreach (var child in lookup[parent])
                    if (seen.Add(child.OriginalDefinition))
                    {
                        list.Add(child);
                        queue.Enqueue(child.OriginalDefinition);
                    }
        return list;
    }

    /// <summary>The types by what they derive from or implement directly. Working out the base of every type is slow, so it is done side by side.</summary>
    private static ILookup<INamedTypeSymbol, INamedTypeSymbol> Children(List<INamedTypeSymbol> types) =>
        types.AsParallel().AsOrdered()
            .SelectMany(t => t.Interfaces.Concat(t.BaseType is { } b ? [b] : []).Select(parent => (Parent: parent.OriginalDefinition, Child: t)))
            .ToLookup(x => x.Parent, x => x.Child, (IEqualityComparer<INamedTypeSymbol>)SymbolEqualityComparer.Default);

    private static bool Has(ISymbol symbol, string attribute) =>
        symbol.GetAttributes().Any(a => a.AttributeClass?.Name is { } n && (n == attribute || n == attribute + "Attribute"));

    /// <summary>
    /// A property that a source generator makes from a field or method: [ObservableProperty] and [RelayCommand] of the
    /// MVVM Toolkit, and by the same naming any other attribute on a member of the class.
    /// </summary>
    private static Member? Generated(ISymbol member, string name)
    {
        if (member.GetAttributes().Length == 0) return null;
        return member switch
        {
            IFieldSymbol f when PropertyName(f.Name) == name => new Member(MemberKind.Property, f.Type, null),
            IMethodSymbol m when name.EndsWith("Command") && (CommandName(m.Name) == name ||
                CommandName(m.Name) == name.Replace("CancelCommand", "Command") || m.Name + "Command" == name) => new Member(MemberKind.Property, null, null),
            _ => null,
        };
    }

    private static string PropertyName(string field)
    {
        var n = field.StartsWith("m_") ? field[2..] : field.TrimStart('_');
        return n.Length == 0 ? field : char.ToUpperInvariant(n[0]) + n[1..];
    }

    private static string CommandName(string method)
    {
        if (method.Length > 2 && method.StartsWith("On") && char.IsUpper(method[2])) method = method[2..];
        if (method.EndsWith("Async")) method = method[..^5];
        return method + "Command";
    }

    private static bool InDisabledCode(ITypeSymbol type, string name) =>
        SelfAndBases(type).SelectMany(t => t.DeclaringSyntaxReferences).Select(r => r.GetSyntax()).Any(s =>
            s.DescendantTrivia().Any(t => t.IsKind(SyntaxKind.DisabledTextTrivia) && t.ToString().Contains(name)));

    private static void CollectTypes(INamespaceOrTypeSymbol container, List<INamedTypeSymbol> types)
    {
        // Only the nested types of a type: asking for all its members makes the compiler work out every one of them.
        if (container is INamespaceSymbol space)
            foreach (var ns in space.GetNamespaceMembers()) CollectTypes(ns, types);
        foreach (var type in container.GetTypeMembers())
        {
            types.Add(type);
            CollectTypes(type, types);
        }
    }

    private sealed record FileContexts(List<INamedTypeSymbol> Created, List<(INamedTypeSymbol Owner, string Element)> Elements,
        List<(INamedTypeSymbol View, ITypeSymbol? Context)> Contexts);

    private FileContexts CollectContexts(SyntaxTree tree, HashSet<string> viewNames)
    {
        var found = new FileContexts([], [], []);
        SemanticModel? model = null;
        foreach (var node in tree.GetRoot().DescendantNodes())
        {
            // Other types are of no interest.
            if (node is BaseObjectCreationExpressionSyntax creation &&
                (creation is not ObjectCreationExpressionSyntax { Type: var t } || viewNames.Contains(t.ToString().Split('.')[^1])))
            {
                model ??= _compilation.GetSemanticModel(tree);
                if (model.GetTypeInfo(creation).Type is INamedTypeSymbol created) found.Created.Add(created);
            }
            if (node is not AssignmentExpressionSyntax assignment) continue;

            ExpressionSyntax? receiver;
            switch (assignment.Left)
            {
                case IdentifierNameSyntax { Identifier.ValueText: "DataContext" }: receiver = null; break;
                case MemberAccessExpressionSyntax { Name.Identifier.ValueText: "DataContext" } access: receiver = access.Expression; break;
                default: continue;
            }

            model ??= _compilation.GetSemanticModel(tree);
            var owner = assignment.Ancestors().OfType<TypeDeclarationSyntax>().FirstOrDefault() is { } declaration
                ? model.GetDeclaredSymbol(declaration) as INamedTypeSymbol : null;
            INamedTypeSymbol? view = owner;
            if (receiver == null && assignment.Parent is InitializerExpressionSyntax { Parent: BaseObjectCreationExpressionSyntax target })
                view = model.GetTypeInfo(target).Type as INamedTypeSymbol;
            else if (receiver is not (null or ThisExpressionSyntax))
            {
                view = model.GetTypeInfo(receiver).Type as INamedTypeSymbol;
                if (owner != null && receiver is IdentifierNameSyntax or MemberAccessExpressionSyntax { Expression: ThisExpressionSyntax })
                    found.Elements.Add((owner!, receiver is IdentifierNameSyntax id ? id.Identifier.ValueText : ((MemberAccessExpressionSyntax)receiver).Name.Identifier.ValueText));
            }

            // Setting the DataContext of one Grid says nothing about other grids.
            if (view == null || !IsSource(view)) continue;
            if (assignment.Right.IsKind(SyntaxKind.NullLiteralExpression)) continue;
            var type = model.GetTypeInfo(assignment.Right).Type;
            found.Contexts.Add((view, type is null or { TypeKind: TypeKind.Error } ? null : type));
        }
        return found;
    }

    /// <summary>Edit distance where swapping two neighbours counts as one mistake, as in Naem.</summary>
    private static int Distance(string a, string b)
    {
        var d = new int[a.Length + 1, b.Length + 1];
        for (int i = 0; i <= a.Length; i++) d[i, 0] = i;
        for (int j = 0; j <= b.Length; j++) d[0, j] = j;
        for (int i = 1; i <= a.Length; i++)
            for (int j = 1; j <= b.Length; j++)
            {
                d[i, j] = Math.Min(d[i - 1, j - 1] + (a[i - 1] == b[j - 1] ? 0 : 1), Math.Min(d[i - 1, j], d[i, j - 1]) + 1);
                if (i > 1 && j > 1 && a[i - 1] == b[j - 2] && a[i - 2] == b[j - 1]) d[i, j] = Math.Min(d[i, j], d[i - 2, j - 2] + 1);
            }
        return d[a.Length, b.Length];
    }
}

internal enum MemberKind { None, Property, Hidden }

internal readonly record struct Member(MemberKind Kind, ITypeSymbol? Type, ISymbol? Symbol);
