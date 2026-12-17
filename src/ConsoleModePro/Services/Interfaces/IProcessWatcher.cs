namespace ConsoleModePro.Services.Interfaces;

public sealed record RunningAppInfo(string ExeName, string WindowTitle, int ProcessId);

public interface IProcessWatcher : IDisposable
{
    event EventHandler<string>? ProfileProcessStarted;
    event EventHandler<string>? ProfileProcessExited;
    event EventHandler<string>? ProfileProcessInstanceChanged;

    void UpdateWatchedExecutables(IEnumerable<string> exeNames);
    void Start();
    void Stop();
    IReadOnlyList<RunningAppInfo> GetRunningWindowedApps();
}
