using System.Text.Json;
using System.Text.RegularExpressions;
using FluenityHub_WinUIHost.Models;

namespace FluenityHub_WinUIHost.Services;

internal static class UnityCliInstallationStorage
{
    internal static UnityCliToolService.UnityCliState? ReadState(string root, bool previous = false)
    {
        var path = Path.Combine(root, previous ? "previous.json" : "current.json");
        if (File.Exists(path) && new FileInfo(path).Length > 64 * 1024)
            throw new InvalidDataException("The saved Unity CLI installation metadata is too large.");
        return File.Exists(path)
            ? JsonSerializer.Deserialize(File.ReadAllText(path), RuntimeJsonContext.Default.UnityCliState)
            : null;
    }

    internal static string GetExecutablePath(string root, UnityCliToolService.UnityCliState state)
    {
        if (string.IsNullOrWhiteSpace(state.Version)
            || !Regex.IsMatch(state.Version, "^[0-9A-Za-z][0-9A-Za-z.-]{0,63}$", RegexOptions.CultureInvariant)
            || string.IsNullOrWhiteSpace(state.Sha256)
            || !Regex.IsMatch(state.Sha256, "^[0-9A-Fa-f]{64}$", RegexOptions.CultureInvariant)
            || state.ReleaseChannel is not ("stable" or "beta"))
            throw new InvalidDataException("The saved Unity CLI installation metadata is invalid.");
        var directory = new DirectoryInfo(Path.Combine(Path.GetFullPath(root), state.Version));
        if (directory.Exists && (directory.Attributes & FileAttributes.ReparsePoint) != 0)
            throw new InvalidDataException("The Unity CLI version directory must not be a link.");
        return Path.Combine(directory.FullName, "unity.exe");
    }

    internal static void Commit(string root, UnityCliToolService.UnityCliState state, string? stagedExecutable = null)
    {
        root = Path.GetFullPath(root);
        var destination = GetExecutablePath(root, state);
        var current = ReadState(root);
        var currentExecutable = current is null ? null : GetExecutablePath(root, current);
        if (stagedExecutable is not null
            && !string.Equals(Path.GetDirectoryName(Path.GetFullPath(stagedExecutable)), root, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("The staged Unity CLI executable is outside its storage directory.");
        Directory.CreateDirectory(Path.GetDirectoryName(destination)
            ?? throw new InvalidDataException("The Unity CLI version directory is invalid."));
        var backup = Path.Combine(root, $".rollback-{Guid.NewGuid():N}.exe");
        var replaced = false;
        var created = false;
        var keepBackup = false;
        try
        {
            if (stagedExecutable is not null)
            {
                if (File.Exists(destination))
                {
                    File.Replace(stagedExecutable, destination, backup);
                    replaced = true;
                }
                else
                {
                    File.Move(stagedExecutable, destination);
                    created = true;
                }
            }
            if (!File.Exists(destination)) throw new FileNotFoundException("The Unity CLI executable is missing.");
            if (current is not null && !current.Version.Equals(state.Version, StringComparison.OrdinalIgnoreCase)
                && File.Exists(currentExecutable))
                WriteState(root, current, previous: true);
            WriteState(root, state, previous: false);
        }
        catch (Exception failure)
        {
            try
            {
                if (replaced) File.Move(backup, destination, overwrite: true);
                else if (created) File.Delete(destination);
            }
            catch (Exception rollbackFailure) when (rollbackFailure is IOException or UnauthorizedAccessException)
            {
                keepBackup = true;
                throw new AggregateException($"Unity CLI could not be committed or restored. Preserve the recovery file at {backup}.", failure, rollbackFailure);
            }
            throw;
        }
        finally
        {
            if (!keepBackup) TryDelete(backup);
        }
    }

    private static void WriteState(string root, UnityCliToolService.UnityCliState state, bool previous)
    {
        var temporary = Path.Combine(root, $".state-{Guid.NewGuid():N}.json");
        try
        {
            File.WriteAllText(temporary, JsonSerializer.Serialize(state, RuntimeJsonContext.Default.UnityCliState));
            File.Move(temporary, Path.Combine(root, previous ? "previous.json" : "current.json"), overwrite: true);
        }
        finally { TryDelete(temporary); }
    }

    private static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
