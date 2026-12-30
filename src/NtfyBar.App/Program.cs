using System.Security.Cryptography;
using System.Windows;
using System.Windows.Threading;
using NtfyBar.Core;
using PadinaKit;

namespace NtfyBar.App;

internal static class Program
{
    private static readonly TimeSpan ToastPatience = TimeSpan.FromSeconds(3);
    private static DateTime _lastErrorToast = DateTime.MinValue;

    [STAThread]
    private static int Main(string[] args)
    {
        try
        {
            var home = Environment.GetEnvironmentVariable(CliProgram.HomeVariable);
            var test = Environment.GetEnvironmentVariable("NTFYBAR_TEST") == "1";
            if (home is not null || test)
            {
                var result = CliProgram.Run(args, home, false, AppModel.Version, Console.OpenStandardInput,
                    CliWindows.PipeName, CliWindows.Running, requireHome: test).GetAwaiter().GetResult();
                Console.OpenStandardOutput().Write(System.Text.Encoding.UTF8.GetBytes(result.Out));
                Console.OpenStandardError().Write(System.Text.Encoding.UTF8.GetBytes(result.Err));
                return result.Exit;
            }
            var options = StartOptions.Read(args);
            if (options.Action == StartAction.PluginHost)
                return PluginHost.Run(Console.OpenStandardInput(), Console.OpenStandardOutput());
            return Run(options);
        }
        catch (Exception e) when (e is ArgumentException or CryptographicException or IOException or TimeoutException or UnauthorizedAccessException or CliProblem)
        {
            return 1;
        }
    }

    private static int Run(StartOptions options)
    {
        var ui = Dispatcher.CurrentDispatcher;
        var starts = new StartupQueue();
        var directory = ConfigStore.DefaultDirectory;
        var messages = new StartMessage(Path.Combine(directory, "StartRequests"));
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

        (SingleInstance? Instance, bool Accepted) Claim(StartRequest command, bool receiptRequired)
        {
            Guid? receipt = receiptRequired ? messages.RequestReceipt() : null;
            string? wire = null;
            var owner = new TaskCompletionSource<SingleInstance>(TaskCreationOptions.RunContinuationsAsynchronously);
            try
            {
                wire = messages.Prepare(command with { ReceiptId = receipt });
                var instance = SingleInstance.Claim(CliWindows.Instance, wire, Receive);
                if (instance is null)
                {
                    var accepted = receipt is not { } id || messages.WaitForReceipt(id, TimeSpan.FromSeconds(8));
                    if (!accepted) messages.Abandon(wire);
                    return (null, accepted);
                }
                owner.SetResult(instance);
                messages.Abandon(wire);
                if (receipt is { } ownReceipt) messages.WaitForReceipt(ownReceipt, TimeSpan.Zero);
                return (instance, true);
            }
            catch
            {
                if (wire is not null) messages.Abandon(wire);
                if (receipt is { } id) messages.WaitForReceipt(id, TimeSpan.Zero);
                throw;
            }

            void Receive(string message)
            {
                var request = messages.Take(message);
                if (request?.Options is not { } forwarded || forwarded.Files is null) return;
                if (forwarded.Action == StartAction.Quit)
                {
                    if (!messages.Accept(request)) return;
                    // The kit serves one client at a time and calls us before it accepts the next one.
                    owner.Task.GetAwaiter().GetResult().StopTaking();
                    ui.BeginInvoke(() => starts.Post(model => model.HandleStart(forwarded, request.ToastArguments)));
                    return;
                }
                ui.BeginInvoke(() => starts.Post(model =>
                {
                    if (!model.IsEnding && messages.Accept(request)) model.HandleStart(forwarded, request.ToastArguments);
                }));
            }
        }

        var request = new StartRequest(options);
        // Cleanup must only run after the other copy has ended.
        var silentClaim = toastStart || options.Action == StartAction.Cleanup;
        var claim = Claim(silentClaim ? new(new(StartAction.Background, true, [], null, null)) : request, receiptRequired: !silentClaim);
        using var first = claim.Instance;

        if (first is null)
        {
            if (options.Action == StartAction.Cleanup) return 1;
            if (!toastStart) return claim.Accepted ? 0 : 1;
            try { request = request with { ToastArguments = toast.Task.WaitAsync(ToastPatience).GetAwaiter().GetResult() }; }
            catch (TimeoutException) { } // A marker without COM data opens the panel.
            var retried = Claim(request, receiptRequired: true);
            using var retry = retried.Instance;
            if (retry is null) return retried.Accepted ? 0 : 1;
            messages.Sweep();
            return RunOwner(retry, starts, request, toast.Task, directory);
        }
        if (options.Action == StartAction.Cleanup) return Cleanup.Run();
        if (options.Action == StartAction.Quit) return 0;
        if (!toastStart) Toasts.Listen(Activated);
        messages.Sweep();
        return RunOwner(first, starts, request, toast.Task, directory);
    }

    private static int RunOwner(SingleInstance instance, StartupQueue starts, StartRequest request, Task<string> toast,
        string directory)
    {
        var log = new FileLog(FileLog.DefaultDirectory);
        var dispatcher = Dispatcher.CurrentDispatcher;
        var ready = new TaskCompletionSource<AppModel>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var commands = OpenCommands();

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
                model = new AppModel(new ConfigStore(directory, new DpapiProtector(), log), log, popups);
                await model.Start(request.Options, instance.StopTaking);
                ready.SetResult(model);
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

        CliPipeHost? OpenCommands()
        {
            try
            {
                return new CliPipeHost(CliWindows.PipeName(directory), (command, input, stop) =>
                    dispatcher.InvokeAsync(() => ready.Task.Result.RunCommand(command, input, stop),
                        DispatcherPriority.Normal, stop).Task.Unwrap(), () => ready.Task.IsCompletedSuccessfully);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                log.Warn($"command pipe could not start ({e.GetType().Name})");
                return null;
            }
        }
    }

    /// <summary>A UI-thread exception: logged, at most one toast a minute, the app keeps running (never a dialog loop).</summary>
    private static void Report(ILog log, Exception e)
    {
        log.Error($"unexpected error: {Describe(e)}");
        if (DateTime.UtcNow - _lastErrorToast < TimeSpan.FromMinutes(1)) return;
        _lastErrorToast = DateTime.UtcNow;
        Toasts.Show(new("NtfyBar hit an unexpected error", @"It keeps running. Details: %LOCALAPPDATA%\NtfyBar\logs", null, null, false, null));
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
