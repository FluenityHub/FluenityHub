using System.Diagnostics;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace FluenityHub_WinUIHost.Services;

internal sealed class UnityCliCommandCatalog
{
    private sealed record Option(string Name, string[] Aliases, bool HasValue, bool Variadic);
    private sealed class Node(string[] path)
    {
        internal readonly string[] Path = path;
        internal readonly HashSet<string> Names = new(StringComparer.OrdinalIgnoreCase);
        internal readonly Dictionary<string, Option> Options = new(StringComparer.Ordinal);
        internal readonly List<Node> Children = [];
        internal bool HelpRead;
        internal bool AllowsPositionals;
    }
    private sealed record Cache(string Fingerprint, UnityCliCommandCatalog Catalog);
    private static readonly SemaphoreSlim CacheGate = new(1, 1);
    private static Cache? _cache;
    private readonly SemaphoreSlim _resolutionGate = new(1, 1);
    private readonly string _executable;
    private readonly Node _root = new([]);

    private UnityCliCommandCatalog(string executable) => _executable = executable;
    private static string Key(string value) => string.Concat(value.Where(char.IsLetterOrDigit)).ToLowerInvariant();
    private static string OptionKey(string value) => value.StartsWith("--", StringComparison.Ordinal) ? "--" + Key(value) : value;

    private static void AddOption(Node node, Option option)
    {
        foreach (var alias in option.Aliases)
        {
            var key = OptionKey(alias);
            if (node.Options.TryGetValue(key, out var existing)
                && !existing.Aliases.Intersect(option.Aliases, StringComparer.Ordinal).Any())
                throw Unsupported("ambiguous option metadata");
            node.Options[key] = option;
        }
    }

    internal static async Task ApplyAsync(ProcessStartInfo startInfo, CancellationToken cancellationToken)
    {
        var catalog = await GetAsync(startInfo.FileName, cancellationToken);
        var resolved = await catalog.ResolveAsync(startInfo.ArgumentList.ToArray(), cancellationToken);
        startInfo.ArgumentList.Clear();
        foreach (var argument in resolved) startInfo.ArgumentList.Add(argument);
    }

    internal static async Task<UnityCliCommandCatalog> GetAsync(string executable, CancellationToken cancellationToken)
    {
        var file = new FileInfo(executable);
        var fingerprint = $"{file.FullName}|{file.Length}|{file.LastWriteTimeUtc.Ticks}";
        var cached = _cache;
        if (cached?.Fingerprint == fingerprint) return cached.Catalog;
        await CacheGate.WaitAsync(cancellationToken);
        try
        {
            if (_cache?.Fingerprint == fingerprint) return _cache.Catalog;
            var catalog = new UnityCliCommandCatalog(file.FullName);
            await catalog.ReadHelpAsync(catalog._root, cancellationToken);
            var manifestCommand = catalog.Child(catalog._root, "commands");
            if (manifestCommand is not null)
            {
                var result = await UnityCliCompatibilityService.RunProbeAsync(file.FullName,
                    ["--format", "json", "--non-interactive", "--no-log-proxy", .. manifestCommand.Path], cancellationToken, 4 * 1024 * 1024);
                if (result.ExitCode == 0)
                {
                    try { catalog.ReadManifest(result.Output); }
                    catch (Exception ex) when (ex is JsonException or InvalidDataException)
                    {
                        // Help remains an independently verified discovery source.
                        Trace.TraceInformation("Unity CLI command discovery is using local help.");
                    }
                }
            }
            _cache = new(fingerprint, catalog);
            return catalog;
        }
        finally { CacheGate.Release(); }
    }

    private Node? Child(Node parent, string name)
    {
        var matches = parent.Children.Where(child => child.Names.Any(alias => Key(alias) == Key(name))).ToArray();
        if (matches.Length > 1) throw Unsupported("ambiguous command metadata");
        return matches.SingleOrDefault();
    }

    private static InvalidDataException Unsupported(string reason)
        => new($"Unity CLI interface could not be resolved: {reason}. FluenityHub will not guess or run a different operation.");

