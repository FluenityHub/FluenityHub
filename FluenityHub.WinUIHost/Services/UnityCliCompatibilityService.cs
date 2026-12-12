using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace FluenityHub_WinUIHost.Services;

internal static class UnityCliCompatibilityService
{
    private sealed record Probe(string[] Command, string[] Options);
    // Application operations are bound to the installed CLI's advertised command tree.
    private static readonly Probe[] RequiredOperations =
    [
        new([], ["--format", "--non-interactive", "--no-log-proxy", "--no-banner", "--verbose"]),
        new(["auth", "status"], []),
        new(["auth", "login"], []),
        new(["auth", "logout"], ["--yes"]),
        new(["cloud", "orgs"], []),
        new(["license"], []),
        new(["license", "activate"], ["--personal", "--serial", "--file", "--generate-request", "--accept-eula"]),
        new(["license", "server", "status"], []),
        new(["install-modules"], ["--editor-version", "--module", "--reinstall", "--force", "--no-child-modules", "--cm", "--yes", "--accept-eula", "--retries"]),
        new(["install"], ["--architecture", "--changeset", "--module", "--cm", "--resume", "--yes", "--accept-eula", "--dry-run"]),
        new(["uninstall"], ["--architecture", "--yes"]),
        new(["open"], ["--editor-path", "--build-target", "--args"]),
        new(["projects", "upgrade"], []),
        new(["editors"], ["--installed"]),
        new(["editors", "default"], ["--unset"]),
        new(["editors", "add"], [])
    ];

    internal static async Task ValidateAsync(string executablePath, string expectedVersion, CancellationToken cancellationToken)
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        budget.CancelAfter(TimeSpan.FromSeconds(90));
        try
        {
            var version = await RunProbeAsync(executablePath, ["--version"], budget.Token);
            if (version.ExitCode != 0 || !version.Output.Trim().Equals(expectedVersion, StringComparison.OrdinalIgnoreCase))
                throw Incompatible("the reported version does not match the download");

            var catalog = await UnityCliCommandCatalog.GetAsync(executablePath, budget.Token);
            foreach (var probe in RequiredOperations)
            {
                await catalog.VerifyOperationAsync(probe.Command, probe.Options, budget.Token);
            }

            var statusArguments = await catalog.ResolveAsync(["--format", "json", "--non-interactive", "--no-log-proxy", "auth", "status"], budget.Token);
            var status = await RunProbeAsync(executablePath, statusArguments, budget.Token);
            if (!IsSupportedStatusOutput(status.ExitCode, status.Output))
                throw Incompatible("the account-status response is not supported");
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException("Unity CLI compatibility checks timed out. The current installation was not changed.");
        }
    }

    private static InvalidDataException Incompatible(string reason)
        => new($"This Unity CLI release is not compatible with FluenityHub: {reason}. The current installation was not changed.");

    internal static bool MatchesHelp(string output, string[] command, string[] options)
    {
        var lines = output.Split('\n', StringSplitOptions.TrimEntries);
        var usage = lines.FirstOrDefault(line => line.StartsWith("Usage:", StringComparison.OrdinalIgnoreCase));
        if (usage is null) return false;
        var words = usage[6..].Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (words.Length < command.Length + 1) return false;
        for (var index = 0; index < command.Length; index++)
            if (!words[index + 1].Split('|').Contains(command[index], StringComparer.Ordinal)) return false;

        return options.All(option => lines.Any(line => line.StartsWith('-')
            && Regex.IsMatch(line, @"(?<![\w-])" + Regex.Escape(option) + @"(?![\w-])", RegexOptions.CultureInvariant)));
    }

    internal static bool IsSupportedStatusOutput(int exitCode, string output)
    {
        foreach (var candidate in new[] { output.Trim() }.Concat(output.Split('\n', StringSplitOptions.RemoveEmptyEntries).Reverse()))
        {
            try
            {
                using var document = JsonDocument.Parse(candidate);
                var root = document.RootElement;
                if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("success", out var success)) continue;
                if (success.ValueKind is not (JsonValueKind.True or JsonValueKind.False)) return false;
                if (exitCode == 0 && success.ValueKind == JsonValueKind.True)
                {
                    if (!root.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Object
                        || !data.TryGetProperty("loggedIn", out var loggedIn)
                        || loggedIn.ValueKind is not (JsonValueKind.True or JsonValueKind.False)) return false;
                    return !data.TryGetProperty("sessionState", out var state)
                        || state.ValueKind == JsonValueKind.Null
                        || (state.ValueKind == JsonValueKind.String && UnityCliAuthService.IsKnownSessionState(state.GetString() ?? string.Empty));
                }
                if (success.ValueKind != JsonValueKind.False || exitCode == 0 || exitCode == 2
                    || !root.TryGetProperty("errors", out var errors) || errors.ValueKind != JsonValueKind.Array) return false;
                return errors.EnumerateArray().Any(error => error.ValueKind == JsonValueKind.Object
                    && error.TryGetProperty("code", out var code) && code.ValueKind == JsonValueKind.String
                    && !string.IsNullOrWhiteSpace(code.GetString())
                    && code.GetString() is not ("INVALID_COMMAND_ARGS" or "UNKNOWN_COMMAND"));
            }
            catch (JsonException) { }
        }
        return false;
    }

    internal static async Task<(int ExitCode, string Output)> RunProbeAsync(
        string executablePath, string[] arguments, CancellationToken cancellationToken, int maximumCharacters = 256 * 1024)
    {
        var start = new ProcessStartInfo(executablePath)
        {
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true
        };
        UnityCliPrivacy.Apply(start);
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        using var process = new Process { StartInfo = start };
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(10));
        try
        {
            if (!process.Start()) throw Incompatible("the executable could not start");
            var output = ReadBoundedAsync(process.StandardOutput, deadline.Token, maximumCharacters);
            var error = ReadBoundedAsync(process.StandardError, deadline.Token, maximumCharacters);
            await process.WaitForExitAsync(deadline.Token);
            var captured = await output;
            var capturedError = await error;
            if (captured.Overflow || capturedError.Overflow) throw Incompatible("a check returned excessive output");
            return (process.ExitCode, captured.Text);
        }
        catch (Exception error)
        {
            try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
            catch (InvalidOperationException) { }
            if (error is OperationCanceledException && !cancellationToken.IsCancellationRequested)
                throw new TimeoutException("Unity CLI command discovery timed out. The saved session has not been cleared.", error);
            throw;
        }
    }

    private static async Task<(string Text, bool Overflow)> ReadBoundedAsync(StreamReader reader, CancellationToken cancellationToken, int maximumCharacters)
    {
        var text = new StringBuilder();
        var buffer = new char[4096];
        var overflow = false;
        int read;
        while ((read = await reader.ReadAsync(buffer.AsMemory(), cancellationToken)) != 0)
        {
            if (text.Length + read <= maximumCharacters) text.Append(buffer, 0, read);
            else overflow = true;
        }
        return (text.ToString(), overflow);
    }
}
