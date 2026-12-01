namespace FluenityHub_WinUIHost.Models;

public sealed record UnityExternalActivityInfo
{
    public string Title { get; }
    public string Status { get; }
    public string ActivityId { get; }
    public bool CanDismiss { get; }
    public string DismissAutomationName => $"Dismiss {Title} activity";

    public UnityExternalActivityInfo(string title, string status, string activityId = "", bool canDismiss = false)
    {
        Title = title;
        Status = status;
        ActivityId = activityId;
        CanDismiss = canDismiss;
    }
}
