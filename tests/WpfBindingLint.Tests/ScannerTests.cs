using Xunit;

namespace WpfBindingLint.Tests;

public sealed class ScannerTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("wbl").FullName;

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private const string Namespaces =
        "xmlns=\"http://schemas.microsoft.com/winfx/2006/xaml/presentation\" xmlns:x=\"http://schemas.microsoft.com/winfx/2006/xaml\" " +
        "xmlns:d=\"http://schemas.microsoft.com/expression/blend/2008\" xmlns:vm=\"clr-namespace:App\"";

    private void Write(string name, string text)
    {
        string file = Path.Combine(_dir, name);
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file, text);
    }

    /// <summary>Scans a window whose DataContext is App.Vm; returns "rule: message" per finding.</summary>
    private List<string> Scan(string body, string vm, string codeBehind = "DataContext = new Vm();")
    {
        Write("Main.xaml", $"<Window x:Class=\"App.Main\" {Namespaces}>{body}</Window>");
        Write("Main.xaml.cs", $"namespace App; public partial class Main {{ public Main() {{ {codeBehind} }} }}");
        Write("Vm.cs", "namespace App; " + vm);
        return Run().Findings.Select(f => $"{f.Rule.Id}: {f.Message}").ToList();
    }

    private ScanResult Run() => new Scanner().Scan(_dir);

    [Fact]
    public void MisspelledPathIsReportedWithSuggestion() =>
        Assert.Equal(["WBL001: Vm has no property 'Naem'. Did you mean 'Name'?"],
            Scan("<TextBlock Text='{Binding Naem}'/>", "public class Vm { public string Name { get; set; } }"));

    [Theory]
    [InlineData("{Binding Name}")]
    [InlineData("{Binding}")]
    [InlineData("{Binding Path=Name, StringFormat={}{0:N2}}")]
    [InlineData("{Binding Name.Length}")]
    [InlineData("{Binding Items[0].Id}")]
    [InlineData("{Binding Items/Id}")]
    [InlineData("{Binding Items.Count}")]
    [InlineData("{Binding (Validation.Errors)[0].ErrorContent}")]
    [InlineData("{Binding Whatever, Source={StaticResource x}}")]
    [InlineData("{Binding ActualWidth, RelativeSource={RelativeSource Self}}")]
    [InlineData("{Binding Title, RelativeSource={RelativeSource AncestorType={x:Type Window}}}")]
    [InlineData("{Binding DataContext.Name, RelativeSource={RelativeSource FindAncestor, AncestorType=vm:Main}}")]
    [InlineData("{Binding Any.Thing}")]
    public void ValidBindingsAreQuiet(string binding) =>
        Assert.Empty(Scan($"<TextBlock Text='{binding}'/>",
            "public class Vm { public string Name { get; set; } public System.Collections.Generic.List<Item> Items { get; } public object Any { get; } } public class Item { public int Id { get; } }"));

    [Theory]
    [InlineData("{Binding Items[0].Idd}", "Item", "Idd")]
    [InlineData("{Binding Items/Idd}", "Item", "Idd")]
    [InlineData("{Binding ActualWidht, RelativeSource={RelativeSource Self}}", "TextBlock", "ActualWidht")]
    [InlineData("{Binding DataContext.Itemz, RelativeSource={RelativeSource AncestorType=Window}}", "Vm", "Itemz")]
    [InlineData("{Binding DataContext.Itemz, ElementName=Me}", "Vm", "Itemz")]
    public void BrokenPathsAreFollowed(string binding, string type, string name) =>
        Assert.StartsWith($"WBL001: {type} has no property '{name}'.", Assert.Single(Scan($"<TextBlock x:Name='Me' Text='{binding}'/>",
            "public class Vm { public System.Collections.Generic.List<Item> Items { get; } } public class Item { public int Id { get; } }")));

    [Theory]
    [InlineData("public string Name;", "a field")]
    [InlineData("string Name { get; set; }", "a private property")]
    [InlineData("internal string Name { get; set; }", "an internal property")]
    [InlineData("public string Name() => null;", "a method")]
    public void OnlyPublicPropertiesCount(string member, string what) =>
        Assert.Equal([$"WBL002: 'Name' is {what} of Vm; WPF binds to public properties only."],
            Scan("<TextBlock Text='{Binding Name}'/>", $"public class Vm {{ {member} }}"));

    [Theory]
    [InlineData("<TextBox Text='{Binding Name}'/>", 1)]
    [InlineData("<TextBox Text='{Binding Name, Mode=OneWay}'/>", 0)]
    [InlineData("<TextBlock Text='{Binding Name}'/>", 0)]
    [InlineData("<TextBlock Text='{Binding Name, Mode=TwoWay}'/>", 1)]
    [InlineData("<CheckBox IsChecked='{Binding Flag}'/>", 1)]
    [InlineData("<ProgressBar Value='{Binding Progress}'/>", 1)]
    [InlineData("<ProgressBar Value='{Binding Writable}'/>", 0)]
    public void TwoWayNeedsASetter(string xaml, int count)
    {
        var found = Scan(xaml, "public class Vm { public string Name { get; } public bool Flag => true; public double Progress { get; private set; } public double Writable { get; set; } }");
        Assert.Equal(count, found.Count);
        Assert.All(found, f => Assert.StartsWith("WBL003", f));
    }

    // What WPF does in each of these cases was tried in a real window, with the binding trace on.
    [Theory]
    [InlineData("<TextBlock Text='{Binding Text, ElementName=Bxo}'/><TextBox x:Name='Box'/>", "No element is named 'Bxo'. Did you mean 'Box'?")]
    [InlineData("<TextBlock><TextBlock.Text><Binding Path='Text' ElementName='Nope'/></TextBlock.Text></TextBlock>", "No element is named 'Nope'.")]
    [InlineData("<ListBox><ListBox.ItemTemplate><DataTemplate><TextBox x:Name='In'/></DataTemplate></ListBox.ItemTemplate></ListBox><TextBlock Text='{Binding Text, ElementName=In}'/>",
        "'In' is inside a template, where it is not visible from the outside.")]
    [InlineData("<TextBox x:Name='Box'/><Button><Button.ContextMenu><ContextMenu><MenuItem Header='{Binding Text, ElementName=Box}'/></ContextMenu></Button.ContextMenu></Button>",
        "'Box' cannot be found from here: a ContextMenu is not in the tree of the window.")]
    [InlineData("<TextBox x:Name='Box'/><Button><Button.ToolTip><TextBlock Text='{Binding Text, ElementName=Box}'/></Button.ToolTip></Button>",
        "'Box' cannot be found from here: a ToolTip is not in the tree of the window.")]
    public void NamesThatCannotBeFound(string xaml, string message) =>
        Assert.Equal(["WBL004: " + message], Scan(xaml, "public class Vm { }"));

    [Theory]
    [InlineData("<TextBox x:Name='Box'/><TextBlock Text='{Binding Text, ElementName=Box}'/>")]
    [InlineData("<TextBox x:Name='Box'/><ListBox><ListBox.ItemTemplate><DataTemplate><TextBlock Text='{Binding Text, ElementName=Box}'/></DataTemplate></ListBox.ItemTemplate></ListBox>")]
    [InlineData("<TextBox x:Name='Box'/><Popup><TextBlock Text='{Binding Text, ElementName=Box}'/></Popup>")]
    [InlineData("<ContextMenu><ContextMenu.ItemTemplate><DataTemplate><StackPanel><TextBox x:Name='Box'/><TextBlock Text='{Binding Text, ElementName=Box}'/></StackPanel></DataTemplate></ContextMenu.ItemTemplate></ContextMenu>")]
    [InlineData("<TextBlock Text='{Binding Text, ElementName=ByCode}'/>")]
    [InlineData("<TextBlock Text='{Binding Text, ElementName=InOtherView}'/>")]
    public void NamesThatAreOrMayBeFound(string xaml)
    {
        Write("Other.xaml", $"<UserControl x:Class=\"App.Other\" {Namespaces}><TextBox x:Name=\"InOtherView\"/></UserControl>");
        Assert.Empty(Scan(xaml, "public class Vm { }", "DataContext = new Vm(); RegisterName(\"ByCode\", new object());"));
    }

    [Fact]
    public void ANameScopeSetInCodeMakesAMenuWork() =>
        Assert.Empty(Scan("<TextBox x:Name='Box'/><ContextMenu x:Name='Menu'><MenuItem Header='{Binding Text, ElementName=Box}'/></ContextMenu>",
            "public class Vm { }", "DataContext = new Vm(); NameScope.SetNameScope(Menu, NameScope.GetNameScope(this));"));

    [Theory]
    [InlineData("<DataGridTextColumn Visibility='{Binding Shown}'/>", "DataGridTextColumn.Visibility")]
    [InlineData("<DataGridTemplateColumn Header='{Binding DataContext.Title, RelativeSource={RelativeSource AncestorType=DataGrid}}'/>", "DataGridTemplateColumn.Header")]
    [InlineData("<DataGridComboBoxColumn ItemsSource='{Binding Items, ElementName=Grid}'/>", "DataGridComboBoxColumn.ItemsSource")]
    [InlineData("<DataGridTextColumn><DataGridTextColumn.Visibility><Binding Path='Shown'/></DataGridTextColumn.Visibility></DataGridTextColumn>", "DataGridTextColumn.Visibility")]
    public void AColumnHasNoSource(string column, string what) =>
        Assert.Equal([$"WBL005: {what} never gets a value: a DataGrid column is not in the tree, so this binding has no source."],
            Scan($"<DataGrid x:Name='Grid'><DataGrid.Columns>{column}</DataGrid.Columns></DataGrid>", "public class Vm { public object Shown { get; } }"));

    [Theory]
    [InlineData("<DataGridTextColumn Binding='{Binding Name}'/>")]
    [InlineData("<DataGridComboBoxColumn SelectedItemBinding='{Binding Name}'/>")]
    [InlineData("<DataGridTextColumn Visibility='{Binding Data.Shown, Source={StaticResource Proxy}}'/>")]
    [InlineData("<DataGridTextColumn Header='{Binding SortMemberPath, RelativeSource={RelativeSource Self}}'/>")]
    [InlineData("<DataGridTextColumn Width='{Binding Size}'/>")]
    [InlineData("<DataGridTextColumn><DataGridTextColumn.Header><TextBlock Text='{Binding DataContext.Title, RelativeSource={RelativeSource AncestorType=DataGrid}}'/></DataGridTextColumn.Header></DataGridTextColumn>")]
    public void ColumnsThatWork(string column) =>
        Assert.Empty(Scan($"<DataGrid><DataGrid.Columns>{column}</DataGrid.Columns></DataGrid>", "public class Vm { public string Title { get; } }"));

    [Fact]
    public void GridViewColumnsWork() =>
        Assert.Empty(Scan("<ListView><ListView.View><GridView><GridViewColumn Header='{Binding Title}'/></GridView></ListView.View></ListView>",
            "public class Vm { public string Title { get; } }"));

    [Fact]
    public void MvvmToolkitMembersAreKnown()
    {
        const string vm = """
            using CommunityToolkit.Mvvm.ComponentModel; using CommunityToolkit.Mvvm.Input;
            public partial class Vm : ObservableObject {
                [ObservableProperty] private string _userName;
                [RelayCommand] private void Save() { }
                [RelayCommand(IncludeCancelCommand = true)] private Task LoadAsync(CancellationToken t) => null;
            }
            """;
        Assert.Equal(["WBL001: Vm has no property 'UserNme'. Did you mean 'UserName'?"],
            Scan("<TextBox Text='{Binding UserName}'/><Button Command='{Binding SaveCommand}'/><Button Command='{Binding LoadCommand}'/>" +
                 "<Button Command='{Binding LoadCancelCommand}'/><TextBlock Text='{Binding UserNme}'/>", vm));
    }

    [Theory]
    [InlineData("public class Vm : SomePackage.Screen { }")]
    [InlineData("public class Vm : System.Dynamic.DynamicObject { }")]
    [InlineData("public class Vm { } public class Special : Vm { public int Missing { get; } }")]
    [InlineData("[Generate] public partial class Vm { }")]
    [InlineData("public class Vm {\n#if SOMETHING\npublic int Missing { get; }\n#endif\n}")]
    public void NothingIsReportedWhenTheTypeIsNotFullyKnown(string vm) =>
        Assert.Empty(Scan("<TextBlock Text='{Binding Missing}'/>", vm));

    [Fact]
    public void ItemTemplatesAndColumnsSeeTheItem()
    {
        const string vm = "public class Vm { public Item[] Items { get; } } public class Item { public int Id { get; } public Item[] Children { get; } }";
        Assert.Equal(4, Scan("""
            <ListBox ItemsSource='{Binding Items}'><ListBox.ItemTemplate><DataTemplate><TextBlock Text='{Binding Id}'/><TextBlock Text='{Binding Bad1}'/></DataTemplate></ListBox.ItemTemplate></ListBox>
            <DataGrid ItemsSource='{Binding Items}'><DataGrid.Columns><DataGridTextColumn Header='{Binding Unknown}' Binding='{Binding Bad2}'/>
              <DataGridTemplateColumn><DataGridTemplateColumn.CellTemplate><DataTemplate><TextBlock Text='{Binding Bad3}'/></DataTemplate></DataGridTemplateColumn.CellTemplate></DataGridTemplateColumn></DataGrid.Columns></DataGrid>
            <TreeView ItemsSource='{Binding Items}'><TreeView.Resources><HierarchicalDataTemplate DataType='{x:Type vm:Item}' ItemsSource='{Binding Children}'><TextBlock Text='{Binding Bad4}'/></HierarchicalDataTemplate></TreeView.Resources></TreeView>
            """, vm).Count(f => f.StartsWith("WBL001: Item has no property 'Bad")));
    }

    [Fact]
    public void TemplatesOfUnknownContentAreSkipped() =>
        Assert.DoesNotContain(Scan("""
            <Window.Resources><Style TargetType='Button'><Setter Property='Tag' Value='{Binding Nope}'/></Style><DataTemplate x:Key='a'><TextBlock Text='{Binding Nope}'/></DataTemplate></Window.Resources>
            <ContentControl Content='{Binding}'><ContentControl.ContentTemplate><DataTemplate><TextBlock Text='{Binding Nope}'/></DataTemplate></ContentControl.ContentTemplate></ContentControl>
            """.ReplaceLineEndings(" "), "public class Vm { }"), f => f.Contains("Nope"));

    [Fact]
    public void ViewGetsTheContextOfItsDataTemplate()
    {
        Write("Child.xaml", $"<UserControl x:Class=\"App.Child\" {Namespaces}><TextBlock Text=\"{{Binding Wrong}}\"/></UserControl>");
        Write("Child.xaml.cs", "namespace App; public partial class Child { }");
        var found = Scan("<Window.Resources><DataTemplate DataType='{x:Type vm:Item}'><vm:Child/></DataTemplate></Window.Resources>",
            "public class Vm { } public class Item { public int Id { get; } }");
        Assert.Equal(["WBL001: Item has no property 'Wrong'."], found);
    }

    [Fact]
    public void InjectedViewModelBeatsTheDesignTimeOne()
    {
        Write("Main.xaml", $"<Window x:Class=\"App.Main\" {Namespaces} d:DataContext=\"{{d:DesignInstance vm:Main}}\"><TextBlock Text=\"{{Binding Name}}\"/><TextBlock Text=\"{{Binding Nam}}\"/></Window>");
        Write("Main.xaml.cs", "namespace App; public partial class Main { public Main(Vm vm) { DataContext = vm; } } public class Vm { public int Name { get; } }");
        Assert.Equal("Vm has no property 'Nam'. Did you mean 'Name'?", Assert.Single(Run().Findings).Message);
    }

    [Fact]
    public void WindowAsItsOwnContextKnowsWpfProperties() =>
        Assert.Equal(["WBL001: Main has no property 'Titel'. Did you mean 'Title'?"],
            Scan("<TextBlock Text='{Binding Title}'/><TextBlock Text='{Binding Titel}'/>", "public class Vm { }", "DataContext = this;"));

    [Fact]
    public void DependencyPropertiesAreFoundByTheirRegisteredName()
    {
        Write("Extra.cs", """
            using System.Windows; namespace App;
            public partial class Main {
                private static readonly DependencyProperty NoteProperty = DependencyProperty.Register("Note", typeof(string), typeof(Main));
                private static readonly DependencyProperty HintProperty = DependencyProperty.Register("Hint", typeof(string), typeof(Main));
                internal string Hint => (string)GetValue(HintProperty);
            }
            """);
        Assert.Empty(Scan("<TextBox Text='{Binding Note}'/><TextBox Text='{Binding Hint}'/>", "public class Vm { }", "DataContext = this;"));
    }

    [Theory]
    [InlineData("<ControlTemplate TargetType='vm:Dial'>{0}</ControlTemplate>", 1)]
    [InlineData("<Style TargetType='vm:Dial'><Setter Property='Template'><Setter.Value><ControlTemplate>{0}</ControlTemplate></Setter.Value></Setter></Style>", 1)]
    [InlineData("<ControlTemplate>{0}</ControlTemplate>", 0)]
    [InlineData("<ControlTemplate TargetType='vm:Dial'><ContentControl><ContentControl.ContentTemplate><DataTemplate>{0}</DataTemplate></ContentControl.ContentTemplate></ContentControl></ControlTemplate>", 0)]
    public void TemplatedParentIsTheTargetType(string template, int count)
    {
        const string code = "public class Vm { } public class Dial : System.Windows.Controls.Control { public int Angle { get; set; } }";
        string body = template.Replace("{0}", "<TextBlock Tag='{Binding Angle, RelativeSource={RelativeSource TemplatedParent}}' Text='{Binding Angel, RelativeSource={RelativeSource TemplatedParent}}'/>");
        var found = Scan($"<Window.Resources>{body}</Window.Resources>", code);
        Assert.Equal(count, found.Count);
        Assert.All(found, f => Assert.Equal("WBL001: Dial has no property 'Angel'. Did you mean 'Angle'?", f));
    }

    [Theory]
    [InlineData("<Style TargetType='Button'><Setter Property='Tag' Value='{Binding Contnt, RelativeSource={RelativeSource Self}}'/></Style>", 1)]
    [InlineData("<Style TargetType='Button'><Setter Property='Tag' Value='{Binding Content, RelativeSource={RelativeSource Self}}'/></Style>", 0)]
    [InlineData("<Style TargetType='Button'><Style.Triggers><DataTrigger Binding='{Binding Contnt, RelativeSource={RelativeSource Self}}' Value='1'/></Style.Triggers></Style>", 1)]
    [InlineData("<Style TargetType='ToolBar'><Setter Property='Tag' Value='{Binding OverflowMode, RelativeSource={RelativeSource Self}}'/></Style>", 0)]
    [InlineData("<Style TargetType='Control'><Setter Property='Tag' Value='{Binding Text, RelativeSource={RelativeSource Self}}'/></Style>", 0)]
    [InlineData("<Style><Setter Property='Tag' Value='{Binding Contnt, RelativeSource={RelativeSource Self}}'/></Style>", 0)]
    public void SelfInAStyleIsTheStyledControl(string style, int count) =>
        Assert.Equal(count, Scan($"<Window.Resources>{style}</Window.Resources>", "public class Vm { }").Count);

    [Fact]
    public void ProjectUsingsReachTheFilesOfTheProjectOnly()
    {
        Write("App.csproj", "<Project><ItemGroup><Using Include=\"Deep.Models\" /></ItemGroup></Project>");
        Write("Models.cs", "namespace Deep.Models { public class Base { public int Id { get; } } }");
        Assert.Equal(["WBL001: Vm has no property 'Idd'. Did you mean 'Id'?"], Scan("<TextBlock Text='{Binding Idd}'/>", "public class Vm : Base { }"));
    }

    [Fact]
    public void APortToAvaloniaDoesNotMixIn()
    {
        Write("Other.cs", "using Avalonia.Controls; namespace App { public class Vm : Panel { } }");
        Assert.Equal(["WBL001: Vm has no property 'Naem'. Did you mean 'Name'?"],
            Scan("<TextBlock Text='{Binding Naem}'/>", "public class Vm { public string Name { get; } }"));
    }

    [Fact]
    public void TwoClassesWithOneNameAreSkipped()
    {
        Write("Other.cs", "namespace App { public class Vm { public int Other { get; } } }");
        Assert.Empty(Scan("<TextBlock Text='{Binding Nope}'/>", "public class Vm { public string Name { get; } }"));
    }

    [Fact]
    public void PositionPointsAtTheBrokenStep()
    {
        Write("Main.xaml", $"<Window x:Class=\"App.Main\" {Namespaces}>\n  <TextBlock Text=\"{{Binding Path=Name.Lenght}}\"/>\n</Window>");
        Write("Main.xaml.cs", "namespace App; public partial class Main { public Main() { DataContext = new Vm(); } } public class Vm { public string Name { get; } }");
        var f = Assert.Single(Run().Findings);
        Assert.Equal((2, 39), (f.Line, f.Column));
    }

    [Theory]
    [InlineData("<!-- wpf-binding-lint-disable WBL001 -->\n<TextBlock Text='{Binding Nope}'/>", 0)]
    [InlineData("<TextBlock Text='{Binding Nope}'/> <!-- wpf-binding-lint-disable-line -->", 0)]
    [InlineData("<!-- wpf-binding-lint-disable WBL003 -->\n<TextBlock Text='{Binding Nope}'/>", 1)]
    public void FindingsCanBeSuppressed(string xaml, int count) =>
        Assert.Equal(count, Scan("\n" + xaml + "\n", "public class Vm { }").Count);

    [Fact]
    public void ExitCodeAndFormats()
    {
        Scan("<TextBlock Text='{Binding Nope}'/>", "public class Vm { }");
        foreach (var format in new[] { "text", "json", "sarif" })
        {
            var output = new StringWriter();
            Assert.Equal(1, Program.Run([_dir, "--format", format], output));
            Assert.Contains("WBL001", output.ToString());
        }
        Assert.Equal(0, Program.Run([_dir, "--ignore", "WBL001"], TextWriter.Null));
        Assert.Equal(0, Program.Run([_dir, "--fail-on", "none"], TextWriter.Null));
    }

    /// <summary>GitHub looks a file up from the root of the repository, whatever folder is scanned.</summary>
    [Theory]
    [InlineData("src/My App", "json", "\"src/My App/Main.xaml\"")]
    [InlineData("src/My App/Main.xaml", "json", "\"src/My App/Main.xaml\"")]
    [InlineData("src/My App", "sarif", "\"src/My%20App/Main.xaml\"")]
    [InlineData("src/My App", "github", "::error file=src/My App/Main.xaml,line=")]
    [InlineData("src/My App", "text", "src/My App/Main.xaml:")]
    [InlineData(".", "json", "\"src/My App/Main.xaml\"")]
    public void PathsStartAtTheCurrentFolder(string path, string format, string expected)
    {
        Write("src/My App/Main.xaml", $"<Window x:Class=\"App.Main\" {Namespaces}><TextBlock Text=\"{{Binding Nope}}\"/></Window>");
        Write("src/My App/Main.xaml.cs", "namespace App; public partial class Main { public Main() { DataContext = new Vm(); } } public class Vm { }");
        string before = Environment.CurrentDirectory;
        try
        {
            Environment.CurrentDirectory = _dir;
            var output = new StringWriter();
            Assert.Equal(1, Program.Run([path, "--format", format], output));
            Assert.Contains(expected, output.ToString());
        }
        finally
        {
            Environment.CurrentDirectory = before;
        }
    }

    [Fact]
    public void PathsStartAtTheScannedFolderWhenItIsSomewhereElse()
    {
        Write("src/My App/Main.xaml", $"<Window x:Class=\"App.Main\" {Namespaces}><TextBlock Text=\"{{Binding Nope}}\"/></Window>");
        Write("src/My App/Main.xaml.cs", "namespace App; public partial class Main { public Main() { DataContext = new Vm(); } } public class Vm { }");
        var output = new StringWriter();
        Program.Run([Path.Combine(_dir, "src"), "--format", "json"], output);
        Assert.Contains("\"My App/Main.xaml\"", output.ToString());
    }

    [Fact]
    public void GitHubAnnotationsAreEscaped() =>
        Assert.Equal("::warning file=a%2Cb%3A%25.xaml,line=2,col=3,title=WBL001::50%25 of%0Ait: a, b" + Environment.NewLine,
            Report.GitHub([new Finding(Rules.MissingProperty with { Severity = Severity.Warning }, "/r/a,b:%.xaml", 2, 3, "50% of\nit: a, b")], "/r"));
}
