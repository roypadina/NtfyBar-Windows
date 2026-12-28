namespace NtfyBar.App;

/// <summary>Both IPC requests and COM callbacks meet here on the dispatcher, even before the model is ready.</summary>
internal sealed class StartupQueue
{
    private readonly Queue<Action<AppModel>> waiting = new();
    private AppModel? model;
    private bool draining;

    internal void Post(Action<AppModel> request)
    {
        waiting.Enqueue(request);
        Drain();
    }

    internal void Ready(AppModel live)
    {
        model = live;
        Drain();
    }

    private void Drain()
    {
        if (model is not { } live || draining) return;
        draining = true;
        try
        {
            while (waiting.TryDequeue(out var request)) request(live);
        }
        finally { draining = false; }
    }
}
