using System.Diagnostics;
using System.Text;
using System.Text.Json;

namespace FluenityHub_WinUIHost.Services;

internal sealed record UnityCliCommandResult(bool Succeeded, JsonElement Data, string Message)
{
    internal string? ErrorCode { get; init; }
    internal bool RequiresProjectUpgrade => !Succeeded && ErrorCode is "PROJECT_UPGRADE_REQUIRED" or "CLOUD_CHOICE_REQUIRED";
}

internal static class UnityCliCommandService
{
    public static async Task<UnityCliCommandResult> RunAsync(
        IReadOnlyList<string> arguments,
        CancellationToken cancellationToken,
        TimeSpan? timeout = null,
        string? workingDirectory = null)
    {
        var executable = await new UnityCliToolService().GetVerifiedExecutablePathAsync(cancellationToken);
        if (executable is null)
        {
            return new(false, default, "Install Unity CLI from Settings and try again.");
        }

        var startInfo = new ProcessStartInfo(executable)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            WorkingDirectory = workingDirectory ?? AppContext.BaseDirectory
        };
        UnityCliPrivacy.Apply(startInfo);
        startInfo.ArgumentList.Add("--format");
        startInfo.ArgumentList.Add("json");
        startInfo.ArgumentList.Add("--non-interactive");
        startInfo.ArgumentList.Add("--no-log-proxy");
        foreach (var argument in arguments) startInfo.ArgumentList.Add(argument);
        try { await UnityCliCommandCatalog.ApplyAsync(startInfo, cancellationToken); }
        catch (InvalidDataException error) { return new(false, default, error.Message); }
        catch (TimeoutException error) { return new(false, default, error.Message); }
        using var process = new Process { StartInfo = startInfo };
        var output = new StringBuilder();
        var outputSync = new object();
        var overflow = false;
        process.OutputDataReceived += (_, e) =>
        {
            if (e.Data is null) return;
            lock (outputSync)
            {
                if (output.Length + e.Data.Length > 2 * 1024 * 1024) overflow = true;
                else output.AppendLine(e.Data);
            }
        };
        // Drain stderr without forwarding command arguments or credentials to logs.
        process.ErrorDataReceived += (_, _) => { };
        if (!process.Start()) return new(false, default, "Unity CLI could not be started.");
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(timeout ?? TimeSpan.FromSeconds(45));
        try
        {
            await process.WaitForExitAsync(deadline.Token);
            lock (outputSync)
            {
                if (overflow) return new(false, default, "Unity CLI returned too much data.");
                return Parse(process.ExitCode, output.ToString());
            }
        }
        catch (OperationCanceledException)
        {
            var upgrade = arguments is ["projects", "upgrade", ..];
            try { if (!process.HasExited) process.Kill(entireProcessTree: !upgrade); }
            catch (InvalidOperationException) { }
            if (cancellationToken.IsCancellationRequested) throw;
            return new(false, default, upgrade
                ? "Unity CLI timed out. Check the Editor and project version before retrying the upgrade."
                : "Unity CLI timed out. Try again.");
        }
    }

    internal static UnityCliCommandResult Parse(int exitCode, string output)
    {
        if (TryParse(exitCode, output, out var result)) return result;
        foreach (var line in output.Split('\n', StringSplitOptions.RemoveEmptyEntries).Reverse())
        {
            if (TryParse(exitCode, line, out result)) return result;
        }
        return new(false, default, "Unity CLI returned an unreadable result. Check its version in Settings.");
    }

    private static bool TryParse(int exitCode, string json, out UnityCliCommandResult result)
    {
        result = new(false, default, string.Empty);
        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return false;
            if (!root.TryGetProperty("success", out var success)
                || success.ValueKind is not (JsonValueKind.True or JsonValueKind.False)) return false;
            var succeeded = exitCode == 0 && success.ValueKind == JsonValueKind.True;
            var data = root.TryGetProperty("data", out var value) ? value.Clone() : default;
            var message = succeeded ? string.Empty : "Unity could not complete the operation.";
            string? code = null;
            if (!succeeded && root.TryGetProperty("errors", out var errors)
                && errors.ValueKind == JsonValueKind.Array)
            {
                foreach (var error in errors.EnumerateArray())
                {
                    if (error.ValueKind != JsonValueKind.Object) continue;
                    if (error.TryGetProperty("code", out var id) && id.ValueKind == JsonValueKind.String)
                        code = id.GetString();
                    if (error.TryGetProperty("message", out var text) && text.ValueKind == JsonValueKind.String)
                        message = Helpers.SensitiveDataRedactor.Redact(text.GetString());
                    if (code is not null || text.ValueKind == JsonValueKind.String) break;
                }
            }
            // Only recognize the notification identifier. Never execute a suggested command.
            if (!succeeded && code is null && root.TryGetProperty("notifications", out var notices)
                && notices.ValueKind == JsonValueKind.Array && notices.EnumerateArray().Any(notice =>
                    notice.ValueKind == JsonValueKind.Object && notice.TryGetProperty("code", out var id)
                    && id.ValueKind == JsonValueKind.String && id.GetString() == "OPEN_UPGRADE_WITH_PROJECTS_UPGRADE"))
                code = "PROJECT_UPGRADE_REQUIRED";
            message = code switch
            {
                "PROJECT_UPGRADE_REQUIRED" => "Unity needs confirmation before upgrading this project.",
                "CLOUD_CHOICE_REQUIRED" => "Unity needs a Cloud linking choice before upgrading this project.",
                "NOT_SIGNED_IN" or "SESSION_EXPIRED" => "Sign in to Unity from the account menu and try again.",
                _ => message
            };
            result = new(succeeded, data, message) { ErrorCode = code };
            return true;
        }
        catch (JsonException) { return false; }
    }
}
