namespace FluenityHub_WinUIHost.Services;

internal sealed class UnityHubProjectMonitor : IDisposable
{
    private static readonly HashSet<string> WatchedFiles = new(StringComparer.OrdinalIgnoreCase)
    {
        "hub.db", "hub.db-wal", "projects-v1.json"
    };

    private readonly object _gate = new();
    private readonly FileSystemWatcher _watcher;
    private readonly Timer _timer;
    private readonly Action _onChanged;
    private bool _disposed;

    internal UnityHubProjectMonitor(string directory, Action onChanged)
    {
        _onChanged = onChanged;
        _watcher = new FileSystemWatcher(directory)
        {
            IncludeSubdirectories = false,
            NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite | NotifyFilters.Size | NotifyFilters.CreationTime
        };
        _timer = new Timer(OnTimer, null, Timeout.Infinite, Timeout.Infinite);
        _watcher.Changed += OnFileChanged;
        _watcher.Created += OnFileChanged;
        _watcher.Deleted += OnFileChanged;
        _watcher.Renamed += OnRenamed;
        _watcher.Error += OnError;
        try { _watcher.EnableRaisingEvents = true; }
        catch
        {
            Dispose();
            throw;
        }
    }

    private static bool IsWatched(string? name) => name is not null && WatchedFiles.Contains(name);

    private void OnFileChanged(object sender, FileSystemEventArgs args)
    {
        if (IsWatched(args.Name)) ScheduleRefresh();
    }

    private void OnRenamed(object sender, RenamedEventArgs args)
    {
        if (IsWatched(args.Name) || IsWatched(args.OldName)) ScheduleRefresh();
    }

    private void OnError(object sender, ErrorEventArgs args)
    {
        System.Diagnostics.Trace.TraceWarning($"Unity Hub project monitoring failed: {args.GetException().GetType().Name}");
        ScheduleRefresh();
    }

    private void ScheduleRefresh()
    {
        lock (_gate)
        {
            if (!_disposed) _timer.Change(350, Timeout.Infinite);
        }
    }

    private void OnTimer(object? state)
    {
        lock (_gate)
        {
            if (_disposed) return;
        }
        _onChanged();
    }

    internal static string GetFingerprint(string directory)
    {
        var states = new List<string>();
        foreach (var name in WatchedFiles)
        {
            try
            {
                var file = new FileInfo(Path.Combine(directory, name));
                states.Add(file.Exists ? $"{file.Length}:{file.LastWriteTimeUtc.Ticks}:{file.CreationTimeUtc.Ticks}" : "missing");
            }
            catch (IOException) { states.Add("unavailable"); }
            catch (UnauthorizedAccessException) { states.Add("unavailable"); }
        }
        return string.Join("|", states);
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
        }
        _watcher.Dispose();
        _timer.Dispose();
    }
}
