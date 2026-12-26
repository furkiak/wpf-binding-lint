# wpf-binding-lint

**Finds broken WPF bindings before you run the app.**

A typo in a binding does not fail the build and does not crash the app. The control just stays empty, and the only trace is a line in the debug output that nobody reads. `wpf-binding-lint` reads your XAML and C# and points at the line.

```
$ wpf-binding-lint samples
BrokenApp/MainWindow.xaml:6:44   error  WBL001  Customer has no property 'FulName'. Did you mean 'FullName'?
BrokenApp/MainWindow.xaml:7:44   error  WBL002  'Email' is an internal property of Customer; WPF binds to public properties only.
BrokenApp/MainWindow.xaml:8:35   error  WBL002  'status' is a field of MainViewModel; WPF binds to public properties only.
BrokenApp/MainWindow.xaml:9:69   error  WBL001  ItemCollection has no property 'Cuont'. Did you mean 'Count'?
BrokenApp/MainWindow.xaml:10:47  error  WBL001  MainViewModel has no property 'Totl'. Did you mean 'Total'?
BrokenApp/MainWindow.xaml:16:51  error  WBL001  Order has no property 'Amuont'. Did you mean 'Amount'?
BrokenApp/TotalView.xaml:10:33   error  WBL003  TextBox.Text binds two-way by default, but MainViewModel.Total has no public setter: this throws at run time.

7 broken binding(s), 12 of 12 bindings checked in 3 XAML files.
```

That sample builds with 0 warnings. Run `BrokenApp trace` and WPF itself reports the same seven.

## Install

```
dotnet tool install -g wpf-binding-lint
```

Needs the .NET 8 SDK or newer. It only reads files: nothing is built, and WPF does not have to be installed.

## Usage

```
wpf-binding-lint                                # the current folder, recursively
wpf-binding-lint src/MyApp                      # a folder or a single .xaml file
wpf-binding-lint --format sarif -o wbl.sarif    # SARIF for GitHub code scanning; also json
wpf-binding-lint --ignore WBL003                # skip rules
```

The exit code is 1 when something is found, so it can fail a CI build. Suppress one finding with a comment on the line above:

```xml
<!-- wpf-binding-lint-disable WBL001 -->
<TextBlock Text="{Binding AddedByAPlugin}" />
```

### GitHub Actions

```yaml
- uses: furkiak/wpf-binding-lint@main
  with:
    path: .
```

## Rules

| Rule | What it finds |
|------|---------------|
| <a id="wbl001"></a>WBL001 | The path names a property that does not exist on the source type. |
| <a id="wbl002"></a>WBL002 | The path names a field, a method, or a property that is not public. |
| <a id="wbl003"></a>WBL003 | A two-way binding to a property without a public setter, which throws when the window opens. |

## How it knows the DataContext

- `DataContext = ...` in the code-behind, including a view model that comes in through the constructor
- `DataContext` in XAML, and `d:DataContext="{d:DesignInstance ...}"`
- `DataTemplate DataType`, and the views used inside such a template
- `ItemTemplate`, `DataGrid.Columns` and the like, from the type of `ItemsSource`
- `ElementName`, `RelativeSource Self` and `AncestorType`

`[ObservableProperty]` and `[RelayCommand]` of the MVVM Toolkit are understood.

**When it does not know the type, it says nothing.** The last line always tells how many bindings were checked. Those it skips have a source only known at run time, or a type from a NuGet package: packages are not read yet.

On eleven open source WPF code bases it checked 6,597 of 18,394 bindings and reported 9. All nine are in [WolvenKit](https://github.com/WolvenKit/WolvenKit), and each was compared with the source by hand.

## License

MIT
