using System.Diagnostics;
using System.Text;
using System.Text.Json;
using FluenityHub_WinUIHost.Models;

namespace FluenityHub_WinUIHost.Services;

public sealed class UnityCliAuthService
{
    private static readonly TimeSpan StatusTimeout = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan LoginTimeout = TimeSpan.FromMinutes(10);
    private static readonly SemaphoreSlim SessionGate = new(1, 1);
    private readonly UnityCliToolService _toolService = new();

    internal async Task<(string AccessToken, string AccountKey)?> GetProjectShareCredentialsAsync(CancellationToken cancellationToken)
    {
        await SessionGate.WaitAsync(cancellationToken);
        try
        {
            if (UnityAccountConnectionState.IsDisconnected || !NetworkConnectivityService.Current.CanAttemptInternet)
                return null;

            var token = await UnityCliCommandService.RunAsync(["auth", "token"], cancellationToken, StatusTimeout);
            if (!token.Succeeded || ReadProjectShareToken(token.Data) is not { } accessToken) return null;
            var status = await UnityCliCommandService.RunAsync(["auth", "status"], cancellationToken, StatusTimeout);
            if (!status.Succeeded || !ReadBoolean(status.Data, "loggedIn") || ReadString(status.Data, "mode") != "oauth"
                || !status.Data.TryGetProperty("account", out var account) || ReadString(account, "foreignKey") is not { Length: > 0 and <= 512 } key
                || UnityAccountConnectionState.IsDisconnected)
                return null;
            return (accessToken, key);
        }
        finally { SessionGate.Release(); }
    }

    internal static string? ReadProjectShareToken(JsonElement data)
        => ReadString(data, "authMode") == "oauth"
            && ReadString(data, "accessToken") is { Length: > 0 and <= 32768 } token
            && !token.Any(c => char.IsWhiteSpace(c) || char.IsControl(c)) ? token : null;

    public async Task<UnityCliAuthState> GetStatusAsync(CancellationToken cancellationToken = default)
    {
        await SessionGate.WaitAsync(cancellationToken);
        try
        {
            if (UnityAccountConnectionState.IsDisconnected)
            {
                return new(_toolService.GetStatus().IsInstalled, false, string.Empty, string.Empty, string.Empty, "Not signed in")
                {
                    SessionState = "none"
                };
            }

            var executablePath = await _toolService.GetVerifiedExecutablePathAsync(cancellationToken);
            if (string.IsNullOrWhiteSpace(executablePath)) return CliUnavailableState();
            var state = await RunAuthCommandAsync("status", StatusTimeout, cancellationToken, executablePath);
            if (!state.RequiresReauthentication || !NetworkConnectivityService.Current.CanAttemptInternet)
            {
                return state;
            }

            // Status can report an expired access token while the saved session
            // is still renewable. Let Unity refresh it without opening a browser.
            return await RefreshSessionAsync(executablePath, cancellationToken);
        }
        finally
        {
            SessionGate.Release();
        }
    }

    public async Task<UnityCliAuthState> LoginAsync(CancellationToken cancellationToken = default)
    {
        await SessionGate.WaitAsync(cancellationToken);
        try
        {
            return await LoginCoreAsync(cancellationToken);
        }
        finally
        {
            SessionGate.Release();
        }
    }

