namespace Walkman.L2.Codec.Pipeline;

/// <summary>
/// Strictly synchronous stack-only scope that temporarily lowers the active thread's scheduling priority
/// to <see cref="ThreadPriority.BelowNormal"/> during CPU-bound encoding and restores the exact prior
/// priority in <see cref="Dispose"/> so .NET ThreadPool threads never leak lowered priority.
/// </summary>
internal readonly ref struct EncodingPriorityScope
{
    private readonly Thread? _thread;
    private readonly ThreadPriority _previousPriority;
    private readonly bool _changed;

    private EncodingPriorityScope(Thread thread, ThreadPriority previousPriority, bool changed)
    {
        _thread = thread;
        _previousPriority = previousPriority;
        _changed = changed;
    }

    public static EncodingPriorityScope EnterBelowNormal()
    {
        var current = Thread.CurrentThread;
        try
        {
            ThreadPriority previous = current.Priority;
            if (previous > ThreadPriority.BelowNormal)
            {
                current.Priority = ThreadPriority.BelowNormal;
                return new EncodingPriorityScope(current, previous, changed: true);
            }
        }
        catch (PlatformNotSupportedException)
        {
        }
        catch (ThreadStateException)
        {
        }
        catch (System.Security.SecurityException)
        {
        }

        return default;
    }

    public void Dispose()
    {
        if (!_changed || _thread is null)
        {
            return;
        }

        try
        {
            _thread.Priority = _previousPriority;
        }
        catch (PlatformNotSupportedException)
        {
        }
        catch (ThreadStateException)
        {
        }
        catch (System.Security.SecurityException)
        {
        }
    }
}
