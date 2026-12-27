using System.Reflection;
using System.Text.Json;

namespace WpfBindingLint;

public static class Program
{
    private const string Usage = """
        wpf-binding-lint: finds broken WPF bindings without running the app.

        Usage: wpf-binding-lint [path] [options]

          path                   Folder, solution folder or single file (default: current folder)
          -f, --format <fmt>     text (default), json or sarif
          -o, --output <file>    Write the report to a file instead of the console
              --ignore <ids>     Comma-separated rules to skip, e.g. WBL002,WBL003
              --fail-on <level>  error (default), warning, info or none: the exit code is 1 when a finding
                                 at this level or above is found
              --rules            List the rules
          -h, --help             Show this help
          -v, --version          Show the version

        Suppress a finding with a comment on the same line, or the line above:
          <!-- wpf-binding-lint-disable-line WBL001 -->      <!-- wpf-binding-lint-disable WBL001 -->
        """;

    public static int Main(string[] args)
    {
        try
        {
            return Run(args, Console.Out);
        }
        catch (ArgumentException e)
        {
            Console.Error.WriteLine($"wpf-binding-lint: {e.Message}");
            return 2;
        }
        catch (FormatException e)
        {
            Console.Error.WriteLine($"wpf-binding-lint: {e.Message}");
            return 2;
        }
    }

    public static int Run(string[] args, TextWriter stdout)
    {
        string path = ".";
        string format = "text";
        string? output = null;
        var ignored = new List<string>();
        Severity? failOn = Severity.Error;

        for (int i = 0; i < args.Length; i++)
        {
            string Next() => i + 1 < args.Length ? args[++i] : throw new ArgumentException($"{args[i]} needs a value.");
            switch (args[i])
            {
                case "-h" or "--help" or "/?":
                    stdout.WriteLine(Usage);
                    return 0;
                case "-v" or "--version":
                    stdout.WriteLine(Version);
                    return 0;
                case "--rules":
                    foreach (var r in Rules.All)
                        stdout.WriteLine($"{r.Id}  {r.Severity,-7}  {r.Title}");
                    return 0;
                case "-f" or "--format":
                    format = Next().ToLowerInvariant();
                    if (format is not ("text" or "json" or "sarif"))
                        throw new ArgumentException($"Unknown format '{format}'. Use text, json or sarif.");
                    break;
                case "-o" or "--output":
                    output = Next();
                    break;
                case "--ignore":
                    ignored.AddRange(Next().Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
                    break;
                case "--fail-on":
                    failOn = Next().ToLowerInvariant() switch
                    {
                        "error" => Severity.Error,
                        "warning" => Severity.Warning,
                        "info" => Severity.Info,
                        "none" => null,
                        var v => throw new ArgumentException($"Unknown --fail-on level '{v}'."),
                    };
                    break;
                default:
                    if (args[i].StartsWith('-'))
                        throw new ArgumentException($"Unknown option '{args[i]}'. See --help.");
                    path = args[i];
                    break;
            }
        }

        if (!Directory.Exists(path) && !File.Exists(path))
            throw new ArgumentException($"'{path}' does not exist.");

        var result = new Scanner(ignored).Scan(path);
        var findings = result.Findings;
        var baseDir = Directory.Exists(path) ? Path.GetFullPath(path) : Path.GetDirectoryName(Path.GetFullPath(path))!;

        string report = format switch
        {
            "json" => Report.Json(result, baseDir),
            "sarif" => Report.Sarif(findings, baseDir),
            _ => Report.Text(result, baseDir, output == null && !Console.IsOutputRedirected && Environment.GetEnvironmentVariable("NO_COLOR") == null),
        };

        if (output != null)
            File.WriteAllText(output, report);
        else
            stdout.Write(report);

        return failOn is { } level && findings.Any(f => f.Rule.Severity >= level) ? 1 : 0;
    }

    public static string Version =>
        typeof(Program).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+')[0] ?? "0.0.0";
}

internal static class Report
{
    private static string Rel(string file, string baseDir) =>
        Path.GetRelativePath(baseDir, file).Replace('\\', '/');