    internal async Task<string[]> ResolveAsync(IReadOnlyList<string> arguments, CancellationToken cancellationToken)
    {
        await _resolutionGate.WaitAsync(cancellationToken);
        try
        {
            var output = new List<string>();
            var index = 0;
            while (index < arguments.Count && arguments[index].StartsWith('-'))
                index = await AddOptionAsync(_root, arguments, output, index, cancellationToken);
            var isUpgrade = index + 1 < arguments.Count && arguments[index] == "projects" && arguments[index + 1] == "upgrade";
            var node = _root;
            while (index < arguments.Count && !arguments[index].StartsWith('-'))
            {
                var child = Child(node, arguments[index]);
                if (child is null && !node.HelpRead)
                {
                    await ReadHelpAsync(node, cancellationToken);
                    child = Child(node, arguments[index]);
                }
                if (child is null)
                {
                    if (node == _root) throw Unsupported("the requested command is not advertised");
                    break;
                }
                node = child;
                index++;
            }
            if (node != _root && (index == arguments.Count || arguments[index].StartsWith('-'))
                && Child(node, "list") is { } listing) node = listing;
            if (isUpgrade)
            {
                // A parent command can accept arbitrary project names. Never mistake one for an upgrade command.
                if (node.Path.Length != 2) throw Unsupported("the project upgrade command is unavailable");
                if (!node.AllowsPositionals && !node.HelpRead) await ReadHelpAsync(node, cancellationToken);
                if (!node.AllowsPositionals) throw Unsupported("the upgrade command no longer takes a project path");
                foreach (var name in new[] { "--to", "--yes", "--no-cloud", "--cloud", "--cloud-project", "--cloud-org", "--coppa" })
                {
                    var option = await FindOptionAsync(node, name, cancellationToken);
                    var expectsValue = name is "--to" or "--cloud-project" or "--cloud-org" or "--coppa";
                    if (option.HasValue != expectsValue || option.Variadic)
                        throw Unsupported($"the upgrade option '{name}' changed its argument format");
                }
            }
            output.AddRange(node.Path);
            while (index < arguments.Count)
            {
                if (arguments[index] == "--") { output.AddRange(arguments.Skip(index)); break; }
                if (arguments[index].StartsWith('-')) index = await AddOptionAsync(node, arguments, output, index, cancellationToken);
                else
                {
                    if (!node.AllowsPositionals) throw Unsupported("the command's argument shape changed");
                    output.Add(arguments[index++]);
                }
            }
            return output.ToArray();
        }
        finally { _resolutionGate.Release(); }
    }

    internal async Task VerifyOperationAsync(string[] operation, string[] options, CancellationToken cancellationToken)
    {
        var resolved = await ResolveAsync(operation, cancellationToken);
        var node = _root;
        foreach (var word in resolved) node = Child(node, word) ?? throw Unsupported("a command changed during discovery");
        foreach (var option in options) _ = await FindOptionAsync(node, option, cancellationToken);
    }

    private async Task<int> AddOptionAsync(Node node, IReadOnlyList<string> input, List<string> output, int index, CancellationToken cancellationToken)
    {
        var spelling = input[index];
        var equals = spelling.IndexOf('=');
        var name = equals < 0 ? spelling : spelling[..equals];
        var option = await FindOptionAsync(node, name, cancellationToken);
        var actual = option.Aliases.Contains(name, StringComparer.Ordinal) ? name : option.Name;
        output.Add(equals < 0 ? actual : actual + spelling[equals..]);
        index++;
        if (equals < 0 && option.HasValue)
        {
            if (index == input.Count) throw Unsupported($"the required option '{spelling}' has no value");
            output.Add(input[index++]);
            while (option.Variadic && index < input.Count && !input[index].StartsWith('-')) output.Add(input[index++]);
        }
        return index;
    }

    private async Task<Option> FindOptionAsync(Node node, string spelling, CancellationToken cancellationToken)
    {
        if (node.Options.TryGetValue(OptionKey(spelling), out var option)) return option;
        if (!node.HelpRead) await ReadHelpAsync(node, cancellationToken);
        if (node.Options.TryGetValue(OptionKey(spelling), out option)) return option;
        if (_root.Options.TryGetValue(OptionKey(spelling), out option)) return option;
        throw Unsupported($"the required option '{spelling}' is not advertised");
    }

