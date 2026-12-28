using System.Diagnostics;
using System.Runtime.ExceptionServices;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using NtfyBar.App;
using PadinaDesign;

[assembly: CollectionBehavior(DisableTestParallelization = true)]

namespace NtfyBar.App.Tests;

/// <summary>The WPF thread and controls shared by the tests.</summary>
internal static class Ui
{
    private static readonly Lazy<Dispatcher> ThreadDispatcher = new(Start);
    private static ExceptionDispatchInfo? _unhandled;

    private static Dispatcher Start()
    {
        var ready = new TaskCompletionSource<Dispatcher>();
        var thread = new Thread(() =>
        {
            try
            {
                var dispatcher = Dispatcher.CurrentDispatcher;
                var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
                Theme.Start(app, dark: false);
                PDLook.Still = true;
                app.DispatcherUnhandledException += (_, e) =>
                {
                    _unhandled ??= ExceptionDispatchInfo.Capture(e.Exception);
                    e.Handled = true;
                };
                ready.SetResult(dispatcher);
            }
            catch (Exception e)
            {
                ready.SetException(e);
                return;
            }
            Dispatcher.Run();
        }) { IsBackground = true, Name = "WPF tests" };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return ready.Task.GetAwaiter().GetResult();
    }

    /// <summary>Runs on the STA and returns any exception to the test runner.</summary>
    public static void Run(Action test) => ThreadDispatcher.Value.InvokeAsync(() =>
    {
        Pump();
        test();
        Pump();
    }).Task.GetAwaiter().GetResult();

    /// <summary>Handles pending layout, Loaded events and continuations.</summary>
    public static void Pump()
    {
        Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
        var error = _unhandled;
        _unhandled = null;
        error?.Throw();
    }

    /// <summary>Pumps until the UI reflects the expected result.</summary>
    public static void Until(Func<bool> ready, string expected)
    {
        var elapsed = Stopwatch.StartNew();
        do
        {
            Pump();
            if (ready()) return;
            Thread.Sleep(10);
        } while (elapsed.Elapsed < TimeSpan.FromSeconds(10));
        Assert.Fail($"Timed out waiting for {expected}.");
    }

    /// <summary>Walks both trees because templates and item containers use different parents.</summary>
    public static IEnumerable<T> Parts<T>(DependencyObject root) where T : DependencyObject => Walk(root, []).OfType<T>();

    private static IEnumerable<DependencyObject> Walk(DependencyObject part, HashSet<DependencyObject> seen)
    {
        if (!seen.Add(part)) yield break;
        yield return part;
        foreach (var child in LogicalTreeHelper.GetChildren(part).OfType<DependencyObject>())
            foreach (var found in Walk(child, seen)) yield return found;
        if (part is Visual)
            for (var i = 0; i < VisualTreeHelper.GetChildrenCount(part); i++)
                foreach (var found in Walk(VisualTreeHelper.GetChild(part, i), seen)) yield return found;
    }

    /// <summary>Finds a control by the words a user or screen reader gets.</summary>
    public static T Find<T>(DependencyObject root, string name) where T : DependencyObject =>
        Assert.Single(Parts<T>(root), p => AutomationProperties.GetName(p) == name || p is ContentControl { Content: string text } && text == name);

    /// <summary>Returns the text blocks in the content.</summary>
    public static IEnumerable<string> Words(DependencyObject root) => Parts<TextBlock>(root).Select(t => t.Text);

    /// <summary>Raises the button's Click event without sending input.</summary>
    public static void Click(DependencyObject root, string name)
    {
        var button = Find<ButtonBase>(root, name);
        Assert.True(button.IsEnabled, $"{name} is disabled.");
        Assert.Equal(Visibility.Visible, button.Visibility);
        button.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
        Pump();
    }

    /// <summary>Selects a list or combo box item through the control's normal selection event.</summary>
    public static void Select(DependencyObject root, string control, string item)
    {
        var list = Find<Selector>(root, control);
        list.SelectedItem = Find<ContentControl>(list, item);
        Pump();
    }

    /// <summary>Chooses a command from the same menu entries the UI uses, without opening a popup.</summary>
    public static void ChooseMenu(IEnumerable<PDMenuEntry?> entries, string name)
    {
        var menu = PDMenu.Make(entries);
        var item = Assert.Single(menu.Items.OfType<MenuItem>(), i => AutomationProperties.GetName(i) == name);
        Assert.True(item.IsEnabled);
        item.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
        Pump();
    }
}

/// <summary>Loads and lays out window content in a hidden source, as the picture tool does.</summary>
internal sealed class HiddenView : IDisposable
{
    private readonly Window? _window;
    private readonly Border _root;

    public FrameworkElement Content { get; }
    public HwndSource Source { get; }

    public HiddenView(Window window, double width, double height) : this(Take(window), width, height) => _window = window;

    public HiddenView(FrameworkElement content, double width, double height)
    {
        Content = content;
        _root = new Border { Child = content, Width = width, Height = height, UseLayoutRounding = true };
        Source = new HwndSource(new HwndSourceParameters("WPF tests")
        {
            Width = 10, Height = 10, WindowStyle = unchecked((int)0x80000000), PositionX = -32000, PositionY = -32000,
        }) { RootVisual = _root };
        var size = new Size(width, height);
        _root.Measure(size);
        _root.Arrange(new Rect(size));
        _root.UpdateLayout();
        Ui.Pump();
        _root.Arrange(new Rect(size));
        _root.UpdateLayout();
    }

    private static FrameworkElement Take(Window window)
    {
        var content = (FrameworkElement)window.Content;
        window.Content = null;
        return content;
    }

    public void Dispose()
    {
        if (Content is RecentPanel panel) panel.Closed();
        if (Content is HistoryView history) history.Closed();
        _root.Child = null;
        Source.Dispose();
        _window?.Close();
    }
}