    public static string Text(ScanResult result, string baseDir, bool color)
    {
        var findings = result.Findings;
        string C(string text, string code) => color ? $"\u001b[{code}m{text}\u001b[0m" : text;
        var sb = new System.Text.StringBuilder();

        foreach (var f in findings)
        {
            var (label, code) = f.Rule.Severity switch
            {
                Severity.Error => ("error  ", "31"),
                Severity.Warning => ("warning", "33"),
                _ => ("info   ", "36"),
            };
            sb.Append(C($"{Rel(f.File, baseDir)}:{f.Line}:{f.Column}", "1")).Append("  ")
              .Append(C(label, code)).Append("  ")
              .Append(C(f.Rule.Id, "2")).Append("  ")
              .AppendLine(f.Message);
        }

        if (findings.Count > 0)
        {
            sb.AppendLine();
            foreach (var rule in findings.Select(f => f.Rule).Distinct().OrderBy(r => r.Id))
                sb.Append(C($"{rule.Id} {rule.Title}", "1")).AppendLine().Append("  ").AppendLine(rule.Help);
            sb.AppendLine();
        }

        string coverage = $"{result.Checked} of {result.Bindings} bindings checked in {result.XamlFiles} XAML files";
        string summary = findings.Count == 0 ? $"No broken bindings found, {coverage}." : $"{findings.Count} broken binding(s), {coverage}.";
        sb.AppendLine(C(summary, findings.Count == 0 ? "32" : "31"));
        if (result.Checked < result.Bindings)
            sb.AppendLine("The others are skipped because the type of their source is not known from the code.");
        if (result.Checked < result.Bindings && result.NotRestored)
            sb.AppendLine("Some projects have NuGet packages that are not restored. Run 'dotnet restore' first to check more.");
        return sb.ToString();
    }

    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    public static string Json(ScanResult result, string baseDir) =>
        JsonSerializer.Serialize(new
        {
            xamlFiles = result.XamlFiles,
            bindings = result.Bindings,
            @checked = result.Checked,
            packageLibraries = result.PackageLibraries,
            notRestored = result.NotRestored,
            findings = result.Findings.Select(f => new
            {
                rule = f.Rule.Id,
                severity = f.Rule.Severity.ToString().ToLowerInvariant(),
                file = Rel(f.File, baseDir),
                line = f.Line,
                column = f.Column,
                message = f.Message,
            }),
        }, JsonOptions) + Environment.NewLine;

    /// <summary>SARIF 2.1.0, for GitHub code scanning and other viewers.</summary>
    public static string Sarif(List<Finding> findings, string baseDir) =>
        JsonSerializer.Serialize(new Dictionary<string, object>
        {
            ["$schema"] = "https://json.schemastore.org/sarif-2.1.0.json",
            ["version"] = "2.1.0",
            ["runs"] = new[]
            {
                new
                {
                    tool = new
                    {
                        driver = new
                        {
                            name = "wpf-binding-lint",
                            version = Program.Version,
                            informationUri = "https://github.com/furkiak/wpf-binding-lint",
                            rules = Rules.All.Select(r => new
                            {
                                id = r.Id,
                                name = r.Title,
                                shortDescription = new { text = r.Title },
                                fullDescription = new { text = r.Help },
                                helpUri = $"https://github.com/furkiak/wpf-binding-lint#{r.Id.ToLowerInvariant()}",
                                defaultConfiguration = new { level = Level(r.Severity) },
                            }),
                        },
                    },
                    results = findings.Select(f => new
                    {
                        ruleId = f.Rule.Id,
                        level = Level(f.Rule.Severity),
                        message = new { text = f.Message },
                        locations = new[]
                        {
                            new
                            {
                                physicalLocation = new
                                {
                                    artifactLocation = new { uri = Rel(f.File, baseDir) },
                                    region = new { startLine = f.Line, startColumn = f.Column },
                                },
                            },
                        },
                    }),
                },
            },
        }, JsonOptions) + Environment.NewLine;

    private static string Level(Severity s) => s switch
    {
        Severity.Error => "error",
        Severity.Warning => "warning",
        _ => "note",
    };
}