    private async Task ReadHelpAsync(Node node, CancellationToken cancellationToken)
    {
        var result = await UnityCliCompatibilityService.RunProbeAsync(_executable, [.. node.Path, "--help"], cancellationToken);
        if (result.ExitCode != 0 || !UnityCliCompatibilityService.MatchesHelp(result.Output, node.Path, []))
            throw Unsupported("local command help is unavailable");
        var usage = result.Output.Split('\n').First(line => line.StartsWith("Usage:", StringComparison.OrdinalIgnoreCase));
        node.AllowsPositionals = Regex.IsMatch(usage, @"<(?!command>)[^>]+>|\[(?!(?:options|command)\])[^\]]+\]", RegexOptions.CultureInvariant);
        var commandPattern = new Regex(@"^\s{2}(?<names>[A-Za-z][\w.|-]*)(?:\s+\[[^\]]+\]|\s+<[^>]+>)*\s{2,}\S", RegexOptions.CultureInvariant);
        foreach (var line in result.Output.Split('\n'))
        {
            var trimmed = line.Trim();
            if (trimmed.StartsWith('-'))
            {
                var column = Regex.Split(trimmed, @"\s{2,}")[0];
                var aliases = Regex.Matches(column, @"(?<![\w-])-{1,2}[A-Za-z][\w-]*").Select(match => match.Value).ToArray();
                if (aliases.Length == 0) continue;
                var option = new Option(aliases.FirstOrDefault(alias => alias.StartsWith("--", StringComparison.Ordinal)) ?? aliases[0], aliases,
                    column.Contains('<') || column.Contains('['), column.Contains("...", StringComparison.Ordinal));
                AddOption(node, option);
            }
            var command = commandPattern.Match(line);
            if (!command.Success) continue;
            var names = command.Groups["names"].Value.Split('|');
            var child = Child(node, names[0]) ?? new Node([.. node.Path, names[0]]);
            foreach (var name in names) child.Names.Add(name);
            if (!node.Children.Contains(child)) node.Children.Add(child);
        }
        node.HelpRead = true;
    }

    private void ReadManifest(string output)
    {
        using var document = JsonDocument.Parse(output);
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("success", out var success) || success.ValueKind != JsonValueKind.True
            || !root.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Object
            || !data.TryGetProperty("commands", out var commands) || commands.ValueKind != JsonValueKind.Array)
            throw new InvalidDataException("Unrecognized Unity CLI command manifest.");
        var nodes = 0;
        var discovered = ReadNodes(commands, [], 0, ref nodes);
        _root.Children.Clear();
        _root.Children.AddRange(discovered);
    }

    private static List<Node> ReadNodes(JsonElement commands, string[] parentPath, int depth, ref int count)
    {
        if (depth > 16) throw new InvalidDataException("Unity CLI command metadata is too deeply nested.");
        var result = new List<Node>();
        foreach (var entry in commands.EnumerateArray())
        {
            if (++count > 2048 || entry.ValueKind != JsonValueKind.Object
                || !entry.TryGetProperty("name", out var name) || name.ValueKind != JsonValueKind.String
                || name.GetString() is not { Length: > 0 } word
                || !Regex.IsMatch(word, "^[A-Za-z][A-Za-z0-9_.-]{0,127}$", RegexOptions.CultureInvariant))
                throw new InvalidDataException("Invalid Unity CLI command metadata.");
            var node = new Node([.. parentPath, word]);
            node.AllowsPositionals = entry.TryGetProperty("arguments", out var parameters)
                && parameters.ValueKind == JsonValueKind.Array && parameters.GetArrayLength() > 0;
            node.Names.Add(word);
            if (entry.TryGetProperty("aliases", out var aliases) && aliases.ValueKind == JsonValueKind.Array)
                foreach (var alias in aliases.EnumerateArray())
                    if (alias.ValueKind == JsonValueKind.String && alias.GetString() is { Length: > 0 } value
                        && Regex.IsMatch(value, "^[A-Za-z][A-Za-z0-9_.-]{0,127}$", RegexOptions.CultureInvariant)) node.Names.Add(value);
            foreach (var field in new[] { "globalOptions", "options" })
            {
                if (!entry.TryGetProperty(field, out var options) || options.ValueKind != JsonValueKind.Array) continue;
                if (options.GetArrayLength() > 256) throw new InvalidDataException("Excessive Unity CLI option metadata.");
                foreach (var item in options.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.Object) continue;
                    var spellings = new[] { "long", "short" }.Select(key => item.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null)
                        .Where(value => !string.IsNullOrWhiteSpace(value)).OfType<string>().ToArray();
                    if (spellings.Length == 0) continue;
                    var placeholder = item.TryGetProperty("valuePlaceholder", out var argument) && argument.ValueKind == JsonValueKind.String ? argument.GetString() : null;
                    var option = new Option(spellings[0], spellings, !string.IsNullOrWhiteSpace(placeholder), placeholder?.Contains("...", StringComparison.Ordinal) == true);
                    AddOption(node, option);
                }
            }
            if (entry.TryGetProperty("subcommands", out var children) && children.ValueKind == JsonValueKind.Array)
                node.Children.AddRange(ReadNodes(children, node.Path, depth + 1, ref count));
            result.Add(node);
        }
        return result;
    }
}
