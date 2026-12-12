using FluenityHub_WinUIHost.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace FluenityHub_WinUIHost.Dialogs;

public sealed partial class ProjectUpgradeDialog : ContentDialog
{
    private readonly bool _linked;

    internal ProjectUpgradeDialog(UnityProjectUpgrade request)
    {
        InitializeComponent();
        Summary.Text = $"Upgrade “{Path.GetFileName(request.ProjectPath)}” from Unity {request.FromVersion} to {request.ToVersion}?";
        if (request.HasLaunchOverrides) LaunchOverrides.Visibility = Visibility.Visible;
        _linked = request.CloudProjectId is not null;
        if (_linked)
        {
            Linked.Visibility = Visibility.Visible;
            CloudChoices.Visibility = Visibility.Collapsed;
        }
        CloudChoices.SelectedIndex = 0;
        CloudChoices.SelectionChanged += (_, _) => UpdateChoice();
        Organization.TextChanged += (_, _) => UpdateChoice();
        CloudProject.TextChanged += (_, _) => UpdateChoice();
        UpdateChoice();
    }

    internal UpgradeChoice Choice => CloudChoices.SelectedIndex switch
    {
        1 => new(UpgradeCloudMode.LinkExisting, Organization.Text.Trim(), CloudProject.Text.Trim()),
        2 => new(UpgradeCloudMode.Create, Organization.Text.Trim()),
        _ => new(UpgradeCloudMode.KeepCurrent)
    };

    private void UpdateChoice()
    {
        var choice = Choice;
        var linking = choice.Mode != UpgradeCloudMode.KeepCurrent;
        var existing = choice.Mode == UpgradeCloudMode.LinkExisting;
        Organization.Visibility = linking ? Visibility.Visible : Visibility.Collapsed;
        CloudProject.Visibility = existing ? Visibility.Visible : Visibility.Collapsed;
        NewProjectNotice.Visibility = choice.Mode == UpgradeCloudMode.Create ? Visibility.Visible : Visibility.Collapsed;
        Diagnostics.IsOpen = _linked || linking;
        IsPrimaryButtonEnabled = !linking || UpgradeChoice.IsValidName(choice.Organization)
            && (!existing || UpgradeChoice.IsValidName(choice.Project));
    }
}
