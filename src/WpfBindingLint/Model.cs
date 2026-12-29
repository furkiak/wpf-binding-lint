namespace WpfBindingLint;

public enum Severity { Info, Warning, Error }

public sealed record Rule(string Id, Severity Severity, string Title, string Help);

public sealed record Finding(Rule Rule, string File, int Line, int Column, string Message);

/// <summary>What a scan covered: a binding whose source type is not known is counted, never guessed at.</summary>
public sealed record ScanResult(List<Finding> Findings, int XamlFiles, int Bindings, int Checked, int PackageLibraries = 0, bool NotRestored = false);

public static class Rules
{
    public static readonly Rule MissingProperty = new("WBL001", Severity.Error,
        "Binding path does not exist",
        "The source type has no property with this name. WPF does not fail: it writes a line to the debug output and the " +
        "control stays empty.");

    public static readonly Rule NotAPublicProperty = new("WBL002", Severity.Error,
        "Binding path is not a public property",
        "WPF binds to public properties only. Fields, methods and private or internal properties are not found at run time.");

    public static readonly Rule TwoWayToReadOnly = new("WBL003", Severity.Error,
        "Two-way binding to a read-only property",
        "WPF throws an InvalidOperationException when the binding is attached. Add Mode=OneWay, or give the property a " +
        "public setter. TextBox.Text, CheckBox.IsChecked, Slider.Value, ProgressBar.Value and SelectedItem are two-way by default.");

    public static readonly Rule UnreachableName = new("WBL004", Severity.Error,
        "ElementName does not lead to an element",
        "The binding gets no value. A name inside a template is not visible outside it, and a ContextMenu or ToolTip is not in " +
        "the tree of the window, so no name can be found from there: bind through PlacementTarget instead.");

    public static readonly Rule ColumnWithoutSource = new("WBL005", Severity.Error,
        "Binding on a DataGrid column has no source",
        "A DataGrid column is not in the visual tree: it has no DataContext, no ancestors and no element names. Give the binding a " +
        "Source, for example a Freezable proxy in the resources of the DataGrid.");

    public static readonly IReadOnlyList<Rule> All = [MissingProperty, NotAPublicProperty, TwoWayToReadOnly, UnreachableName, ColumnWithoutSource];
}
