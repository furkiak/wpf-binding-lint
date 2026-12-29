using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;
using Microsoft.CodeAnalysis;

namespace WpfBindingLint;

public sealed class Scanner(IEnumerable<string>? ignored = null)
{
    private static readonly HashSet<string> SkippedFolders = new(StringComparer.OrdinalIgnoreCase) { "bin", "obj", "node_modules", "packages" };

    private readonly HashSet<string> _ignored = new(ignored ?? [], StringComparer.OrdinalIgnoreCase);

    public ScanResult Scan(string path)
    {
        // A single file still needs the code around it: use its project folder.
        string root = Directory.Exists(path) ? Path.GetFullPath(path) : ProjectFolder(Path.GetFullPath(path));
        var files = Enumerate(root).ToList();
        var xaml = files.Where(f => f.EndsWith(".xaml", StringComparison.OrdinalIgnoreCase)).Select(XamlSource.Load).OfType<XamlSource>().ToList();
        var packages = PackageSet.Load(root, files);
        var code = new CodeModel(files, xaml, packages.Libraries);
        var views = xaml.Select(x => new XamlFile(x, code)).ToList();

        // A view without a DataContext of its own gets the one of the place that uses it, so go round until that settles.
        var inherited = new Dictionary<INamedTypeSymbol, ITypeSymbol?>(SymbolEqualityComparer.Default);
        for (int round = 0; round < 4; round++)
        {
            var uses = new Dictionary<INamedTypeSymbol, List<ITypeSymbol?>>(SymbolEqualityComparer.Default);
            foreach (var view in views)
            {
                view.Walk(inherited, views);
                foreach (var (type, context) in view.Uses)
                {
                    if (!uses.TryGetValue(type, out var list)) uses[type] = list = [];
                    list.Add(context);
                }
            }
            var next = new Dictionary<INamedTypeSymbol, ITypeSymbol?>(SymbolEqualityComparer.Default);
            foreach (var (type, contexts) in uses)
                if (!code.CreatedInCode.Contains(type) && XamlFile.Single(contexts) is { } context) next[type] = context;
            bool settled = next.Count == inherited.Count && next.All(n => inherited.TryGetValue(n.Key, out var old) && SymbolEqualityComparer.Default.Equals(old, n.Value));
            inherited = next;
            if (settled) break;
        }

        string? only = File.Exists(path) ? Path.GetFullPath(path) : null;
        var scanned = views.Where(v => only == null || string.Equals(v.Path, only, StringComparison.OrdinalIgnoreCase)).ToList();
        var names = new Lazy<Dictionary<string, HashSet<XamlFile>>>(() => XamlFile.Names(views));
        foreach (var view in scanned) view.Check(_ignored, names);
        return new ScanResult(
            scanned.SelectMany(v => v.Findings).OrderBy(f => f.File, StringComparer.Ordinal).ThenBy(f => f.Line).ThenBy(f => f.Column).ToList(),
            scanned.Count, scanned.Sum(v => v.BindingCount), scanned.Sum(v => v.CheckedCount), packages.Libraries.Count, packages.NotRestored);
    }

    private static string ProjectFolder(string file)
    {
        var start = Path.GetDirectoryName(file)!;
        for (var dir = new DirectoryInfo(start); dir != null; dir = dir.Parent)
            if (dir.EnumerateFiles("*.csproj").Any()) return dir.FullName;
        return start;
    }

    private static IEnumerable<string> Enumerate(string folder)
    {
        foreach (var file in Directory.EnumerateFiles(folder).Order(StringComparer.Ordinal)) yield return file;
        foreach (var dir in Directory.EnumerateDirectories(folder).Order(StringComparer.Ordinal))
        {
            var info = new DirectoryInfo(dir);
            if (info.Name.StartsWith('.') || SkippedFolders.Contains(info.Name) || info.LinkTarget != null) continue;
            foreach (var file in Enumerate(dir)) yield return file;
        }
    }
}

