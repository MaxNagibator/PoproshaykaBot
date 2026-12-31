namespace PoproshaykaBot.Wpf.Views.Tiles;

internal sealed class ChatBrowserLifetime
{
    private bool _suspending;
    private bool _released;
    private Action? _disposeAfterSuspend;

    public async Task SuspendAsync(Func<Task> suspend)
    {
        if (_released || _suspending)
        {
            return;
        }

        _suspending = true;
        try
        {
            await suspend();
        }
        finally
        {
            _suspending = false;
            var dispose = _disposeAfterSuspend;
            _disposeAfterSuspend = null;
            dispose?.Invoke();
        }
    }

    public void Release(Action dispose)
    {
        if (_released)
        {
            return;
        }

        _released = true;
        if (_suspending)
        {
            _disposeAfterSuspend = dispose;
            return;
        }

        dispose();
    }
}
