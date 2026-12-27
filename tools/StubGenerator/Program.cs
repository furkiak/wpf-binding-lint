using System.IO;
using System.Reflection;
using System.Text;

// The public WPF types with their base type and public properties, as C# that Roslyn can parse.
// It lets the linter know what a Window or a TextBox has on any OS, without WPF being installed.
var assemblies = new[]
{
    typeof(System.Windows.Window).Assembly, typeof(System.Windows.UIElement).Assembly,
    typeof(System.Windows.DependencyObject).Assembly, typeof(System.Windows.Controls.Ribbon.Ribbon).Assembly,
};
var sb = new StringBuilder();
var types = assemblies.SelectMany(a => a.GetExportedTypes())
    .Where(t => !t.IsNested && !t.IsGenericType && t.Namespace != null && !typeof(Delegate).IsAssignableFrom(t))
    .DistinctBy(t => t.FullName).GroupBy(t => t.Namespace!).OrderBy(g => g.Key, StringComparer.Ordinal);

foreach (var ns in types)
{
    sb.Append("namespace ").Append(ns.Key).Append("{\n");
    foreach (var t in ns.OrderBy(t => t.Name, StringComparer.Ordinal))
    {
        if (t.IsEnum) { sb.Append("public enum ").Append(t.Name).Append("{}\n"); continue; }
        var bases = new List<string>();
        if (t.IsClass && t.BaseType != typeof(object) && t.BaseType != null) bases.Add(Name(t.BaseType));
        bases.AddRange(t.GetInterfaces().Where(i => i.IsVisible).Select(Name).OrderBy(n => n, StringComparer.Ordinal));
        sb.Append("public ").Append(t.IsInterface ? "interface " : t.IsValueType ? "struct " : "class ").Append(t.Name);
        if (bases.Count > 0) sb.Append(':').AppendJoin(',', bases);
        sb.Append('{');
        foreach (var p in t.GetProperties(BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly)
                     .Where(p => p.GetIndexParameters().Length == 0 && p.GetMethod?.IsPublic == true).OrderBy(p => p.Name, StringComparer.Ordinal))
            sb.Append("public ").Append(p.GetMethod!.IsStatic ? "static " : "").Append(Name(p.PropertyType)).Append(' ').Append(p.Name)
              .Append(p.SetMethod?.IsPublic == true ? "{get;set;}" : "{get;}");
        // Attached properties such as ToolBar.OverflowMode have no C# property, but WPF finds them by name on their owner.
        foreach (var f in t.GetFields(BindingFlags.Public | BindingFlags.Static | BindingFlags.DeclaredOnly)
                     .Where(f => f.FieldType == typeof(System.Windows.DependencyProperty) && f.Name.EndsWith("Property") && t.GetProperty(f.Name[..^8]) == null)
                     .OrderBy(f => f.Name, StringComparer.Ordinal))
            sb.Append("public static readonly global::System.Windows.DependencyProperty ").Append(f.Name).Append(';');
        sb.Append("}\n");
    }
    sb.Append("}\n");
}
string output = args.Length > 0 ? args[0] : "src/WpfBindingLint/WpfStubs.txt";
File.WriteAllText(output, sb.ToString());
Console.WriteLine($"{output}: {sb.Length / 1024} KB");

static string Name(Type t)
{
    if (t.IsByRef || t.IsPointer) return "object";
    if (t.IsArray) return Name(t.GetElementType()!) + "[]";
    if (!t.IsGenericType) return "global::" + t.FullName!.Replace('+', '.');
    var name = t.GetGenericTypeDefinition().FullName!;
    return "global::" + name[..name.IndexOf('`')] + "<" + string.Join(",", t.GetGenericArguments().Select(Name)) + ">";
}