/// <summary>The text and tree of a WPF XAML file.</summary>
internal sealed record XamlSource(string Path, string Text, XElement Root)
{
    public static XamlSource? Load(string path)
    {
        string text = File.ReadAllText(path);
        try
        {
            var root = XDocument.Parse(text, LoadOptions.SetLineInfo | LoadOptions.PreserveWhitespace).Root!;
            // UWP and WinUI share the XML namespace, but write "using:" where WPF has "clr-namespace:". MAUI and Avalonia have their own.
            var namespaces = root.DescendantsAndSelf().Attributes().Where(a => a.IsNamespaceDeclaration).Select(a => a.Value).ToList();
            return !namespaces.Contains(XamlFile.Wpf) || namespaces.Any(n => n.StartsWith("using:")) ? null : new XamlSource(path, text, root);
        }
        catch (XmlException)
        {
            return null;
        }
    }

    /// <summary>Name of the code-behind class, without its namespace.</summary>
    public string? ClassName => Root.Attribute(XName.Get("Class", XamlFile.X))?.Value.Split('.')[^1];

    /// <summary>What the XAML compiler adds to the code-behind class: its base class.</summary>
    /// <param name="findNamespace">The C# namespace of a control from a package, by XML namespace and name.</param>
    public string GeneratedClass(Func<string, string, string?> findNamespace)
    {
        if (Root.Attribute(XName.Get("Class", XamlFile.X))?.Value is not { } full || !Regex.IsMatch(full, @"^[\w.]+$")) return "";
        int dot = full.LastIndexOf('.');
        string name = Root.Name.LocalName, xmlns = Root.Name.NamespaceName;
        string baseType = Root.Attribute(XName.Get("TypeArguments", XamlFile.X)) != null ? "UnknownGenericBase"
            : xmlns.StartsWith("clr-namespace:") ? "global::" + xmlns["clr-namespace:".Length..].Split(';')[0].Trim() + "." + name
            : xmlns == XamlFile.Wpf ? WpfType(name)
            : findNamespace(xmlns, name) is { } package ? "global::" + package + "." + name : "UnknownBase_" + name;
        string declaration = $"partial class {full[(dot + 1)..]} : {baseType} {{ }}\n";
        return dot < 0 ? declaration : $"namespace {full[..dot]} {{ {declaration} }}\n";
    }

    private static string WpfType(string name) => name switch
    {
        "NavigationWindow" or "PageFunctionBase" => "global::System.Windows.Navigation." + name,
        "Application" or "Window" or "ResourceDictionary" or "FrameworkElement" => "global::System.Windows." + name,
        _ => "global::System.Windows.Controls." + name,
    };
}

/// <summary>One XAML file: works out the DataContext type of every element, then checks the bindings against it.</summary>
internal sealed class XamlFile
{
    internal const string Wpf = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";
    internal const string X = "http://schemas.microsoft.com/winfx/2006/xaml";
    private const string Blend = "http://schemas.microsoft.com/expression/blend/2008";

    internal static readonly string[] WpfNamespaces =
    [
        "System.Windows", "System.Windows.Controls", "System.Windows.Controls.Primitives", "System.Windows.Data",
        "System.Windows.Documents", "System.Windows.Input", "System.Windows.Media", "System.Windows.Media.Animation",
        "System.Windows.Media.Effects", "System.Windows.Media.Imaging", "System.Windows.Media.Media3D",
        "System.Windows.Navigation", "System.Windows.Shapes", "System.Windows.Shell", "System.Windows.Ink",
        "System.Windows.Automation", "System.Windows.Controls.Ribbon",
    ];

    /// <summary>Property elements whose content sees one item of ItemsSource as its DataContext.</summary>
    private static readonly HashSet<string> ItemScopes =
        ["ItemTemplate", "ItemContainerStyle", "RowStyle", "RowDetailsTemplate", "CellStyle", "CellTemplate", "CellEditingTemplate", "ElementStyle", "EditingElementStyle"];

    /// <summary>Properties that bind two-way unless told otherwise.</summary>
    private static readonly (string Type, string Property)[] TwoWayByDefault =
    [
        ("TextBox", "Text"), ("ComboBox", "Text"), ("ToggleButton", "IsChecked"), ("MenuItem", "IsChecked"), ("RangeBase", "Value"),
        ("Selector", "SelectedItem"), ("Selector", "SelectedValue"), ("Selector", "SelectedIndex"), ("DatePicker", "SelectedDate"),
        ("DatePicker", "Text"), ("Calendar", "SelectedDate"), ("Expander", "IsExpanded"),
    ];

