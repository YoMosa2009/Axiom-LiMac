namespace Axiom.Core.Platform;

/// <summary>The app's UI thread, as far as shared code needs it. The desktop app registers it at startup.</summary>
public static class UiThread
{
    private static IUiThread? _current;

    public static bool IsRegistered => _current != null;

    public static void Register(IUiThread thread) => _current = thread;

    /// <summary>True when no UI thread is registered: tests and tools run everything in place.</summary>
    public static bool CheckAccess() => _current?.CheckAccess() ?? true;

    public static void Invoke(Action action)
    {
        if (_current is { } thread)
            thread.Invoke(action);
        else
            action();
    }

    /// <summary>Calls <paramref name="tick"/> on the UI thread until disposed. Without a UI thread it never ticks.</summary>
    public static IDisposable StartTimer(TimeSpan interval, Action tick) => _current?.StartTimer(interval, tick) ?? NoTimer.Instance;

    private sealed class NoTimer : IDisposable
    {
        public static readonly NoTimer Instance = new();
        public void Dispose() { }
    }
}

public interface IUiThread
{
    bool CheckAccess();
    void Invoke(Action action);
    IDisposable StartTimer(TimeSpan interval, Action tick);
}
