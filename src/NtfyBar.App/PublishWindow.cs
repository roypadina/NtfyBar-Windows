using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Microsoft.Win32;
using NtfyBar.Core;
using PadinaDesign;
using static PadinaDesign.PD;

namespace NtfyBar.App;

/// <summary>Compose one send to one topic: the message goes first, then each file as its own message.</summary>
internal sealed class PublishWindow : PDWindow
{
    private readonly AppModel _model;
    private readonly List<string> _files = [], _nextFiles = [];
    private readonly TextBox _message = new() { AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, MinHeight = 110, VerticalContentAlignment = VerticalAlignment.Top, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Background = Brushes.Transparent, BorderThickness = new Thickness(0) };
    private readonly PDGroup _fileGroup;
    private readonly PDSaveBar _bar;
    private readonly PDButton _send;
    private Guid? _topic;
    private string _title, _tags = "", _sentTags = "";
    private int _priority = 3;
    private bool _sending, _titleEdited;

    internal bool HasDraft => _message.Text.Length > 0 || _files.Count > 0 || _nextFiles.Count > 0 || _titleEdited || _tags != _sentTags;
    internal bool IsSending => _sending;

    public PublishWindow(AppModel model) : base("Publish", new Border(), 500, 586, resizes: false)
    {
        _model = model;
        _title = model.Engine.Config.Publish.Title;
        var topics = model.Engine.Config.Topics.Where(t => t.Enabled).ToList();
        _topic = model.LastTopic?.Id ?? topics.FirstOrDefault()?.Id;

        PDHint.SetText(_message, "What you want to send");
        _message.Named("Message");
        _message.TextChanged += (_, _) =>
        {
            _message.FlowDirection = Direction(_message.Text);
            Update();
        };
        _fileGroup = new PDGroup("Files", "", new PDButton("Add…", PickFiles, "Choose files, or drop them on this window", small: true, glyph: PDGlyph.Add));
        _send = new PDButton("Send", Send, "Send to the topic (Ctrl+Enter)", PDButtonKind.Filled, glyph: PDGlyph.Send);
        _bar = new PDSaveBar(_send);
        var message = new PDGroup("Message");
        message.Set(new Border { Child = _message, Padding = new Thickness(5, 1, 5, 1) });
        Content = PD.Fill(new PDPane(
            topics.Count == 0
                ? new PDGroup("Topic", new PDNothing("No topics — add one in Settings", PDGlyph.Bell, new PDButton("Add a Topic", () => model.ShowSettings("Topics"), "Settings, Topics", small: true)))
                : new PDGroup("",
                    new PDPicker<Guid>("Topic", topics.Select(t => (t.Id, t.DisplayLabel)), _topic!.Value, t => _topic = t),
                    new PDField("Title", _title, s => { _title = s; _titleEdited = true; }, "none", width: 230),
                    new PDField("Tags", "", s => _tags = s, "extra, comma-separated", width: 230),
                    new PDPicker<int>("Priority", [(1, "1 · Min"), (2, "2 · Low"), (3, "3 · Default"), (4, "4 · High"), (5, "5 · Urgent")], 3, p => _priority = p)),
            message, _fileGroup) { Padding = new Thickness(0, 14, 0, 0) }, bottom: _bar);

        AllowDrop = true;
        // Before the text box, which refuses files.
        PreviewDragOver += (_, e) =>
        {
            if (!e.Data.GetDataPresent(DataFormats.FileDrop)) return;
            (e.Effects, e.Handled) = (_sending ? DragDropEffects.None : DragDropEffects.Copy, true);
        };
        PreviewDrop += (_, e) =>
        {
            if (e.Data.GetData(DataFormats.FileDrop) is not string[] paths) return;
            e.Handled = true;
            AddFiles(paths);
        };
        PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter && Keyboard.Modifiers == ModifierKeys.Control) { e.Handled = true; if (_send.IsEnabled) Send(); }
            else if (e.Key == Key.Escape && _message.Text.Length == 0 && _files.Count == 0) { e.Handled = true; Close(); }
        };
        Closing += (_, e) => { if (_sending && _nextFiles.Count > 0 && !_model.IsEnding) e.Cancel = true; };
        Loaded += (_, _) => _message.Focus();
        Files();
    }

    /// <summary>For pictures.</summary>
    internal void Fill(string message) => _message.Text = message;

    public void AddFiles(IEnumerable<string> paths)
    {
        var all = paths.ToList();
        var target = _sending ? _nextFiles : _files;
        foreach (var p in all.Where(File.Exists)) if (!target.Contains(p, StringComparer.OrdinalIgnoreCase)) target.Add(p);
        if (_sending)
        {
            if (_nextFiles.Count > 0) _bar.Say("Sending… Added files will be ready for the next send.");
            return;
        }
        var folders = all.Count(Directory.Exists);
        Files();
        if (folders > 0) _bar.Say("Folders can't be sent. Zip it first.", PDRole.Fix);
    }

    private void PickFiles()
    {
        var dialog = new OpenFileDialog { Multiselect = true, Title = "Files to send" };
        if (dialog.ShowDialog(this) == true) AddFiles(dialog.FileNames);
    }

    private void Files()
    {
        _fileGroup.Set(_files.Count == 0 ? [new PDNothing("Drop files here, or Add…")]
            : [.. _files.Select(f => new PDLine(Path.GetFileName(f), glyph: PDGlyph.File, control: H(8,
                Text(RecentPanel.Size(new FileInfo(f) is { Exists: true } i ? i.Length : 0), PDFont.Meta, PDColor.SecondaryInk),
                PDButton.OnlyIcon(PDGlyph.Close, $"Remove {Path.GetFileName(f)}", () => { if (!_sending) { _files.Remove(f); Files(); } }, size: 14).Color(Control.ForegroundProperty, PDColor.Accent))))]);
        Update();
    }

    private void Update()
    {
        if (_bar is null) return;
        _fileGroup.IsEnabled = !_sending;
        _send.IsEnabled = !_sending && _topic is not null && (_files.Count > 0 || _message.Text.Trim().Length > 0);
        if (!_sending) _bar.Say("");
    }

    private async void Send()
    {
        if (_sending || _topic is not { } topic) return;
        _sending = true;
        Update();
        _message.IsReadOnly = true;
        _bar.Say("Sending…");
        var draftTags = _tags;
        var tags = draftTags.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        var draft = _message.Text;
        var draftTitle = _title;
        var files = _files.ToArray();
        var r = await _model.PublishAsync(topic, draft, null, files, draftTitle.Trim(), tags, _priority);
        _model.Log.Info($"publish {(r.Ok ? "ok" : "failed")}");
        _sending = false;
        _message.IsReadOnly = false;
        if (r.Ok || r.Progress.Count > 0)
        {
            if (r.Ok)
            {
                if (_title == draftTitle) _titleEdited = false;
                _sentTags = draftTags;
            }
            var remaining = r.Progress.Remaining(draft, null, files);
            _message.Text = r.Ok ? "" : remaining.Text ?? "";
            _files.Clear();
            if (!r.Ok) _files.AddRange(remaining.Files);
            Files();
        }
        var next = _nextFiles.ToArray();
        _nextFiles.Clear();
        if (next.Length > 0) AddFiles(next);
        Update();
        var status = !r.Ok && r.Progress.Count > 0
            ? $"{r.Text}. Only what didn't go out is left to send."
            : r.Text;
        _bar.Say(status, r.Ok ? PDRole.Ready : PDRole.Fix);
        _message.Focus();
    }
}