    private readonly CodeModel _code;
    private readonly string[] _lines;
    private readonly XElement _root;
    private readonly INamedTypeSymbol? _class;
    private readonly List<PendingBinding> _bindings = [];
    private readonly Dictionary<XElement, ITypeSymbol?> _contexts = [];
    private readonly Dictionary<string, XElement?> _names = new(StringComparer.Ordinal);
    private Lazy<Dictionary<string, HashSet<XamlFile>>> _nameUses = new(() => []);
    private Dictionary<INamedTypeSymbol, XamlFile> _views = new(SymbolEqualityComparer.Default);

    private sealed record PendingBinding(XElement Element, XObject Node, string Path, int Offset, ITypeSymbol? Context,
        string? ElementName, object? RelativeSource, bool OtherSource, string? Mode, string? Target)
    {
        /// <summary>Where ElementName is written.</summary>
        public (XObject Node, int Offset) NameAt { get; init; }
    }

    public string Path { get; }

    public List<Finding> Findings { get; } = [];

    /// <summary>Views used in this file, with the DataContext they get there.</summary>
    public List<(INamedTypeSymbol View, ITypeSymbol? Context)> Uses { get; } = [];

    public int BindingCount => _bindings.Count;

    public int CheckedCount { get; private set; }

    public XamlFile(XamlSource source, CodeModel code)
    {
        (Path, _root, _code) = (source.Path, source.Root, code);
        _lines = source.Text.Split('\n');
        if (_root.Attribute(XName.Get("Class", X))?.Value is { } name)
        {
            int dot = name.LastIndexOf('.');
            _class = code.FindType(dot < 0 ? "" : name[..dot], name[(dot + 1)..]);
        }
    }

    public static ITypeSymbol? Single(List<ITypeSymbol?> types) =>
        types.Count > 0 && types[0] is { } first && types.All(t => SymbolEqualityComparer.Default.Equals(t, first)) ? first : null;

    /// <summary>True when the view sets its own DataContext, in XAML or in code.</summary>
    private bool SetsOwnContext =>
        (_class != null && _code.AssignedContexts.ContainsKey(_class)) || _root.Attribute("DataContext") != null ||
        _root.Elements().Any(e => e.Name.LocalName.EndsWith(".DataContext"));

    public void Walk(Dictionary<INamedTypeSymbol, ITypeSymbol?> inherited, List<XamlFile> views)
    {
        _bindings.Clear();
        _contexts.Clear();
        _names.Clear();
        Uses.Clear();
        _views = new(SymbolEqualityComparer.Default);
        foreach (var v in views)
            if (v._class != null) _views[v._class] = v;

        ITypeSymbol? context = null;
        if (_class != null && _code.AssignedContexts.TryGetValue(_class, out var assigned)) context = Single(assigned);
        else if (_class != null) inherited.TryGetValue(_class, out context);
        Visit(_root, context, null);
    }

