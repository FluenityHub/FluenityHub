using System.Text.Json;
using System.Text.Json.Nodes;

var scenario = Environment.GetEnvironmentVariable("FLUENITY_CLI_FIXTURE_SCENARIO") ?? "valid";
var root = Environment.GetEnvironmentVariable("FLUENITY_CLI_FIXTURE_ROOT")
    ?? throw new InvalidOperationException("Isolated fixture directory required.");
Directory.CreateDirectory(root);
File.AppendAllText(Path.Combine(root, "commands.txt"), string.Join(' ', args) + Environment.NewLine);
File.AppendAllText(Path.Combine(root, "processes.txt"), Environment.ProcessId + Environment.NewLine);
var globalFlags = new[] { "--format", "--non-interactive", "--no-log-proxy", "--no-banner", "--version", "--verbose" };
var localFlags = new[] { "--yes", "--personal", "--serial", "--file", "--generate-request", "--accept-eula",
    "--editor-version", "--module", "--reinstall", "--force", "--no-child-modules", "--cm", "--retries",
    "--architecture", "--changeset", "--resume", "--dry-run", "--editor-path", "--build-target", "--args", "--installed", "--unset",
    "--to", "--no-cloud", "--cloud", "--cloud-project", "--cloud-org", "--coppa" };
var valued = new HashSet<string> { "--format", "--serial", "--file", "--generate-request", "--editor-version",
    "--module", "--retries", "--architecture", "--changeset", "--editor-path", "--build-target", "--args",
    "--to", "--cloud-project", "--cloud-org", "--coppa" };
var paths = new List<string> { "auth status", "auth login", "auth logout", "cloud orgs", "license activate",
    "license server status", "install-modules", "install", "uninstall", "open", "editors default", "editors add" };
if (scenario == "cloud-arity") valued.Add("--no-cloud");
if (scenario == "target-arity") valued.Remove("--to");
if (scenario != "no-manifest") paths.Add("commands");
if (scenario != "no-upgrade") paths.Add("projects upgrade");
if (scenario == "license-list") paths.Add("license list");
if (scenario == "removed-command") paths.Remove("auth login");
string Rename(string word) => scenario != "renamed" ? word : word switch
    { "auth" => "identity", "status" => "check", "login" => "signin", "logout" => "signout", _ => word };
JsonArray Options(string path, bool global)
{
    var values = new JsonArray();
    foreach (var flag in global ? globalFlags : localFlags)
    {
        if (scenario == "removed-option" && path == "license activate" && flag == "--accept-eula") continue;
        if (scenario == "no-local" && flag == "--no-cloud") continue;
        values.Add(new JsonObject { ["long"] = flag, ["short"] = flag == "--version" ? "-V" : flag == "--verbose" ? "-v" : null,
            ["valuePlaceholder"] = valued.Contains(flag) ? "value" : null });
    }
    return values;
}
var tree = new JsonArray();
foreach (var path in paths)
{
    var words = path.Split(' ');
    var children = tree;
    for (var i = 0; i < words.Length; i++)
    {
        var word = words[i];
        var actual = Rename(word);
        var node = children.OfType<JsonObject>().FirstOrDefault(value => (string?)value["name"] == actual);
        if (node is null)
        {
            var aliases = new JsonArray();
            if (actual != word) aliases.Add(word);
            var parameters = new JsonArray();
            if (words[0] is "open" or "install" or "uninstall" or "editors" || word == "upgrade" && scenario != "no-path")
                parameters.Add(new JsonObject { ["name"] = "value" });
            node = new JsonObject { ["name"] = actual, ["aliases"] = aliases, ["arguments"] = parameters,
                ["options"] = Options(string.Join(' ', words.Take(i + 1)), false), ["globalOptions"] = Options("", true), ["subcommands"] = new JsonArray() };
            children.Add(node);
        }
        children = (JsonArray)node["subcommands"]!;
    }
}
if (scenario == "ambiguous-command") tree.Add(new JsonObject { ["name"] = "identity", ["aliases"] = new JsonArray("auth") });
if (args.SequenceEqual(["--version"]))
{
    if (scenario == "overflow") Console.WriteLine(new string('x', 300000));
    else Console.WriteLine(scenario == "wrong-version" ? "9.0.0" : "1.3.0");
    return 0;
}
if (args.LastOrDefault() == "--help")
{
    if (scenario == "hang") await Task.Delay(Timeout.Infinite);
    var command = string.Join(' ', args[..^1]);
    var nodeChildren = tree;
    foreach (var word in args[..^1])
    {
        var node = nodeChildren.OfType<JsonObject>().FirstOrDefault(value => (string?)value["name"] == word);
        if (node is null) { Console.WriteLine("Usage: unity [options] [command]"); return 0; }
        nodeChildren = (JsonArray)node["subcommands"]!;
    }
    var positionals = command is "open" or "install" or "uninstall" || command.StartsWith("editors")
        || (command == "projects upgrade" && scenario != "no-path") ? " [value]" : "";
    Console.WriteLine($"Usage: unity {command} [options]{positionals}");
    foreach (var option in Options(command, true).Concat(command.Length == 0 ? [] : Options(command, false)))
    {
        var flag = (string)option!["long"]!;
        var shortName = (string?)option["short"];
        Console.WriteLine("  " + (shortName is null ? "" : shortName + ", ") + flag + (valued.Contains(flag) ? " <value>" : "") + "  Fixture option");
    }
    foreach (var child in nodeChildren.OfType<JsonObject>()) Console.WriteLine("  " + (string)child["name"]! + "  Fixture command");
    return 0;
}
if (args.LastOrDefault() == "commands")
{
    Console.WriteLine(scenario == "manifest-invalid" ? "{}" : new JsonObject { ["success"] = true, ["data"] = new JsonObject { ["commands"] = tree } }.ToJsonString());
    return 0;
}
if (args.TakeLast(2).SequenceEqual(["auth", "status"]) || args.TakeLast(2).SequenceEqual(["identity", "check"]))
{
    if (scenario == "bad-json") { Console.WriteLine("not a response"); return 0; }
    if (scenario is "signed-out" or "offline")
    {
        Console.WriteLine(JsonSerializer.Serialize(new { success = false, errors = new[] { new { code = scenario == "signed-out" ? "NOT_SIGNED_IN" : "NETWORK_ERROR", message = "Fixture failure" } } }));
        return scenario == "signed-out" ? 3 : 7;
    }
    if (scenario == "new-schema") { Console.WriteLine("{\"success\":true,\"data\":{\"authenticated\":true}}"); return 0; }
    Console.WriteLine(JsonSerializer.Serialize(new { success = true, data = new { loggedIn = true, sessionState = scenario == "unknown-session" ? "future-state" : "fresh" } }));
    return 0;
}
Console.WriteLine("{\"success\":false,\"errors\":[{\"code\":\"INVALID_COMMAND_ARGS\",\"message\":\"Only read-only fixture probes are permitted\"}]}");
return 2;
