# wpf-binding-lint

**Finds broken WPF bindings before you run the app.**

[![CI](https://github.com/furkiak/wpf-binding-lint/actions/workflows/ci.yml/badge.svg)](https://github.com/furkiak/wpf-binding-lint/actions/workflows/ci.yml)

A typo in a binding does not fail the build and does not crash the app. The control just stays empty, and the only trace is a line in the debug output that nobody reads. `wpf-binding-lint` reads your XAML and C# and points at the line.

![A window whose labels stay empty, next to the output that names each broken binding](docs/demo.png)

The window on the left is the sample in this repository, running. It builds with 0 warnings. Start it with `BrokenApp trace` and WPF itself reports the same nine.

## Install

The package is not on NuGet yet. Until it is, build it from this repository:

```
git clone https://github.com/furkiak/wpf-binding-lint
cd wpf-binding-lint
dotnet pack src/WpfBindingLint -c Release -o nupkg
dotnet tool install -g wpf-binding-lint --add-source nupkg
```

The GitHub Action below needs none of this.

Needs the .NET 8 SDK or newer. It only reads files: nothing is built, and WPF does not have to be installed, so it also runs on Linux and macOS.

Run `dotnet restore` first if your view models or controls use NuGet packages. Their types are then known too; without it those bindings are skipped.

## Usage

```
wpf-binding-lint                                # the current folder, recursively
wpf-binding-lint src/MyApp                      # a folder or a single .xaml file
wpf-binding-lint --format sarif -o wbl.sarif    # SARIF for GitHub code scanning; also json and github
wpf-binding-lint --ignore WBL003                # skip rules
```

The exit code is 1 when something is found, so it can fail a CI build. Suppress one finding with a comment on the line above:

```xml
<!-- wpf-binding-lint-disable WBL001 -->
<TextBlock Text="{Binding AddedByAPlugin}" />
```

### GitHub Actions

```yaml
- run: dotnet restore   # optional: lets it read the types of your NuGet packages
- uses: furkiak/wpf-binding-lint@v0.3.0
  with:
    path: .
```

The findings show up as annotations on the pull request and, with `upload-sarif: true` and `security-events: write` permission, in the repository's code scanning tab. It runs on Linux and Windows runners.

## Rules

| Rule | What it finds |
|------|---------------|
| <a id="wbl001"></a>WBL001 | The path names a property that does not exist on the source type. |
| <a id="wbl002"></a>WBL002 | The path names a field, a method, or a property that is not public. |
| <a id="wbl003"></a>WBL003 | A two-way binding to a property without a public setter, which throws when the window opens. |
| <a id="wbl004"></a>WBL004 | `ElementName` that finds nothing: no element has that name, it is inside a template, or the binding is in a `ContextMenu` or `ToolTip`. |
| <a id="wbl005"></a>WBL005 | A binding on a `DataGrid` column, such as `Visibility` or `Header`. A column has no DataContext, so it never gets a value. |

## How it knows the DataContext

- `DataContext = ...` in the code-behind, including a view model that comes in through the constructor
- `DataContext` in XAML, and `d:DataContext="{d:DesignInstance ...}"`
- `DataTemplate DataType`, and the views used inside such a template
- `ItemTemplate`, `DataGrid.Columns` and the like, from the type of `ItemsSource`
- `ElementName`, and `RelativeSource` with `Self`, `AncestorType` or `TemplatedParent`, also in styles and control templates

`[ObservableProperty]` and `[RelayCommand]` of the MVVM Toolkit are understood.

A large code base takes a few seconds: WolvenKit, with 18,613 C# files and 144 XAML files, is scanned in 12 seconds on a desktop PC.

**When it does not know the type, it says nothing.** The last line always tells how many bindings were checked. Those it skips have a source only known at run time, or a type from a package that is not restored.

On eleven open source WPF code bases with their packages restored where that was possible, it checked 12,293 of 18,394 bindings (67%) and reported 22: 15 in [WolvenKit](https://github.com/WolvenKit/WolvenKit), four in [HandyControl](https://github.com/HandyOrg/HandyControl), two in the gallery app of [WPF UI](https://github.com/lepoco/wpfui) and one in the demo of [Material Design In XAML](https://github.com/MaterialDesignInXAML/MaterialDesignInXamlToolkit). Each was compared with the source by hand.

## License

MIT