    private void Visit(XElement element, ITypeSymbol? parentContext, ITypeSymbol? templateContext)
    {
        string name = element.Name.LocalName;
        var type = TypeOf(element);
        var context = parentContext;

        if (name is "DataTemplate" or "HierarchicalDataTemplate")
            context = element.Attribute("DataType") is { } dataType ? ResolveTypeName(dataType.Value, element) : templateContext;
        else if (name is "ItemsPanelTemplate" or "ResourceDictionary")
            context = null;
        else if (element != _root && type is INamedTypeSymbol view && _views.TryGetValue(view, out var file))
        {
            bool own = file.SetsOwnContext;
            if (own) context = null;
            else if (element.Attribute("DataContext") == null) Uses.Add((view, context));
            else Uses.Add((view, ContextFromAttribute(element, parentContext)));
        }
        else if (element != _root && type is INamedTypeSymbol control && _code.AssignedContexts.ContainsKey(control))
            context = null;

        // What really happens at run time comes first; d:DataContext is what the author says when that is not known.
        ITypeSymbol? real = element == _root ? context : null;
        bool setsContext = element.Attribute("DataContext") != null;
        if (setsContext)
            real = ContextFromAttribute(element, parentContext);
        else if (element.Elements().FirstOrDefault(e => e.Name.LocalName == name + ".DataContext") is { } property)
        {
            setsContext = true;
            real = property.Elements().Count() == 1 && property.Elements().Single() is var value && !value.Name.LocalName.EndsWith("Binding")
                ? TypeOf(value) : null;
        }
        if (setsContext) context = real;
        if (real == null && element.Attribute(XName.Get("DataContext", Blend)) is { } design)
            context = DesignType(design.Value, element);

        if (NameOf(element) is { } elementName)
        {
            // The same name in two templates: no telling which one a binding means.
            _names[elementName] = _names.ContainsKey(elementName) ? null : element;
            if (element != _root && _class != null && _code.AssignedElements.TryGetValue(_class, out var set) && set.Contains(elementName)) context = null;
        }
        _contexts[element] = context;

        // A column is not in the tree: only its cell bindings have a DataContext, the row.
        bool column = name.EndsWith("Column") && !name.Contains('.');
        foreach (var attribute in element.Attributes())
        {
            if (attribute.IsNamespaceDeclaration || attribute.Name.NamespaceName is X or Blend) continue;
            var scope = attribute.Name.LocalName == "DataContext" ? parentContext
                : column && attribute.Name.LocalName is not ("Binding" or "DisplayMemberBinding" or "ClipboardContentBinding") ? null : context;
            if (MarkupExtension.Parse(attribute.Value) is { } extension)
                foreach (var binding in extension.SelfAndNested().Where(e => e.Name is "Binding"))
                    AddBinding(element, attribute, binding, scope, ReferenceEquals(binding, extension) ? attribute.Name.LocalName : null);
        }
        if (name == "Binding") AddBindingElement(element, context);

        ITypeSymbol? item = null;
        if (element.Attribute("ItemsSource") is { } source && MarkupExtension.Parse(source.Value) is { Name: "Binding" } items)
            item = CodeModel.ItemType(ResolveBinding(items, element, context));

        foreach (var child in element.Elements())
        {
            string childName = child.Name.LocalName;
            int dot = childName.IndexOf('.');
            if (dot < 0)
            {
                Visit(child, context, null);
                continue;
            }

            string propertyName = childName[(dot + 1)..];
            ITypeSymbol? inner = context, template = null;
            if (propertyName.EndsWith("Resources") || propertyName is "GroupStyle" or "ItemsPanel") inner = null;
            else if (propertyName is "Columns" or "View") inner = item;
            else if (ItemScopes.Contains(propertyName))
                inner = template = column || name == "GridViewColumn" ? context : item;
            else if (column || propertyName.EndsWith("Template") && propertyName != "Template") inner = null;
            else if (propertyName == "DataContext") inner = parentContext;
            // CellStyle and the like are above. Any other menu or style belongs to some part of the control, whose DataContext is its own business.
            else if (propertyName.EndsWith("Menu") && propertyName != "ContextMenu" || propertyName.EndsWith("Style") && propertyName != "Style") inner = null;
            foreach (var grandchild in child.Elements()) Visit(grandchild, inner, template);
        }
    }

    private void AddBinding(XElement element, XObject node, MarkupExtension binding, ITypeSymbol? context, string? target)
    {
        var (path, offset) = PathOf(binding);
        if (path == null || binding.Named.ContainsKey("XPath")) return;
        _bindings.Add(new PendingBinding(element, node, path, offset, context, binding.GetString("ElementName"), binding.Get("RelativeSource"),
            binding.Named.ContainsKey("Source"), binding.GetString("Mode"), target)
            { NameAt = (node, binding.Named.TryGetValue("ElementName", out var name) ? name.Offset : 0) });
    }

    private void AddBindingElement(XElement element, ITypeSymbol? context)
    {
        if (element.Attribute("Path") is not { } path || element.Attribute("XPath") != null) return;
        object? relative = element.Attribute("RelativeSource") is { } r ? (object?)MarkupExtension.Parse(r.Value) ?? r.Value : null;
        bool other = element.Attribute("Source") != null || element.Elements().Any();
        // <DataGridTextColumn.Header><Binding Path="X"/></DataGridTextColumn.Header>
        string? target = element.Parent is { } parent && parent.Name.LocalName.IndexOf('.') is > 0 and var dot ? parent.Name.LocalName[(dot + 1)..] : null;
        if (target != null && !CodeModel.IsA(TypeOf(element.Parent!.Parent!), "DataGridColumn")) target = null;
        _bindings.Add(new PendingBinding(element.Ancestors().FirstOrDefault(a => !a.Name.LocalName.Contains('.') && !a.Name.LocalName.EndsWith("Binding")) ?? element,
            path, path.Value, 0, context, element.Attribute("ElementName")?.Value, relative, other, element.Attribute("Mode")?.Value, target)
            { NameAt = (element.Attribute("ElementName") ?? path, 0) });
    }

