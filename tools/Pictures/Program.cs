using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using NtfyBar.App;
using NtfyBar.Core;
using PadinaDesign;

namespace Pictures;

/// <summary>
/// Draws every window of the app to PNG files, light and dark, with invented data: <c>Pictures &lt;folder&gt; [name …] [--scale 1.5]</c>.
/// No window opens and nothing is sent: the app talks to a server made up here.
/// </summary>
internal static class Program
{
    private static readonly string Work = Directory.CreateTempSubdirectory("ntfybar-pictures").FullName;

    [STAThread]
    private static int Main(string[] args)
    {
        var list = args.ToList();
        var scale = 2.0;
        if (list.IndexOf("--scale") is >= 0 and var at)
        {
            scale = double.Parse(list[at + 1], System.Globalization.CultureInfo.InvariantCulture);
            list.RemoveRange(at, 2);
        }
        var folder = list.Count > 0 ? list[0] : "pictures";
        var only = list.Skip(1).ToHashSet();
        Directory.CreateDirectory(folder);
        System.Globalization.CultureInfo.CurrentCulture = System.Globalization.CultureInfo.GetCultureInfo("en-GB");
        Theme.Start(new Application(), dark: false);
        SynchronizationContext.SetSynchronizationContext(new System.Windows.Threading.DispatcherSynchronizationContext());
        var failed = 0;
        foreach (var dark in new[] { false, true })
        {
            PDLook.Use(dark);
            foreach (var (name, make, width, height, title) in All)
            {
                if (only.Count > 0 && !only.Contains(name)) continue;
                try
                {
                    PDPicture.Save(make(), Path.Combine(folder, $"{name}-{(dark ? "dark" : "light")}.png"), width, height, scale, title, rounded: true);
                }
                catch (Exception e)
                {
                    failed++;
                    Console.WriteLine($"{name}: {e}");
                }
            }
        }
        Directory.Delete(Work, true);
        return failed;
    }

    private static readonly Guid[] Topics = [Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid()];

    private const double W = RecentPanel.Width0, H = RecentPanel.Height0;

    private static readonly (string, Func<FrameworkElement>, double, double, string?)[] All =
    [
        ("panel", () => Panel(Model()), W, H, null),
        ("panel-mac", () => Panel(Model(then: m => m.Recent.Load([.. m.Recent.Items.Where(i => i.Id is "m1" or "m4" or "m6" or "m7" or "m8")]))), W, H, null),
        ("panel-open", () => Panel(Model(), p => p.Show(open: "m2")), W, H, null),
        ("panel-empty", () => Panel(Model(messages: false)), W, H, null),
        ("panel-new", () => Panel(Model(messages: false, topics: false)), W, H, null),
        ("panel-filter", () => Panel(Model(), p => p.Show(unreadOnly: true, search: "sails")), W, H, null),
        ("panel-offline", () => Panel(Model(answer: HttpStatusCode.BadGateway)), W, H, null),
        ("panel-refused", () => Panel(Model(answer: HttpStatusCode.Unauthorized)), W, H, null),
        ("panel-paused", () => Panel(Model(Quiet), p => p.Show(topic: Topics[1])), W, H, null),
        ("panel-hebrew", () => Panel(Model(hebrew: true)), W, H, null),
        ("settings-general", () => Settings("General"), 940, 700, "NtfyBar Settings"),
        ("settings-general-off", () => Settings("General", Model(c => c.PausedUntil = MuteTime.Always, allowed: false)), 940, 700, "NtfyBar Settings"),
        ("settings-topics", () => Settings("Topics"), 940, 700, "NtfyBar Settings"),
        ("settings-topics-none", () => Settings("Topics", Model(topics: false)), 940, 700, "NtfyBar Settings"),
        ("settings-servers", () => Settings("Servers"), 940, 700, "NtfyBar Settings"),
        ("settings-about", () => Settings("About"), 940, 700, "NtfyBar Settings"),
        ("publish", () => Publish("The nightly backup finished.", true), 520, 690, "Publish"),
        ("publish-empty", () => Publish("", false), 520, 690, "Publish"),
        ("welcome", () => Welcome.Setup(Model(topics: false), () => { }, () => { }), Welcome.Width, 0, "Welcome"),
        ("welcome-sign-in", () => Welcome.Setup(Model(topics: false), () => { }, () => { }, e => (e.Url, e.Type, e.User) = ("https://ntfy.example", AuthTypes.Basic, "sam")), Welcome.Width, 0, "Welcome"),
        ("welcome-ready", () => Welcome.Ready(Model(), () => { }), Welcome.Width, 0, "Welcome"),
    ];

