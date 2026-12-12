using System.Diagnostics;
using System.Reflection;
using System.Runtime.Loader;
using System.Security.Cryptography;
using System.Text.Json;

var app = Path.GetFullPath(args[0]);
var fixture = Path.GetFullPath(args[1]);
var artifacts = Path.GetFullPath(args[2]);
Directory.CreateDirectory(artifacts);
AssemblyLoadContext.Default.Resolving += (_, name) => File.Exists(Path.Combine(app, name.Name + ".dll"))
    ? AssemblyLoadContext.Default.LoadFromAssemblyPath(Path.Combine(app, name.Name + ".dll")) : null;
var host = AssemblyLoadContext.Default.LoadFromAssemblyPath(Path.Combine(app, "FluenityHub.dll"));
const BindingFlags Static = BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public;
Type Type(string name) => host.GetType("FluenityHub_WinUIHost.Services." + name, throwOnError: true)!;
object? Call(Type type, string method, params object?[] values) => type.GetMethod(method, Static)!.Invoke(null, values);
T Property<T>(object value, string name) => (T)value.GetType().GetProperty(name, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(value)!;
var count = 0;
void Check(bool value, string message) { if (!value) throw new Exception(message); count++; Console.WriteLine("PASS: " + message); }
void Reject(Action action, Type expected, string message)
{
    try { action(); throw new Exception("Expected failure: " + message); }
    catch (TargetInvocationException error) when (error.InnerException is not null
        && (expected.IsInstanceOfType(error.InnerException) || expected == typeof(IOException) && error.InnerException is UnauthorizedAccessException)) { Check(true, message); }
}
var compatibility = Type("UnityCliCompatibilityService");
var auth = Type("UnityCliAuthService");
var licensing = Type("UnityLicensingService");
var command = Type("UnityCliCommandService");
var storage = Type("UnityCliInstallationStorage");
var catalogType = Type("UnityCliCommandCatalog");
async Task<object> Catalog(string path)
{
    var task = (Task)Call(catalogType, "GetAsync", path, CancellationToken.None)!;
    await task;
    return task.GetType().GetProperty("Result")!.GetValue(task)!;
}
async Task<string[]> Resolve(object catalog, params string[] arguments)
{
    var task = (Task<string[]>)catalogType.GetMethod("ResolveAsync", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(catalog, [arguments, CancellationToken.None])!;
    return await task;
}
var stateType = Type("UnityCliToolService").GetNestedType("UnityCliState", BindingFlags.NonPublic)!;
object State(string version, string hash) => Activator.CreateInstance(stateType, [version, hash, "stable"])!;
string Hash(string path) => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)));
string NewRoot(string name) { var path = Path.Combine(artifacts, name + "-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(path); return path; }
object ParseAuth(int code, string json) => Call(auth, "ParseResult", "status", code, json, string.Empty)!;
object[] Licenses(string json)
{
    using var document = JsonDocument.Parse(json);
    return ((System.Collections.IEnumerable)Call(licensing, "ParseCliLicenses", document.RootElement)!).Cast<object>().ToArray();
}

Check((bool)Call(compatibility, "MatchesHelp", "Usage: unity auth login [options]\n  --format <value>", new[] { "auth", "login" }, new[] { "--format" })!, "Exact command and options are recognized");
Check(!(bool)Call(compatibility, "MatchesHelp", "Usage: unity [options]\n  --format <value>", new[] { "auth", "login" }, new[] { "--format" })!, "Root help cannot masquerade as a removed command");
Check(!(bool)Call(compatibility, "MatchesHelp", "Usage: unity auth login [options]\nDescription mentions --format", new[] { "auth", "login" }, new[] { "--format" })!, "Mentioning an option in prose does not pass validation");
Check((bool)Call(compatibility, "MatchesHelp", "Usage: unity license|licenses [options]", new[] { "license" }, Array.Empty<string>())!, "Command aliases remain compatible");
foreach (var state in new[] { "fresh", "valid", "stale", "expired", "unavailable", "unresolved", "none", "" })
{
    var json = JsonSerializer.Serialize(new { success = true, data = new { loggedIn = true, sessionState = state, extraFutureField = 17 } });
    Check((bool)Call(compatibility, "IsSupportedStatusOutput", 0, json)!, $"Known {state} session accepts additive fields");
}
foreach (var json in new[] { "{}", "[]", "{\"success\":\"true\",\"data\":{\"loggedIn\":true}}", "{\"success\":true,\"data\":{\"loggedIn\":\"yes\"}}", "{\"success\":true,\"data\":{\"authenticated\":true}}", "{\"success\":true,\"data\":{\"loggedIn\":true,\"sessionState\":\"future\"}}" })
    Check(!(bool)Call(compatibility, "IsSupportedStatusOutput", 0, json)!, "Unknown account schema fails the update gate");
var unknown = ParseAuth(0, "{\"success\":true,\"data\":{\"loggedIn\":true,\"sessionState\":\"future\"}}");
Check(Property<bool>(unknown, "IsCliAvailable") && !Property<bool>(unknown, "IsLoggedIn") && Property<string>(unknown, "SessionState") == "unavailable", "Unknown session state cannot fabricate sign-in or disable recovery");
var signedOut = ParseAuth(3, "{\"success\":false,\"errors\":[{\"code\":\"NOT_SIGNED_IN\"}]}");
Check(!Property<bool>(signedOut, "IsLoggedIn") && Property<string>(signedOut, "SessionState") == "none", "Explicit signed-out status is preserved");
var malformedCommand = Call(command, "Parse", 0, "{\"success\":\"true\",\"data\":[]}")!;
Check(!Property<bool>(malformedCommand, "Succeeded"), "Malformed success flags are not accepted");
var finalError = Call(command, "Parse", 6, "{\"success\":true,\"data\":[]}\n{\"success\":false,\"errors\":[{\"message\":\"Final failure\"}]}")!;
Check(!Property<bool>(finalError, "Succeeded") && Property<string>(finalError, "Message") == "Final failure", "Final error envelopes win over earlier output");
const string notice = """{"code":"OPEN_UPGRADE_WITH_PROJECTS_UPGRADE","remediation":{"command":"untrusted command","requiresUserApproval":true}}""";
foreach (var code in new[] { "PROJECT_UPGRADE_REQUIRED", "CLOUD_CHOICE_REQUIRED" })
{
    var failed = Call(command, "Parse", 2, JsonSerializer.Serialize(new { success = false, errors = new[] { new { code, message = "untrusted command" } } }))!;
    Check(Property<string>(failed, "ErrorCode") == code && Property<bool>(failed, "RequiresProjectUpgrade")
        && !Property<string>(failed, "Message").Contains("untrusted"), $"{code} routes to a decision instead of raw command text");
}
var noticeOnly = Call(command, "Parse", 2, "{\"success\":false,\"notifications\":[" + notice + "]}")!;
Check(Property<bool>(noticeOnly, "RequiresProjectUpgrade"), "Recognized upgrade notifications work without an error code");
var otherFailure = Call(command, "Parse", 3, "{\"success\":false,\"errors\":[{\"code\":\"NOT_SIGNED_IN\"}],\"notifications\":[" + notice + "]}")!;
Check(!Property<bool>(otherFailure, "RequiresProjectUpgrade"), "An unrelated error cannot trigger an upgrade");
var ordinaryOpen = Call(command, "Parse", 0, "{\"success\":true,\"data\":{\"launchedPid\":42},\"notifications\":[" + notice + "]}")!;
Check(!Property<bool>(ordinaryOpen, "RequiresProjectUpgrade") && Property<JsonElement>(ordinaryOpen, "Data").GetProperty("launchedPid").GetInt32() == 42,
    "Successful launches retain the Editor PID and never trigger another open");

var upgrade = Type("UnityProjectUpgrade");
bool NeedsUpgrade(string from, string to) => (bool)Call(upgrade, "CrossesCloudBoundary", from, to)!;
Check(NeedsUpgrade("6000.6.12f1", "6000.7.0f1") && NeedsUpgrade("2022.3.62f3", "6000.10.0b1"), "Upgrades onto 6.7 or later require confirmation");
Check(!NeedsUpgrade("6000.6.12f1", "6000.6.13f1") && !NeedsUpgrade("6000.7.0f1", "6000.7.0f1")
    && !NeedsUpgrade("6000.7.0f1", "6000.6.12f1"), "No new upgrade prompt for ordinary launches or downgrades");
var project = NewRoot("Sample project");
var settings = Directory.CreateDirectory(Path.Combine(project, "ProjectSettings")).FullName;
var versionFile = Path.Combine(settings, "ProjectVersion.txt");
var cloudFile = Path.Combine(settings, "ProjectSettings.asset");
File.WriteAllText(versionFile, "m_EditorVersion: 6000.6.12f1\n");
File.WriteAllText(cloudFile, "PlayerSettings:\n  cloudProjectId: \n");
object ReadUpgrade() => Call(upgrade, "Read", project, "6000.7.0f1", true)!;
string[] UpgradeArgs(object request, string mode, string org = "", string id = "")
{
    var choice = Activator.CreateInstance(Type("UpgradeChoice"), [Enum.Parse(Type("UpgradeCloudMode"), mode), org, id]);
    return (string[])upgrade.GetMethod("BuildArguments", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(request, [choice])!;
}
var local = ReadUpgrade();
var keepLocal = UpgradeArgs(local, "KeepCurrent");
Check(keepLocal.SequenceEqual(["projects", "upgrade", project, "--to", "6000.7.0f1", "--yes", "--no-cloud"]), "Local upgrade never creates a Cloud link");
var linkExisting = UpgradeArgs(local, "LinkExisting", "My Team", "Game & Tools");
Check(linkExisting.TakeLast(4).SequenceEqual(["--cloud-project", "Game & Tools", "--cloud-org", "My Team"]), "Existing Cloud names stay separate argument values");
var createCloud = UpgradeArgs(local, "Create", "My Team");
Check(createCloud.TakeLast(5).SequenceEqual(["--cloud", "--cloud-org", "My Team", "--coppa", "unspecified"]), "New Cloud projects require a deliberate organization choice");
Reject(() => UpgradeArgs(local, "LinkExisting", "My Team", "--cloud"), typeof(InvalidDataException), "Cloud values cannot inject options");
Reject(() => UpgradeArgs(local, "Create"), typeof(InvalidDataException), "Cannot silently pick a default organization");
File.WriteAllText(cloudFile, "PlayerSettings:\n  cloudProjectId: 28b6b8b0-bca3-46cf-a350-ef19272a6b16\n");
Reject(() => UpgradeArgs(local, "KeepCurrent"), typeof(InvalidDataException), "Link changes during confirmation invalidate consent");
var linked = ReadUpgrade();
Check(Property<string>(linked, "CloudProjectId").Length > 0 && UpgradeArgs(linked, "KeepCurrent").SequenceEqual(keepLocal), "Linked upgrades preserve the existing link");
Reject(() => UpgradeArgs(linked, "Create", "My Team"), typeof(InvalidDataException), "Cannot replace an existing link during upgrade");
File.WriteAllText(versionFile, "m_EditorVersion: 6000.6.13f1\n");
Reject(() => UpgradeArgs(linked, "KeepCurrent"), typeof(InvalidDataException), "Version changes invalidate consent");
Reject(() => Call(upgrade, "Read", project, "6000.7 --yes", false), typeof(InvalidDataException), "Only exact Editor releases are accepted");
File.WriteAllText(cloudFile, "PlayerSettings:\n  cloudProjectId: \n  cloudProjectId: different\n");
Reject(() => ReadUpgrade(), typeof(InvalidDataException), "Conflicting Cloud metadata cannot be mistaken for a local project");
File.Move(cloudFile, cloudFile + ".bak");
Reject(() => ReadUpgrade(), typeof(InvalidDataException), "Missing Cloud metadata cannot be mistaken for a local project");
const string rows = """[{"product":"Unity Personal","type":"Assigned","serial":"SECRET","accessToken":"SECRET","password":"SECRET"}]""";
Check(Licenses(rows).Length == 1 && Licenses("{\"items\":" + rows + ",\"newField\":true}").Length == 1, "Both license schemas accept additive fields");
Check(!Property<string>(Licenses(rows)[0], "Details").Contains("SECRET"), "License details do not expose sensitive fields");
Check(Licenses("[]").Length == 0 && Licenses("{\"items\":[]}").Length == 0, "Empty license lists remain valid");
Check(Licenses("{\"renamedLicenseCollection\":" + rows + "}").Length == 1, "A renamed unambiguous license-list container is discovered");
foreach (var bad in new[] { "null", "{}", "[null]", "[{}]", "[\"renamed schema\"]", "{\"items\":{}}", "{\"items\":[],\"other\":[]}" })
    Reject(() => Licenses(bad), typeof(InvalidDataException), "Unrecognized license entries cannot become a fake empty list");

async Task Validate(string scenario, Type? expected = null, CancellationToken cancellation = default)
{
    var root = NewRoot(scenario);
    foreach (var file in Directory.GetFiles(Path.GetDirectoryName(fixture)!)) File.Copy(file, Path.Combine(root, Path.GetFileName(file)));
    var isolatedFixture = Path.Combine(root, Path.GetFileName(fixture));
    Environment.SetEnvironmentVariable("FLUENITY_CLI_FIXTURE_ROOT", root);
    Environment.SetEnvironmentVariable("FLUENITY_CLI_FIXTURE_SCENARIO", scenario);
    try
    {
        await (Task)Call(compatibility, "ValidateAsync", isolatedFixture, "1.3.0", cancellation)!;
        if (expected is not null) throw new Exception("Incompatible candidate was accepted: " + scenario);
        Check(true, "Read-only compatibility probes pass: " + scenario);
        var catalog = await Catalog(isolatedFixture);
        foreach (var upgradeArgs in new[] { keepLocal, linkExisting, createCloud })
            Check((await Resolve(catalog, upgradeArgs)).SequenceEqual(upgradeArgs), $"Upgrade arguments survive discovery: {scenario}");
        if (scenario == "renamed")
            Check((await Resolve(catalog, "auth", "login")).SequenceEqual(["identity", "signin"]), "Advertised renamed commands are resolved, not hardcoded by CLI version");
        if (scenario == "license-list")
            Check((await Resolve(catalog, "license")).SequenceEqual(["license", "list"]), "Listing automatically follows the advertised list subcommand");
        if (scenario == "valid")
        {
            Check((await Resolve(catalog, "install-modules", "--noChildModules")).SequenceEqual(["install-modules", "--no-child-modules"]), "Long-option spelling changes resolve to the advertised spelling");
            Check((await Resolve(catalog, "-V")).SequenceEqual(["-V"]) && (await Resolve(catalog, "-v")).SequenceEqual(["-v"]), "Case-sensitive short options are not confused");
            Check((await Resolve(catalog, "open", "C:\\My Projects\\Example", "--args", "-batchmode -quit")).SequenceEqual(["open", "C:\\My Projects\\Example", "--args", "-batchmode -quit"]), "Paths and argument values are preserved without shell interpretation");
            try { await Resolve(catalog, "auth", "destroy"); throw new Exception("Unknown command accepted"); }
            catch (InvalidDataException) { Check(true, "Unknown operations are never guessed or executed"); }
        }
    }
    catch (Exception error) when (expected is not null && expected.IsInstanceOfType(error)) { Check(true, "Candidate safely rejected: " + scenario); }
    var calls = File.ReadAllLines(Path.Combine(root, "commands.txt"));
    Check(calls.All(line => line == "--version" || line.EndsWith("--help") || line.EndsWith(" commands")
        || line.EndsWith(" auth status") || line.EndsWith(" identity check")), "Validation never signs in/out, activates, or installs");
}
foreach (var scenario in new[] { "valid", "signed-out", "offline", "renamed", "no-manifest", "manifest-invalid", "license-list" }) await Validate(scenario);
foreach (var scenario in new[] { "wrong-version", "removed-command", "removed-option", "no-upgrade", "no-local", "cloud-arity",
    "target-arity", "no-path", "new-schema", "unknown-session", "bad-json", "overflow", "ambiguous-command" })
    await Validate(scenario, typeof(InvalidDataException));
using (var canceled = new CancellationTokenSource(TimeSpan.FromMilliseconds(400))) await Validate("hang", typeof(OperationCanceledException), canceled.Token);
await Validate("hang", typeof(TimeoutException));
try
{
    await (Task)Call(compatibility, "RunProbeAsync", fixture, new[] { "--help" }, CancellationToken.None, 262144)!;
    throw new Exception("Hung help was accepted");
}
catch (TimeoutException) { Check(true, "A discovery timeout is not mistaken for user cancellation by the account UI"); }

var storeRoot = NewRoot("storage");
object Install(string version, string payload)
{
    var staged = Path.Combine(storeRoot, ".unity-" + Guid.NewGuid().ToString("N") + ".exe");
    File.WriteAllText(staged, payload);
    var state = State(version, Hash(staged));
    Call(storage, "Commit", storeRoot, state, staged);
    return state;
}
var first = Install("1.2.0", "original executable");
var second = Install("1.3.0", "new executable");
Check(Property<string>(Call(storage, "ReadState", storeRoot, false)!, "Version") == "1.3.0", "Successful install atomically selects the new version");
Check(Property<string>(Call(storage, "ReadState", storeRoot, true)!, "Version") == "1.2.0" && File.Exists(Path.Combine(storeRoot, "1.2.0", "unity.exe")), "Previous managed version and metadata remain available");
Call(storage, "Commit", storeRoot, first, null);
Check(Property<string>(Call(storage, "ReadState", storeRoot, false)!, "Version") == "1.2.0" && Property<string>(Call(storage, "ReadState", storeRoot, true)!, "Version") == "1.3.0", "Restoring a previous version also retains the displaced version");
var currentFile = Path.Combine(storeRoot, "current.json");
var currentHash = Hash(currentFile);
var executableFile = Path.Combine(storeRoot, "1.2.0", "unity.exe");
var executableHash = Hash(executableFile);
using (var lockedState = new FileStream(currentFile, FileMode.Open, FileAccess.Read, FileShare.Read))
{
    var staged = Path.Combine(storeRoot, ".unity-repair.exe");
    File.WriteAllText(staged, "replacement bytes");
    var replacement = State("1.2.0", Hash(staged));
    Reject(() => Call(storage, "Commit", storeRoot, replacement, staged), typeof(IOException), "Failed state commit rolls back a same-version executable replacement");
    Check(Hash(executableFile) == executableHash && Hash(currentFile) == currentHash, "Original executable and state remain byte-for-byte intact");
    staged = Path.Combine(storeRoot, ".unity-new.exe");
    File.WriteAllText(staged, "another candidate");
    var third = State("1.4.0", Hash(staged));
    Reject(() => Call(storage, "Commit", storeRoot, third, staged), typeof(IOException), "Failed new-version activation leaves the current version selected");
    Check(!File.Exists(Path.Combine(storeRoot, "1.4.0", "unity.exe")) && Hash(currentFile) == currentHash, "Uncommitted new executable is removed without losing current metadata");
}
Reject(() => Call(storage, "GetExecutablePath", storeRoot, State("../escape", new string('a', 64))), typeof(InvalidDataException), "Version paths cannot escape tool storage");
Reject(() => Call(storage, "GetExecutablePath", storeRoot, State("1.2.0", "bad hash")), typeof(InvalidDataException), "Invalid hashes cannot be used for restore");
File.WriteAllText(Path.Combine(storeRoot, "previous.json"), new string('x', 65537));
Reject(() => Call(storage, "ReadState", storeRoot, true), typeof(InvalidDataException), "Oversized installation metadata is bounded");
Console.WriteLine($"All {count} CLI contract and recovery checks passed. No real Unity installation or credentials were modified.");