    private async Task<UnityCliAuthState> LoginCoreAsync(CancellationToken cancellationToken)
    {
        var executablePath = await _toolService.GetVerifiedExecutablePathAsync(cancellationToken);
        if (string.IsNullOrWhiteSpace(executablePath))
        {
            return CliUnavailableState();
        }

        if (!NetworkConnectivityService.Current.CanAttemptInternet)
        {
            return new UnityCliAuthState(
                true,
                false,
                string.Empty,
                string.Empty,
                string.Empty,
                NetworkConnectivityService.OfflineMessage);
        }

        using var loginCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var loginTask = RunAuthCommandAsync(
            "login",
            LoginTimeout,
            loginCancellation.Token,
            executablePath);

        try
        {
            // Some CLI builds keep the login command alive after the browser has
            // already persisted the session. Poll the authoritative status so
            // the app can complete as soon as the callback succeeds.
            while (!loginTask.IsCompleted)
            {
                var completed = await Task.WhenAny(
                    loginTask,
                    Task.Delay(TimeSpan.FromSeconds(1), cancellationToken));
                if (completed == loginTask)
                {
                    break;
                }

                var polledStatus = await RunAuthCommandAsync(
                    "status",
                    StatusTimeout,
                    cancellationToken,
                    executablePath);
                if (polledStatus.IsLoggedIn)
                {
                    loginCancellation.Cancel();
                    await ObserveCanceledLoginAsync(loginTask);
                    var signedInState = polledStatus with { Message = "Signed in securely through Unity CLI." };
                    UnityAccountConnectionState.SetDisconnected(false);
                    return signedInState;
                }
            }

            var loginResult = await loginTask;
            var status = await GetStatusAfterAuthAsync(
                executablePath,
                expectedLoggedIn: true,
                cancellationToken);
            var finalState = status.IsLoggedIn
                ? status with { Message = "Signed in securely through Unity CLI." }
                : loginResult.IsLoggedIn
                    ? loginResult
                    : status with
                    {
                        Message = IsUsefulFailure(loginResult.Message)
                            ? loginResult.Message
                            : status.Message
                    };
            if (finalState.IsLoggedIn)
            {
                UnityAccountConnectionState.SetDisconnected(false);
            }

            return finalState;
        }
        finally
        {
            if (!loginTask.IsCompleted)
            {
                loginCancellation.Cancel();
                await ObserveCanceledLoginAsync(loginTask);
            }
        }
    }

    public async Task<UnityCliAuthState> LogoutAsync(CancellationToken cancellationToken = default)
    {
        await SessionGate.WaitAsync(cancellationToken);
        try
        {
            return await LogoutCoreAsync(cancellationToken);
        }
        finally
        {
            SessionGate.Release();
        }
    }

    private async Task<UnityCliAuthState> LogoutCoreAsync(CancellationToken cancellationToken)
    {
        UnitySharedAuthService.CancelPendingOAuthRefreshes();

        var executablePath = await _toolService.GetVerifiedExecutablePathAsync(cancellationToken);
        if (string.IsNullOrWhiteSpace(executablePath))
        {
            return CliUnavailableState();
        }

        var logoutResult = await RunAuthCommandAsync(
            "logout",
            StatusTimeout,
            cancellationToken,
            executablePath);
        var status = await GetStatusAfterAuthAsync(
            executablePath,
            expectedLoggedIn: false,
            cancellationToken);
        var finalState = status.SessionState == "unavailable" ? status : !status.IsLoggedIn
            ? status with { Message = "Signed out of Unity." }
            : status with
            {
                Message = IsUsefulFailure(logoutResult.Message)
                    ? logoutResult.Message
                    : "Unity CLI still reports an active account session."
            };
        if (!finalState.IsLoggedIn && finalState.SessionState != "unavailable")
        {
            UnityAccountConnectionState.SetDisconnected(true);
            UnitySharedAuthService.CancelPendingOAuthRefreshes();
        }

        return finalState;
    }


    private async Task<UnityCliAuthState> RefreshSessionAsync(
        string executablePath,
        CancellationToken cancellationToken)
    {
        var startInfo = new ProcessStartInfo(executablePath)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        UnityCliPrivacy.Apply(startInfo);
        foreach (var argument in new[] { "--format", "json", "--non-interactive", "--no-log-proxy", "cloud", "orgs" })
        {
            startInfo.ArgumentList.Add(argument);
        }

        using var process = new Process { StartInfo = startInfo };
        // This read-only authenticated request lets Unity renew its saved session.
        // Token export is no longer supported by current CLI releases.
        process.OutputDataReceived += (_, _) => { };
        process.ErrorDataReceived += (_, _) => { };
        await UnityCliCommandCatalog.ApplyAsync(startInfo, cancellationToken);
        if (!process.Start()) return SessionRefreshUnavailableState();
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(StatusTimeout);
        try
        {
            await process.WaitForExitAsync(deadline.Token);
            TryCancelOutputRead(process);
            return process.ExitCode is 0 or 3
                ? await RunAuthCommandAsync("status", StatusTimeout, cancellationToken, executablePath)
                : SessionRefreshUnavailableState();
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            TryTerminate(process);
            TryCancelOutputRead(process);
            return SessionRefreshUnavailableState();
        }
        catch
        {
            TryTerminate(process);
            TryCancelOutputRead(process);
            throw;
        }
    }