    private static (string? Path, int Offset) PathOf(MarkupExtension binding)
    {
        if (binding.Named.TryGetValue("Path", out var named)) return (named.Value as string, named.Offset);
        return binding.Positional.Count > 0 ? (binding.Positional[0].Value as string, binding.Positional[0].Offset) : ("", 0);
    }

    /// <summary>The files that name an element, by name.</summary>
    public static Dictionary<string, HashSet<XamlFile>> Names(IEnumerable<XamlFile> views)
    {
        var names = new Dictionary<string, HashSet<XamlFile>>(StringComparer.Ordinal);
        foreach (var view in views)
            foreach (var name in view._root.DescendantsAndSelf().Select(NameOf).OfType<string>())
            {
                if (!names.TryGetValue(name, out var files)) names[name] = files = [];
                files.Add(view);
            }
        return names;
    }

    public void Check(HashSet<string> ignored, Lazy<Dictionary<string, HashSet<XamlFile>>> names)
    {
        _nameUses = names;
        foreach (var binding in _bindings)
        {
            if (IsOnColumn(binding))
            {
                CheckedCount++;
                ReportAt(Rules.ColumnWithoutSource, binding.Node, binding.Offset,
                    $"{binding.Element.Name.LocalName}.{binding.Target} never gets a value: a DataGrid column is not in the tree, so this binding has no source.");
                continue;
            }
            if (WhyUnreachable(binding) is { } unreachable)
            {
                CheckedCount++;
                ReportAt(Rules.UnreachableName, binding.NameAt.Node, binding.NameAt.Offset, unreachable);
                continue;
            }
            var source = SourceOf(binding.Element, binding.Context, binding.ElementName, binding.RelativeSource, binding.OtherSource, binding.Path, out var steps);
            if (source == null || _code.IsOpen(source)) continue;
            CheckedCount++;
            var result = Follow(source, steps);
            if (result.Broken is { } broken)
            {
                string typeName = broken.Type.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat);
                if (broken.Member.Kind == MemberKind.Hidden)
                {
                    string what = broken.Member.Symbol switch
                    {
                        IFieldSymbol => "a field",
                        IMethodSymbol => "a method",
                        IEventSymbol => "an event",
                        IPropertySymbol { GetMethod: null } => "a write-only property",
                        IPropertySymbol p => $"{Article(p.DeclaredAccessibility)} property",
                        _ => "not a property",
                    };
                    Report(Rules.NotAPublicProperty, binding, broken.Step, $"'{broken.Step.Name}' is {what} of {typeName}; WPF binds to public properties only.");
                }
                else
                {
                    string hint = _code.Suggest(broken.Type, broken.Step.Name) is { } better ? $" Did you mean '{better}'?" : "";
                    Report(Rules.MissingProperty, binding, broken.Step, $"{typeName} has no property '{broken.Step.Name}'.{hint}");
                }
            }
            else if (result.Last is { } last && IsTwoWay(binding) && last.SetMethod is not { DeclaredAccessibility: Accessibility.Public })
            {
                string why = binding.Mode == null ? $"{binding.Element.Name.LocalName}.{binding.Target} binds two-way by default" : $"Mode={binding.Mode}";
                Report(Rules.TwoWayToReadOnly, binding, steps[^1], $"{why}, but {last.ContainingType.Name}.{last.Name} has no public setter: this throws at run time.");
            }
        }

        void Report(Rule rule, PendingBinding binding, PathStep step, string message) =>
            ReportAt(rule, binding.Node, binding.Offset + step.Offset, message);