    private static void Quiet(AppConfig c) => c.PausedUntil = c.Topics[1].MutedUntil = MuteTime.Always;


    private static FrameworkElement Panel(AppModel model, Action<RecentPanel>? then = null)
    {
        var p = new RecentPanel(model);
        then?.Invoke(p);
        return p;
    }

    private static FrameworkElement Settings(string page, AppModel? model = null) => Take(new SettingsWindow(model ?? Model(), page));

    private static FrameworkElement Publish(string message, bool files)
    {
        var w = new PublishWindow(Model());
        w.Fill(message);
        if (files)
        {
            var file = Path.Combine(Work, "backup-report.pdf");
            File.WriteAllBytes(file, new byte[182_000]);
            w.AddFiles([file]);
        }
        return Take(w);
    }

    /// <summary>A window's content without the window.</summary>
    private static FrameworkElement Take(Window w)
    {
        var content = (FrameworkElement)w.Content;
        w.Content = null;
        return content;
    }

    private static AppModel Model(Action<AppConfig>? change = null, bool messages = true, bool topics = true, bool hebrew = false, bool allowed = true, HttpStatusCode answer = HttpStatusCode.OK, Action<AppModel>? then = null)
    {
        var store = new ConfigStore(Path.Combine(Work, Guid.NewGuid().ToString("N")));
        var model = new AppModel(store, NullLog.Instance, new MadeUpServer(answer)) { AskWindows = () => allowed };
        var c = new AppConfig { LaunchAtLogin = true, DownloadDir = @"C:\Users\Sam\Downloads\NtfyBar", Servers = [new ServerConfig { Url = "https://ntfy.sh" }] };
        if (topics)
        {
            c.Servers = [new ServerConfig { Url = "https://ntfy.example", Auth = ServerAuth.WithBasic("sam", "made-up") }, new ServerConfig { Url = "https://ntfy.sh" }];
            c.Topics =
            [
                new TopicConfig { Id = Topics[0], ServerId = c.Servers[0].Id, Topic = "ntfybar-9f3a1c7b2e", Label = "Clipboard", CopyToClipboard = true, DownloadAttachments = true, CopyAttachment = true },
                new TopicConfig { Id = Topics[1], ServerId = c.Servers[0].Id, Topic = "home-server-4c2e", Label = "Home server" },
                new TopicConfig { Id = Topics[2], ServerId = c.Servers[1].Id, Topic = "ci-builds-77d1", Label = "CI builds" },
                new TopicConfig { Id = Topics[3], ServerId = c.Servers[0].Id, Topic = "backups-51ab", Label = "Backups", Enabled = false },
            ];
            c.Publish.LastTopicId = Topics[0];
        }
        c.Publish.Title = "Office PC";
        change?.Invoke(c);
        model.Update(x => (x.Servers, x.Topics, x.Publish, x.DownloadDir, x.LaunchAtLogin, x.PausedUntil) = (c.Servers, c.Topics, c.Publish, c.DownloadDir, c.LaunchAtLogin, c.PausedUntil));
        if (messages && topics) model.Recent.Load(Messages(model.Engine.Config, hebrew));
        then?.Invoke(model);
        // The made-up server's answers arrive on this thread.
        var until = DateTime.UtcNow.AddMilliseconds(250);
        while (DateTime.UtcNow < until) Application.Current.Dispatcher.Invoke(() => Thread.Sleep(5), System.Windows.Threading.DispatcherPriority.ApplicationIdle);
        return model;
    }

