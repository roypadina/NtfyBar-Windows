using PadinaDesign;

namespace NtfyBar.App;

/// <summary>The last change that can be undone from either message view.</summary>
internal sealed class UndoOffer : IDisposable
{
    public sealed record Offer(string Text, string Tip, Action Run);
    private readonly PDLater _timer;

    public Offer? Current { get; private set; }
    public event Action? Changed;

    public UndoOffer() => _timer = new(TimeSpan.FromSeconds(10), Clear);

    public void Show(string text, string tip, Action run)
    {
        Current = new(text, tip, run);
        _timer.Start();
        Changed?.Invoke();
    }

    public void Undo()
    {
        var run = Current?.Run;
        Clear();
        run?.Invoke();
    }

    public void Clear()
    {
        _timer.Stop();
        if (Current is null) return;
        Current = null;
        Changed?.Invoke();
    }

    public void Dispose() => _timer.Stop();
}