    private static UnityCliAuthState SessionRefreshUnavailableState()
        => new(true, false, string.Empty, string.Empty, string.Empty,
            "Your Unity session could not be refreshed. Check your connection and try again.") { SessionState = "unavailable" };

    private async Task<UnityCliAuthState> RunAuthCommandAsync(
        string command,
        TimeSpan timeoutDuration,
        CancellationToken cancellationToken,
        string? verifiedExecutablePath = null)
    {
        var executablePath = verifiedExecutablePath
            ?? await _toolService.GetVerifiedExecutablePathAsync(cancellationToken);
        if (string.IsNullOrWhiteSpace(executablePath))
        {
            return CliUnavailableState();
        }

        var startInfo = new ProcessStartInfo
        {
            FileName = executablePath,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        UnityCliPrivacy.Apply(startInfo);
        startInfo.ArgumentList.Add("--format");
        startInfo.ArgumentList.Add("json");
        startInfo.ArgumentList.Add("--no-log-proxy");
        if (command != "login") startInfo.ArgumentList.Add("--non-interactive");
        startInfo.ArgumentList.Add("auth");
        startInfo.ArgumentList.Add(command);
        if (command == "logout") startInfo.ArgumentList.Add("--yes");
        await UnityCliCommandCatalog.ApplyAsync(startInfo, cancellationToken);

        using var process = new Process { StartInfo = startInfo };
        var standardOutputBuilder = new StringBuilder();
        var standardErrorBuilder = new StringBuilder();
        var outputSync = new object();
        var outputOverflow = false;
        process.OutputDataReceived += (_, eventArgs) =>
        {
            if (eventArgs.Data is not null)
            {
                lock (outputSync)
                {
                    if (standardOutputBuilder.Length + eventArgs.Data.Length > 1024 * 1024) outputOverflow = true;
                    else standardOutputBuilder.AppendLine(eventArgs.Data);
                }
                if (outputOverflow) TryTerminate(process);
            }
        };
        process.ErrorDataReceived += (_, eventArgs) =>
        {
            if (eventArgs.Data is not null)
            {
                lock (outputSync)
                {
                    if (standardErrorBuilder.Length + eventArgs.Data.Length > 1024 * 1024) outputOverflow = true;
                    else standardErrorBuilder.AppendLine(eventArgs.Data);
                }
                if (outputOverflow) TryTerminate(process);
            }
        };

        if (!process.Start())
        {
            return new(true, false, string.Empty, string.Empty, string.Empty,
                "Unity CLI could not be started.") { SessionState = "unavailable" };
        }

        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(timeoutDuration);
        try
        {
            await process.WaitForExitAsync(timeout.Token);
            await Task.Delay(TimeSpan.FromMilliseconds(100), cancellationToken);
            TryCancelOutputRead(process);

            lock (outputSync)
            {
                if (outputOverflow)
                    return new(true, false, string.Empty, string.Empty, string.Empty,
                        "Unity CLI returned too much account data. The saved session has not been cleared.") { SessionState = "unavailable" };
                return ParseResult(
                    command,
                    process.ExitCode,
                    standardOutputBuilder.ToString(),
                    standardErrorBuilder.ToString());
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            TryTerminate(process);
            TryCancelOutputRead(process);
            return new(true, false, string.Empty, string.Empty, string.Empty,
                command == "login"
                    ? "Unity sign-in timed out. You can try again safely."
                    : "Unity CLI stopped responding.") { SessionState = "unavailable" };
        }
        catch
        {
            TryTerminate(process);
            TryCancelOutputRead(process);
            throw;
        }
    }
    private static UnityCliAuthState ParseResult(string command, int exitCode, string output, string error)
    {
        var cleanOutput = output.Trim();
        var cleanError = error.Trim();

        // 1. Handle Logout command specifically (Unity CLI outputs plain text on logout)
        if (command == "logout")
        {
            if (exitCode == 0 || cleanOutput.Contains("signed out", StringComparison.OrdinalIgnoreCase))
            {
                return new(true, false, string.Empty, string.Empty, string.Empty, "Not signed in");
            }
        }

        // 2. Try the final JSON document. Authentication commands can emit
        // progress records before the final result, so inspect records from
        // last to first when the complete output is not one JSON document.
        if (TryParseJsonResult(command, exitCode, cleanOutput, out var parsedState))
        {
            return parsedState;
        }

        foreach (var line in cleanOutput.Split(
                     ['\r', '\n'],
                     StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Reverse())
        {
            if (TryParseJsonResult(command, exitCode, line, out parsedState))
            {
                return parsedState;
            }
        }

        if (command == "status")
        {
            return new(true, false, string.Empty, string.Empty, string.Empty, "Unity account status could not be read. Try again.") { SessionState = "unavailable" };
        }
        if (command == "logout" || exitCode == 0)
        {
            return new(true, false, string.Empty, string.Empty, string.Empty, "Not signed in");
        }

        var message = GetFirstUserFacingOutputLine(cleanError)
            ?? GetFirstUserFacingOutputLine(cleanOutput)
            ?? (command == "login"
                ? "Unity sign-in was not completed. Finish the browser sign-in and try again."
                : "Not signed in");

        return new(true, false, string.Empty, string.Empty, string.Empty, message);
    }

    internal static bool IsKnownSessionState(string state)
        => state.ToLowerInvariant() is "" or "fresh" or "valid" or "stale" or "expired" or "none" or "unresolved" or "unavailable";

    private static bool TryParseJsonResult(
        string command,
        int exitCode,
        string json,
        out UnityCliAuthState state)
    {
        state = default!;
        if (string.IsNullOrWhiteSpace(json))
        {
            return false;
        }

        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return false;
            if (root.TryGetProperty("success", out var successFlag)
                && successFlag.ValueKind is not (JsonValueKind.True or JsonValueKind.False)) return false;
            if (exitCode != 0 || (root.TryGetProperty("success", out var commandSuccess) && commandSuccess.ValueKind == JsonValueKind.False))
            {
                if (command == "status" && exitCode == 3
                    && root.TryGetProperty("errors", out var authErrors) && authErrors.ValueKind == JsonValueKind.Array)
                {
                    foreach (var authError in authErrors.EnumerateArray())
                    {
                        var code = ReadString(authError, "code");
                        if (code is not ("NOT_SIGNED_IN" or "SESSION_EXPIRED")) continue;
                        state = new(true, false, string.Empty, string.Empty, string.Empty,
                            code == "SESSION_EXPIRED" ? "Unity sign-in expired. Sign in again to continue." : "Not signed in")
                        {
                            SessionState = code == "SESSION_EXPIRED" ? "expired" : "none"
                        };
                        return true;
                    }
                }
                state = new(true, false, string.Empty, string.Empty, string.Empty,
                    ReadSafeError(root) ?? "Unity account status is temporarily unavailable.") { SessionState = "unavailable" };
                return true;
            }
            if (root.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Object)
            {
                if (!data.TryGetProperty("loggedIn", out var loggedInValue)
                    || loggedInValue.ValueKind is not (JsonValueKind.True or JsonValueKind.False)) return false;
                var reportedLoggedIn = ReadBoolean(data, "loggedIn");
                var sessionState = (ReadString(data, "sessionState") ?? string.Empty).ToLowerInvariant();
                if (!IsKnownSessionState(sessionState))
                {
                    state = new(true, false, string.Empty, string.Empty, string.Empty,
                        "Unity CLI returned an unsupported account status. The saved session has not been cleared.") { SessionState = "unavailable" };
                    return true;
                }
                if (sessionState is "unresolved" or "unavailable")
                {
                    state = new(true, false, string.Empty, string.Empty, string.Empty, "Unity account status is temporarily unavailable. Try again.") { SessionState = "unavailable" };
                    return true;
                }
                var sessionIsStale = sessionState.Equals("stale", StringComparison.OrdinalIgnoreCase)
                    || sessionState.Equals("expired", StringComparison.OrdinalIgnoreCase);
                var loggedIn = reportedLoggedIn && !sessionIsStale;
                var mode = ReadString(data, "mode") ?? string.Empty;
                var name = string.Empty;
                var email = string.Empty;
                if (data.TryGetProperty("user", out var user) && user.ValueKind == JsonValueKind.Object)
                {
                    name = ReadString(user, "name") ?? string.Empty;
                    email = ReadString(user, "email") ?? string.Empty;
                }

                state = new(
                    true,
                    loggedIn,
                    name,
                    email,
                    mode,
                    loggedIn
                        ? "Signed in securely through Unity CLI."
                        : reportedLoggedIn && sessionIsStale
                            ? "Unity sign-in expired. Sign in again to continue."
                            : "Not signed in")
                {
                    SessionState = sessionState
                };
                return true;
            }

            var safeError = ReadSafeError(root);
            if (!string.IsNullOrWhiteSpace(safeError))
            {
                state = new(true, false, string.Empty, string.Empty, string.Empty, safeError) { SessionState = "unavailable" };
                return true;
            }

            if (command == "status"
                && root.TryGetProperty("success", out var success)
                && success.ValueKind == JsonValueKind.True)
            {
                state = new(true, false, string.Empty, string.Empty, string.Empty,
                    "Unity account status could not be read. Try again.") { SessionState = "unavailable" };
                return true;
            }

            return false;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static string? GetFirstUserFacingOutputLine(string output)
    {
        if (output.TrimStart().StartsWith('{') || output.TrimStart().StartsWith('[')) return null;
        foreach (var line in output.Split(
                     ['\r', '\n'],
                     StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (IsProgressRecord(line) || line.StartsWith("{", StringComparison.Ordinal)
                || line.StartsWith("auth_url=", StringComparison.OrdinalIgnoreCase)
                || line.StartsWith("adoptable=", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            return line;
        }

        return null;
    }

    private static bool IsProgressRecord(string json)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            return string.Equals(
                ReadString(document.RootElement, "type"),
                "progress",
                StringComparison.OrdinalIgnoreCase);
        }
        catch (JsonException)
        {
            return false;
        }
    }
    private static bool IsUsefulFailure(string message)
        => !string.IsNullOrWhiteSpace(message)
           && !message.Equals("Not signed in", StringComparison.OrdinalIgnoreCase)
           && !message.StartsWith("Signed ", StringComparison.OrdinalIgnoreCase)
           && !IsProgressRecord(message);

    private async Task<UnityCliAuthState> GetStatusAfterAuthAsync(
        string executablePath,
        bool expectedLoggedIn,
        CancellationToken cancellationToken)
    {
        UnityCliAuthState? lastState = null;
        for (var attempt = 0; attempt < 4; attempt++)
        {
            lastState = await RunAuthCommandAsync(
                "status",
                StatusTimeout,
                cancellationToken,
                executablePath);
            if (lastState.IsLoggedIn == expectedLoggedIn && lastState.SessionState != "unavailable")
            {
                return lastState;
            }

            if (attempt < 3)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(500), cancellationToken);
            }
        }

        return lastState ?? CliUnavailableState();
    }

    private static async Task ObserveCanceledLoginAsync(Task<UnityCliAuthState> loginTask)
    {
        try
        {
            await loginTask;
        }
        catch (OperationCanceledException)
        {
            // Expected after status polling confirms browser sign-in.
        }
    }

    private static UnityCliAuthState CliUnavailableState()
        => new(false, false, string.Empty, string.Empty, string.Empty,
            "Install Unity CLI from Settings before signing in.") { SessionState = "unavailable" };

    private static string? ReadSafeError(JsonElement root)
    {
        if (!root.TryGetProperty("errors", out var errors)
            || errors.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        foreach (var item in errors.EnumerateArray())
        {
            var message = ReadString(item, "message");
            if (!string.IsNullOrWhiteSpace(message))
            {
                return message;
            }
        }

        return null;
    }

    private static string? ReadString(JsonElement element, string name)
        => element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value)
           && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static bool ReadBoolean(JsonElement element, string name)
        => element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value)
           && value.ValueKind == JsonValueKind.True;

    private static void TryCancelOutputRead(Process process)
    {
        try
        {
            process.CancelOutputRead();
        }
        catch (InvalidOperationException)
        {
        }

        try
        {
            process.CancelErrorRead();
        }
        catch (InvalidOperationException)
        {
        }
    }
    private static void TryTerminate(Process process)
    {
        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
        }
        catch
        {
            // The process may already have exited.
        }
    }
}
