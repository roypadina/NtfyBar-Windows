using System.Security.Cryptography;
using System.Windows;
using System.Windows.Threading;
using NtfyBar.Core;
using PadinaKit;

namespace NtfyBar.App;

internal static class Program
{
    private const string InstanceName = "NtfyBar";
    private static readonly TimeSpan ToastPatience = TimeSpan.FromSeconds(3);
    private static DateTime _lastErrorToast = DateTime.MinValue;

    [STAThread]
    private static int Main(string[] args)
    {
        try
        {
            var options = StartOptions.Read(args);
            if (options.Action == StartAction.PluginHost)
                return PluginHost.Run(Console.OpenStandardInput(), Console.OpenStandardOutput());
            return Run(options);
        }
        catch (Exception e) when (e is ArgumentException or CryptographicException or IOException or TimeoutException or UnauthorizedAccessException)
        {
            return 1;
        }
    }

    private static int Run(StartOptions options)
    {
        var ui = Dispatcher.CurrentDispatcher;
        var starts = new StartupQueue();
        var messages = new StartMessage(Path.Combine(ConfigStore.DefaultDirectory, "StartRequests"));
        var toast = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var toastStart = options.Action == StartAction.Toast;
        void Activated(string arguments)
        {
            toast.TrySetResult(arguments);
            ui.BeginInvoke(() => starts.Post(model => model.ActivateToast(arguments)));
        }

        // Windows may already be waiting for this process's COM factory. A second process can
        // receive the click that caused it to start, then pass the actual button arguments on.
        if (toastStart) Toasts.Listen(Activated);

        void Receive(string message)
        {
            var request = messages.Take(message);
            if (request?.Options is not { } forwarded || forwarded.Files is null) return;
            ui.BeginInvoke(() => starts.Post(model => model.HandleStart(forwarded, request.ToastArguments)));
        }

        SingleInstance? Claim(StartRequest command)
        {
            var wire = messages.Prepare(command);
            try
            {
                var instance = SingleInstance.Claim(InstanceName, wire, Receive);
                if (instance is not null) messages.Abandon(wire);
                return instance;
            }
            catch
            {
                messages.Abandon(wire);
                throw;
            }
        }

        var request = new StartRequest(options);
        // Cleanup must only run after the other copy has ended.
        var silentClaim = toastStart || options.Action == StartAction.Cleanup;
        using var first = Claim(silentClaim
            ? new(new(StartAction.Background, true, [], null, null)) : request);

        if (first is null)
        {
            if (options.Action == StartAction.Cleanup) return 1;
            if (!toastStart) return 0;
            try { request = request with { ToastArguments = toast.Task.WaitAsync(ToastPatience).GetAwaiter().GetResult() }; }
            catch (TimeoutException) { } // A marker without COM data opens the panel.
            using var retry = Claim(request);
            if (retry is null) return 0;
            messages.Sweep();
            return RunOwner(retry, starts, request, toast.Task);
        }
        if (options.Action == StartAction.Cleanup) return Cleanup.Run();
        if (options.Action == StartAction.Quit) return 0;
        if (!toastStart) Toasts.Listen(Activated);
        messages.Sweep();
        return RunOwner(first, starts, request, toast.Task);
    }

    private static int RunOwner(SingleInstance instance, StartupQueue starts, StartRequest request, Task<string> toast)
    {
        var log = new FileLog(FileLog.DefaultDirectory);
        Toasts.UseLog(log);
        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        Theme.Start(app);
        app.DispatcherUnhandledException += (_, e) =>
        {
            Report(log, e.Exception);
            e.Handled = true;
        };
        AppDomain.CurrentDomain.UnhandledException += (_, e) => log.Error($"fatal error: {Describe(e.ExceptionObject as Exception)}");
        TaskScheduler.UnobservedTaskException += (_, e) =>
        {
            log.Error($"unobserved task error: {Describe(e.Exception)}");
            e.SetObserved();
        };
        AppModel? model = null;
        app.Startup += async (_, _) =>
        {
            try
            {
                var popups = new Popups((content, button) => model!.PerformPopup(content, button), () => model!.ShowHistory());
                model = new AppModel(new ConfigStore(protector: new DpapiProtector(), log: log), log, popups);
                await model.Start(request.Options, instance.StopTaking);
                starts.Ready(model);
                if (request.Options.Action == StartAction.Toast && !toast.IsCompleted)
                {
                    try { await toast.WaitAsync(ToastPatience); }
                    catch (TimeoutException) { model.HandleStart(request.Options); }
                }
            }
            catch (Exception e)
            {
                log.Error($"startup failed: {Describe(e)}");
                app.Shutdown(1);
            }
        };
        app.SessionEnding += (_, _) => model?.EndSession();
        app.Exit += (_, _) =>
        {
            instance.StopTaking();
            model?.Dispose();
        };
        return app.Run();
    }

    /// <summary>A UI-thread exception: logged, at most one toast a minute, the app keeps running (never a dialog loop).</summary>
    private static void Report(ILog log, Exception e)
    {
        log.Error($"unexpected error: {Describe(e)}");
        if (DateTime.UtcNow - _lastErrorToast < TimeSpan.FromMinutes(1)) return;
        _lastErrorToast = DateTime.UtcNow;
        Toasts.Show("NtfyBar hit an unexpected error", @"It keeps running. Details: %LOCALAPPDATA%\NtfyBar\logs");
    }

    /// <summary>Type names and stack only: exception messages can hold message text, paths or the server host.</summary>
    private static string Describe(Exception? e)
    {
        if (e is null) return "unknown";
        var types = string.Join(" <- ", Enumerable.Repeat(e, 1).Concat(Inner(e)).Select(x => x.GetType().FullName));
        return $"{types}{Environment.NewLine}{e.StackTrace}";

        static IEnumerable<Exception> Inner(Exception e)
        {
            for (var x = e.InnerException; x is not null; x = x.InnerException) yield return x;
        }
    }

}
