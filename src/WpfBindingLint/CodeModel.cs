using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace WpfBindingLint;

/// <summary>
/// The C# side: every .cs file in one compilation, with the .NET base library and stubs of the WPF types.
/// NuGet packages are not loaded, so a type that needs one counts as "open": nothing is reported about it.
/// </summary>
internal sealed class CodeModel
{
    private static readonly Lazy<SyntaxTree> Stubs = new(() =>
    {
        using var stream = typeof(CodeModel).Assembly.GetManifestResourceStream("WpfStubs.txt")!;
        using var reader = new StreamReader(stream);
        return CSharpSyntaxTree.ParseText(reader.ReadToEnd(), path: "WpfStubs.cs");
    });

    private static readonly Lazy<MetadataReference[]> Framework = new(() =>
        ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator)
            .Where(p => Path.GetFileName(p) is var f && (f.StartsWith("System.") || f is "netstandard.dll" or "mscorlib.dll"))
            .Select(p => (MetadataReference)MetadataReference.CreateFromFile(p)).ToArray());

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

    private static readonly HashSet<string> HarmlessTypeAttributes = ["ObservableObject", "INotifyPropertyChanged", "ObservableRecipient"];

    private readonly CSharpCompilation _compilation;
    private readonly List<INamedTypeSymbol> _types = [];
    private readonly Dictionary<INamedTypeSymbol, List<INamedTypeSymbol>> _derived = new(SymbolEqualityComparer.Default);
    private readonly Dictionary<ITypeSymbol, bool> _open = new(SymbolEqualityComparer.Default);

    /// <summary>What the code assigns to the DataContext of a view, by view type. A null entry is something unknown.</summary>
    public Dictionary<INamedTypeSymbol, List<ITypeSymbol?>> AssignedContexts { get; } = new(SymbolEqualityComparer.Default);

    /// <summary>Named elements whose DataContext the code-behind sets, by view type.</summary>
    public Dictionary<INamedTypeSymbol, HashSet<string>> AssignedElements { get; } = new(SymbolEqualityComparer.Default);

    /// <summary>Types that the code creates with new.</summary>
    public HashSet<INamedTypeSymbol> CreatedInCode { get; } = new(SymbolEqualityComparer.Default);

    /// <summary>XML namespaces declared with [assembly: XmlnsDefinition].</summary>
    public ILookup<string, string> XmlNamespaces { get; }

    /// <param name="files">The .cs files.</param>
    /// <param name="generated">The partial classes the XAML compiler would generate, as C#.</param>
    /// <param name="viewNames">Class names of the views, to look for "new View()".</param>
    public CodeModel(IEnumerable<string> files, string generated, IEnumerable<string> viewNames)
    {
        var names = viewNames.ToHashSet();
        var options = CSharpParseOptions.Default.WithLanguageVersion(LanguageVersion.Preview)
            .WithPreprocessorSymbols("NET", "NETCOREAPP", "WINDOWS", "WPF", "DEBUG", "TRACE", "NET5_0_OR_GREATER", "NET6_0_OR_GREATER", "NET8_0_OR_GREATER");
        var trees = files.AsParallel().AsOrdered()
            .Select(f => CSharpSyntaxTree.ParseText(File.ReadAllText(f), options, f)).ToArray();

        _compilation = CSharpCompilation.Create("scan",
            [Stubs.Value.WithRootAndOptions(Stubs.Value.GetRoot(), options), CSharpSyntaxTree.ParseText(ImplicitUsings, options),
             CSharpSyntaxTree.ParseText(generated, options, "Xaml.g.cs"), .. trees],
            Framework.Value,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, allowUnsafe: true, metadataImportOptions: MetadataImportOptions.Public));

        CollectTypes(_compilation.Assembly.GlobalNamespace);
        var xmlns = new List<(string Uri, string Namespace)>();
        foreach (var tree in trees)
        {
            var root = tree.GetRoot();
            foreach (var attribute in root.ChildNodes().OfType<AttributeListSyntax>().SelectMany(l => l.Attributes))
                if (attribute.Name.ToString().EndsWith("XmlnsDefinition") && attribute.ArgumentList?.Arguments is { Count: >= 2 } a &&
                    a[0].Expression is LiteralExpressionSyntax uri && a[1].Expression is LiteralExpressionSyntax ns)
                    xmlns.Add((uri.Token.ValueText, ns.Token.ValueText));
            CollectContexts(tree, root, names);
        }
        XmlNamespaces = xmlns.ToLookup(x => x.Uri, x => x.Namespace);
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
            if (partial && t.GetAttributes().Any(a => a.AttributeClass is { TypeKind: TypeKind.Error } c &&
                                                      !HarmlessTypeAttributes.Contains(c.Name.Replace("Attribute", "")))) return true;
        }
        return false;
    }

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
        var best = names.Select(n => (Name: n, Distance: Distance(n.ToLowerInvariant(), name.ToLowerInvariant())))
            .OrderBy(x => x.Distance).ThenBy(x => x.Name, StringComparer.Ordinal).FirstOrDefault();
        return best.Name != null && best.Distance <= Math.Max(1, name.Length / 3) ? best.Name : null;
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
        if (!_derived.TryGetValue(type, out var list))
            _derived[type] = list = type.IsSealed || type.IsValueType ? [] :
                _types.Where(t => !SymbolEqualityComparer.Default.Equals(t, type) && IsA(t, type)).ToList();
        return list;
    }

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

    private void CollectTypes(INamespaceOrTypeSymbol container)
    {
        foreach (var member in container.GetMembers())
        {
            if (member is INamespaceSymbol ns) CollectTypes(ns);
            else if (member is INamedTypeSymbol type)
            {
                _types.Add(type);
                CollectTypes(type);
            }
        }
    }

    private void CollectContexts(SyntaxTree tree, SyntaxNode root, HashSet<string> viewNames)
    {
        SemanticModel? model = null;
        foreach (var node in root.DescendantNodes())
        {
            // Other types are of no interest, and asking for the type is the slow part of a scan.
            if (node is BaseObjectCreationExpressionSyntax creation &&
                (creation is not ObjectCreationExpressionSyntax { Type: var t } || viewNames.Contains(t.ToString().Split('.')[^1])))
            {
                model ??= _compilation.GetSemanticModel(tree);
                if (model.GetTypeInfo(creation).Type is INamedTypeSymbol created) CreatedInCode.Add(created);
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
                {
                    if (!AssignedElements.TryGetValue(owner!, out var names)) AssignedElements[owner!] = names = [];
                    names.Add(receiver is IdentifierNameSyntax id ? id.Identifier.ValueText : ((MemberAccessExpressionSyntax)receiver).Name.Identifier.ValueText);
                }
            }

            // Setting the DataContext of one Grid says nothing about other grids.
            if (view == null || view.DeclaringSyntaxReferences.All(r => r.SyntaxTree.FilePath is "WpfStubs.cs")) continue;
            if (assignment.Right.IsKind(SyntaxKind.NullLiteralExpression)) continue;
            if (!AssignedContexts.TryGetValue(view, out var contexts)) AssignedContexts[view] = contexts = [];
            var type = model.GetTypeInfo(assignment.Right).Type;
            contexts.Add(type is null or { TypeKind: TypeKind.Error } ? null : type);
        }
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