        void ReportAt(Rule rule, XObject node, int offset, string message)
        {
            if (ignored.Contains(rule.Id)) return;
            var (line, column) = Position(node, offset);
            if (!Suppressed(rule.Id, line)) Findings.Add(new Finding(rule, Path, line, column, message));
        }
    }

    /// <summary>
    /// True for a binding on a property of a DataGrid column that needs a DataContext, an ancestor or a name to find its source.
    /// WPF: "Cannot find governing FrameworkElement or FrameworkContentElement for target element".
    /// </summary>
    private bool IsOnColumn(PendingBinding binding)
    {
        // WPF says nothing about Width, so neither do we. The columns of a GridView do work.
        if (binding.OtherSource || binding.Target is null or "Width" || !CodeModel.IsA(TypeOf(binding.Element), "DataGridColumn")) return false;
        if (binding.RelativeSource is not (null or MarkupExtension { Name: "RelativeSource" })) return false;
        if (binding.RelativeSource is MarkupExtension relative &&
            (relative.GetString("Mode") ?? (relative.Positional.Count > 0 ? relative.Positional[0].Value as string : null)) is not (null or "FindAncestor")) return false;
        // Binding, SelectedItemBinding and the like take the binding itself, for the cells.
        var member = _code.Find(TypeOf(binding.Element)!, binding.Target);
        return member is { Kind: MemberKind.Property, Type: { } type } && !CodeModel.IsA(type, "BindingBase");
    }

    /// <summary>Why ElementName finds nothing, or null when it does or may.</summary>
    private string? WhyUnreachable(PendingBinding binding)
    {
        if (binding.ElementName is not { Length: > 0 } name || binding.OtherSource || binding.RelativeSource != null) return null;

        bool inTemplate = false;
        foreach (var a in binding.Element.AncestorsAndSelf())
        {
            if (a == _root) break;
            string local = a.Name.LocalName;
            string? popup = a.Name.NamespaceName == Wpf && local is "ContextMenu" or "ToolTip" ? local : local.EndsWith(".ToolTip") ? "ToolTip" : null;
            if (!inTemplate && popup != null)
                return _code.Mentions("SetNameScope") ? null : $"'{name}' cannot be found from here: a {popup} is not in the tree of the window.";
            if (IsTemplate(a) || local == "Style" || local.EndsWith("Resources")) inTemplate = true;
        }

        // From a template the search goes on where the template is used, which can be another file, or the template of a package.
        // The root of a view, and a view that is used in a template, see the names around them.
        if (name.StartsWith("PART_") || _nameUses.Value.TryGetValue(name, out var files) && files.Any(f => f != this)) return null;
        var named = _root.DescendantsAndSelf().Where(e => NameOf(e) == name).ToList();
        if (named.Count == 0)
        {
            if (_code.Mentions($"\"{name}\"") || _code.Mentions($"nameof({name})")) return null;
            string hint = CodeModel.Closest(name, _root.DescendantsAndSelf().Select(NameOf).OfType<string>()) is { } better ? $" Did you mean '{better}'?" : "";
            return $"No element is named '{name}'.{hint}";
        }
        return !inTemplate && binding.Element != _root && named.All(e => e.Ancestors().Any(IsTemplate))
            ? $"'{name}' is inside a template, where it is not visible from the outside." : null;
    }

    private static bool IsTemplate(XElement element) =>
        element.Name.LocalName is "DataTemplate" or "HierarchicalDataTemplate" or "ControlTemplate" or "ItemsPanelTemplate";

    private static string Article(Accessibility accessibility) => accessibility switch
    {
        Accessibility.Internal => "an internal",
        Accessibility.Protected or Accessibility.ProtectedOrInternal => "a protected",
        _ => "a private",
    };

    private bool IsTwoWay(PendingBinding binding)
    {
        if (binding.Mode is "TwoWay" or "OneWayToSource") return true;
        if (binding.Mode is not (null or "Default") || binding.Target == null) return false;
        var type = TypeOf(binding.Element);
        return TwoWayByDefault.Any(d => d.Property == binding.Target && CodeModel.IsA(type, d.Type));
    }

    private readonly record struct Followed(ITypeSymbol? Type, IPropertySymbol? Last, (ITypeSymbol Type, PathStep Step, Member Member)? Broken);

    private Followed Follow(ITypeSymbol? type, List<PathStep> steps)
    {
        IPropertySymbol? last = null;
        foreach (var step in steps)
        {
            if (type == null || _code.IsOpen(type)) return default;
            last = null;
            switch (step.Kind)
            {
                case StepKind.Property:
                    var member = _code.Find(type, step.Name);
                    if (member.Kind != MemberKind.Property) return new(null, null, (type, step, member));
                    type = member.Type;
                    last = member.Symbol as IPropertySymbol;
                    break;
                case StepKind.CurrentItem:
                    type = CodeModel.ItemType(type);
                    break;
                case StepKind.Indexer:
                    var indexers = type is IArrayTypeSymbol array ? [array.ElementType]
                        : BaseTypes(type).SelectMany(t => t.GetMembers()).OfType<IPropertySymbol>().Where(p => p.IsIndexer).Select(p => p.Type).ToList();
                    type = indexers.Count == 1 ? indexers[0] : null;
                    break;
                default:
                    return default;
            }
        }
        return new(type, last, null);
    }

    private static IEnumerable<ITypeSymbol> BaseTypes(ITypeSymbol type)
    {
        for (var t = type; t != null; t = t.BaseType) yield return t;
    }

    private ITypeSymbol? ResolveBinding(MarkupExtension binding, XElement element, ITypeSymbol? context)
    {
        var (path, _) = PathOf(binding);
        if (path == null || binding.Named.ContainsKey("Converter")) return null;
        var source = SourceOf(element, context, binding.GetString("ElementName"), binding.Get("RelativeSource"), binding.Named.ContainsKey("Source"), path, out var steps);
        return source == null ? null : Follow(source, steps).Type;
    }

    /// <summary>The type a binding starts from. "DataContext.X" on another element is turned into X on its DataContext.</summary>
    private ITypeSymbol? SourceOf(XElement element, ITypeSymbol? context, string? elementName, object? relativeSource, bool otherSource, string path, out List<PathStep> steps)
    {
        steps = PathStep.Parse(path);
        if (otherSource) return null;
        if (elementName == null && relativeSource == null) return context;

        bool throughContext = steps.Count > 0 && steps[0] is { Kind: StepKind.Property, Name: "DataContext" };
        XElement? target;
        ITypeSymbol? type;
        if (elementName != null)
        {
            if (!_names.TryGetValue(elementName, out target) || target == null) return null;
            type = TypeOf(target);
        }
        else
        {
            if (relativeSource is not MarkupExtension { Name: "RelativeSource" } relative) return null;
            string? mode = relative.GetString("Mode") ?? (relative.Positional.Count > 0 ? relative.Positional[0].Value as string : null);
            var ancestor = relative.Get("AncestorType") ?? (relative.Positional.Count > 1 ? relative.Positional[1].Value : null);
            if (mode == "TemplatedParent") (target, type) = (null, TemplatedType(element));
            else if (mode == "Self" && element.Name.LocalName is "Setter" or "DataTrigger" or "Condition") (target, type) = (null, StyledType(element));
            else if (mode == "Self")
            {
                // In a setter or trigger, Self is the styled element, not the Setter.
                target = element;
                type = TypeOf(element);
                if (!CodeModel.IsA(type, "DependencyObject") || CodeModel.IsA(type, "TriggerBase") || CodeModel.IsA(type, "Freezable")) return null;
            }
            else if (mode is null or "FindAncestor" && ancestor != null)
            {
                if (relative.GetString("AncestorLevel") is not (null or "1") || relative.Positional.Count > 2) return null;
                type = TypeArgument(ancestor, element);
                if (type == null) return null;
                target = element.Ancestors().FirstOrDefault(a => !a.Name.LocalName.Contains('.') && CodeModel.IsA(TypeOf(a), type));
                if (target != null) type = TypeOf(target);
            }
            else return null;
        }

        if (!throughContext) return type;
        steps.RemoveAt(0);
        return target != null && _contexts.TryGetValue(target, out var found) ? found : null;
    }

    /// <summary>The control a template is for, seen from an element in the template.</summary>
    private ITypeSymbol? TemplatedType(XElement element)
    {
        foreach (var a in element.AncestorsAndSelf())
        {
            // A trigger or setter without TargetName is about the control itself, and a style about whatever uses it.
            if (a.Name.LocalName is "Setter" or "Style" or "Condition" or "DataTemplate" or "HierarchicalDataTemplate" or "ItemsPanelTemplate" ||
                a.Name.LocalName.EndsWith("Trigger")) return null;
            if (a.Name.LocalName != "ControlTemplate") continue;
            if (a.Attribute("TargetType") is { } target) return ResolveTypeName(target.Value, a);
            return a.Parent is { Name.LocalName: "Setter.Value", Parent: { } setter } ? StyledType(setter) : null;
        }
        return null;
    }

    /// <summary>The TargetType of the style that a setter or trigger is directly in.</summary>
    private ITypeSymbol? StyledType(XElement element)
    {
        foreach (var a in element.Ancestors())
        {
            if (a.Name.LocalName is "Setter" or "ControlTemplate" or "DataTemplate" or "HierarchicalDataTemplate") return null;
            if (a.Name.LocalName == "Style") return a.Attribute("TargetType") is { } target ? ResolveTypeName(target.Value, a) : null;
        }
        return null;
    }

    private ITypeSymbol? ContextFromAttribute(XElement element, ITypeSymbol? parentContext) =>
        MarkupExtension.Parse(element.Attribute("DataContext")!.Value) is { Name: "Binding" } binding
            ? ResolveBinding(binding, element, parentContext) : null;

    private ITypeSymbol? DesignType(string value, XElement element)
    {
        if (MarkupExtension.Parse(value) is not { } e || !e.Name.EndsWith("DesignInstance") || e.GetString("CreateList") is "True" or "true") return null;
        var argument = e.Get("Type") ?? (e.Positional.Count > 0 ? e.Positional[0].Value : null);
        return argument == null ? null : TypeArgument(argument, element);
    }

    private ITypeSymbol? TypeArgument(object value, XElement scope) => value switch
    {
        string s => ResolveTypeName(s, scope),
        MarkupExtension e when e.Name is "x:Type" or "Type" =>
            (e.GetString("TypeName") ?? e.GetString("Type") ?? (e.Positional.Count > 0 ? e.Positional[0].Value as string : null)) is { } s ? ResolveTypeName(s, scope) : null,
        _ => null,
    };

    private ITypeSymbol? ResolveTypeName(string name, XElement scope)
    {
        if (MarkupExtension.Parse(name) is { } extension) return TypeArgument(extension, scope);
        int colon = name.IndexOf(':');
        var ns = colon < 0 ? scope.GetDefaultNamespace() : scope.GetNamespaceOfPrefix(name[..colon]);
        return ns == null ? null : FindType(ns.NamespaceName, name[(colon + 1)..].Replace('+', '.'));
    }

    private ITypeSymbol? TypeOf(XElement element) =>
        element == _root && _class != null ? _class :
        element.Attribute(XName.Get("TypeArguments", X)) != null ? null : FindType(element.Name.NamespaceName, element.Name.LocalName);

    private ITypeSymbol? FindType(string xmlNamespace, string name)
    {
        if (xmlNamespace.StartsWith("clr-namespace:"))
            return _code.FindType(xmlNamespace["clr-namespace:".Length..].Split(';')[0].Trim(), name);
        IEnumerable<string> namespaces = xmlNamespace == Wpf ? WpfNamespaces : _code.XmlNamespaces[xmlNamespace];
        return namespaces.Select(n => _code.FindType(n, name)).FirstOrDefault(t => t != null);
    }

    private static string? NameOf(XElement element) =>
        element.Attribute(XName.Get("Name", X))?.Value ?? element.Attribute("Name")?.Value;

    /// <summary>Line and column of a character of an attribute value.</summary>
    private (int Line, int Column) Position(XObject node, int offset)
    {
        var info = (IXmlLineInfo)node;
        int line = info.LineNumber, column = info.LinePosition;
        if (node is not XAttribute || line < 1 || line > _lines.Length) return (line, column);

        int l = line - 1, c = column - 1;
        while (l < _lines.Length && _lines[l].IndexOfAny(['"', '\''], Math.Min(c, _lines[l].Length)) is var q)
        {
            if (q >= 0)
            {
                // Exact unless the value spans lines or holds entities such as &quot;: then point at the attribute.
                string rest = _lines[l][(q + 1)..];
                int end = rest.IndexOf(_lines[l][q]);
                return end >= 0 && offset <= end && !rest[..end].Contains('&') ? (l + 1, q + 2 + offset) : (line, column);
            }
            (l, c) = (l + 1, 0);
        }
        return (line, column);
    }

    private bool Suppressed(string rule, int line)
    {
        bool Match(int index, string pattern) => index >= 0 && index < _lines.Length &&
            Regex.Match(_lines[index], pattern) is { Success: true } m && (m.Groups[1].Value.Trim().Length == 0 || m.Groups[1].Value.Contains(rule));
        return Match(line - 2, @"wpf-binding-lint-disable(?!-)([^>]*?)--") || Match(line - 1, @"wpf-binding-lint-disable-line([^>]*?)--");
    }
}