    private static IEnumerable<RecentItem> Messages(AppConfig c, bool hebrew)
    {
        var today = new DateTimeOffset(DateTime.Today.AddHours(19).AddMinutes(33));
        RecentItem Make(string id, int topic, double hoursAgo, string? title, string text, int priority = 3, bool read = false, ClipKind kind = ClipKind.Text, NtfyAttachment? file = null, Handling handling = Handling.Live, string? click = null, bool saved = false, string tag = "") =>
            new(new IncomingMessage(c.Topics[topic].ServerId, c.Topics[topic], new NtfyMessage { Id = id, Time = today.AddHours(-hoursAgo).ToUnixTimeSeconds(), Event = "message", Title = title, Message = text, Priority = priority, Attachment = file, Click = click, Tags = tag.Length > 0 ? [tag] : [] }, kind, handling, false, today))
            { Read = read || handling == Handling.OwnEcho, Path = saved ? @"C:\Users\Sam\Downloads\NtfyBar\" + file!.Name : null };
        if (hebrew)
        {
            yield return Make("h1", 0, 0, null, "אפשר להביא חלב, לחם וביצים בדרך הביתה? תודה!");
            yield return Make("h5", 1, 0.2, "🚚 המשלוח בדרך אליך", "החבילה 📦 תגיע היום בין 14:00 ל-16:00. אם אין אף אחד בבית אפשר לבקש מהשליח להשאיר אותה אצל השכנים, או לתאם מועד אחר באתר. ✅", tag: "warning");
            yield return Make("h2", 1, 0.5, "הגיבוי הסתיים", "1,204 קבצים, בלי שגיאות. הגיבוי הבא מתוכנן למחר בשעה 02:00.");
            yield return Make("h3", 2, 1, "A title that a script made out of a whole sentence, and that does not fit", "https://example.com/a/very/long/address/without/any/spaces/that/must/not/push/the/card/wider/than/the/panel?because=it&has=many&parts=in&it=yes", click: "https://example.com");
            yield return Make("h4", 0, 2, null, "חשבונית.pdf", kind: ClipKind.File, file: new("חשבונית דצמבר 2026.pdf", "https://ntfy.example/file/h4.pdf", "application/pdf", 88_000, null), saved: true);
            yield break;
        }
        yield return Make("m1", 1, 0, "Disk almost full", "Volume 1 is at 94%. The nightly snapshot may fail.", 5, click: "https://nas.example/storage", tag: "warning");
        yield return Make("m2", 0, 0.4, null, "Meeting notes: move the regatta to Saturday, ask Dana about the sails, and book the harbour for the whole weekend before Friday noon. The second boat needs a new mast; the order takes two weeks.");
        yield return Make("m3", 0, 0.75, null, "", kind: ClipKind.Image, file: new("IMG_2041.jpg", "https://ntfy.example/file/m3.jpg", "image/jpeg", 2_140_000, null), saved: true, read: true);
        yield return Make("m4", 2, 1.1, "main deployed", "Build #482 passed and went live in 3 m 12 s.", click: "https://ci.example/482", tag: "white_check_mark", read: true);
        yield return Make("m5", 0, 1.3, "Office PC", "https://example.com/tickets/482", handling: Handling.OwnEcho);
        yield return Make("m6", 3, 1.5, "Backup finished", "1,204 files, 3.1 GB, no errors.", 2, read: true, tag: "floppy_disk");
        yield return Make("m7", 1, 2.2, "Door sensor offline", "Front door sensor hasn't reported for 15 minutes.", 4, read: true, handling: Handling.Missed, tag: "door");
        yield return Make("m8", 2, 21, "Tests failed on feature-branch", "2 of 318 tests failed: SyncTests.testRetry, SyncTests.testBackoff", 4, read: true, tag: "x");
        yield return Make("m9", 0, 23, null, "", kind: ClipKind.ExpiredAttachment, file: new("floor-plan.pdf", "https://ntfy.example/file/m9.pdf", "application/pdf", 640_000, 1), read: true);
    }

    /// <summary>Answers a stream with "open" and then stays quiet, or refuses.</summary>
    private sealed class MadeUpServer(HttpStatusCode answer) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) => Task.FromResult(new HttpResponseMessage(answer)
        {
            RequestMessage = request,
            Content = answer == HttpStatusCode.OK ? new StreamContent(new Open()) : new StringContent(""),
        });

        private sealed class Open : Stream
        {
            private readonly MemoryStream _first = new(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new { id = "o", time = DateTimeOffset.UtcNow.ToUnixTimeSeconds(), @event = "open", topic = "x" }) + "\n"));

            public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
            {
                var n = _first.Read(buffer.Span);
                if (n == 0) await Task.Delay(Timeout.Infinite, ct);
                return n;
            }

            public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken ct) => ReadAsync(buffer.AsMemory(offset, count), ct).AsTask();
            public override int Read(byte[] buffer, int offset, int count) => _first.Read(buffer, offset, count);
            public override bool CanRead => true;
            public override bool CanSeek => false;
            public override bool CanWrite => false;
            public override long Length => throw new NotSupportedException();
            public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
            public override void Flush() { }
            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
            public override void SetLength(long value) => throw new NotSupportedException();
            public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        }
    }
}
