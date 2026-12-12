using System.Text.RegularExpressions;

namespace FluenityHub_WinUIHost.Services;

internal enum UpgradeCloudMode { KeepCurrent, Create, LinkExisting }

internal sealed record UpgradeChoice(UpgradeCloudMode Mode, string Organization = "", string Project = "")
{
    internal static bool IsValidName(string value) =>
        value.Length is > 0 and <= 512 && !string.IsNullOrWhiteSpace(value)
        && !value.TrimStart().StartsWith('-') && !value.Any(char.IsControl);
}

internal sealed record UnityProjectUpgrade(
    string ProjectPath, string FromVersion, string ToVersion, string? CloudProjectId, bool HasLaunchOverrides)
{
    private static readonly Regex EditorVersion = new(
        @"\A(?<major>[0-9]{4})\.(?<minor>[0-9]{1,3})\.[0-9]{1,5}[abfp][0-9]{1,4}(?:c[0-9]{1,4})?\z",
        RegexOptions.CultureInvariant);

    internal static bool CrossesCloudBoundary(string from, string? to)
    {
        static bool UsesBuildProfileDiagnostics(Match version)
        {
            var major = int.Parse(version.Groups["major"].Value);
            return major > 6000 || major == 6000 && int.Parse(version.Groups["minor"].Value) >= 7;
        }

        var source = EditorVersion.Match(from);
        var target = EditorVersion.Match(to ?? string.Empty);
        return source.Success && target.Success && !UsesBuildProfileDiagnostics(source) && UsesBuildProfileDiagnostics(target);
    }

    internal static UnityProjectUpgrade Read(string projectPath, string target, bool hasOverrides)
    {
        var path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(projectPath));
        var source = UnityHubProjectService.ParseProjectVersion(path);
        if (!EditorVersion.IsMatch(source) || !EditorVersion.IsMatch(target) || source == target)
            throw new InvalidDataException("Can't verify the project and Editor versions. Refresh Projects and try again.");

        string? cloudId = null;
        var foundLinkField = false;
        var settings = Path.Combine(path, "ProjectSettings", "ProjectSettings.asset");
        if (!File.Exists(settings))
            throw new InvalidDataException("Can't check the Unity Cloud link. Restore ProjectSettings.asset before upgrading.");
        foreach (var line in File.ReadLines(settings))
        {
            const string key = "cloudProjectId:";
            var field = line.TrimStart();
            if (!field.StartsWith(key, StringComparison.Ordinal)) continue;
            if (foundLinkField)
                throw new InvalidDataException("ProjectSettings.asset has multiple Cloud links. Resolve the conflict before upgrading.");
            foundLinkField = true;
            var value = field[key.Length..].Trim().Trim('"', '\'');
            if (value.Length > 0) cloudId = value;
        }
        return new(path, source, target, cloudId, hasOverrides);
    }

    internal string[] BuildArguments(UpgradeChoice choice)
    {
        if (this != Read(ProjectPath, ToVersion, HasLaunchOverrides))
            throw new InvalidDataException("The project version or Cloud link changed. Reopen the project to review the upgrade.");

        string[] command = ["projects", "upgrade", ProjectPath, "--to", ToVersion, "--yes"];
        // --no-cloud prevents a new link. It does not disconnect an existing project.
        if (choice.Mode == UpgradeCloudMode.KeepCurrent) return [.. command, "--no-cloud"];
        if (CloudProjectId is not null || !UpgradeChoice.IsValidName(choice.Organization))
            throw new InvalidDataException("Choose a valid Unity Cloud organization for an unlinked project.");

        return choice.Mode switch
        {
            UpgradeCloudMode.Create => [.. command, "--cloud", "--cloud-org", choice.Organization, "--coppa", "unspecified"],
            UpgradeCloudMode.LinkExisting when UpgradeChoice.IsValidName(choice.Project) =>
                [.. command, "--cloud-project", choice.Project, "--cloud-org", choice.Organization],
            _ => throw new InvalidDataException("Choose a valid Unity Cloud project.")
        };
    }
}
