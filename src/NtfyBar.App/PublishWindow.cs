using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Microsoft.Win32;
using NtfyBar.Core;
using PadinaDesign;
using PadinaKit;
using static PadinaDesign.PD;

namespace NtfyBar.App;

/// <summary>Compose one send to one topic: the message goes first, then each file as its own message.</summary>
internal sealed class PublishWindow : PDWindow
{
    private readonly AppModel _model;
    private readonly List<string> _files = [], _nextFiles = [];
    private readonly TextBox _message = new() { AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, MinHeight = 110, VerticalContentAlignment = VerticalAlignment.Top, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Background = Brushes.Transparent, BorderThickness = new Thickness(0) };
    private readonly PDGroup _fileGroup;
    private readonly Border _details = new();
    private readonly PDSaveBar _bar;
    private readonly PDButton _send;
    private Guid? _topic;
    private string _title, _sentTitle, _tags = "", _sentTags = "";
    private int _priority = 3, _sentPriority = 3;
    private bool _sending, _titleEdited, _commandTopic, _topicWasAvailable;
    private string? _commandIdentity;

    internal bool HasDraft => _message.Text.Length > 0 || _files.Count > 0 || _nextFiles.Count > 0
        || _titleEdited || _tags != _sentTags || _priority != _sentPriority;
    internal bool HoldsCommandDraft => _message.Text.Length > 0 || _files.Count > 0 || _nextFiles.Count > 0 ||
        _title != _model.Engine.Config.Publish.Title && _title != _sentTitle ||
        _tags.Length > 0 && _tags != _sentTags || _priority != 3 && _priority != _sentPriority;
    internal bool IsSending => _sending;
    internal PublishDraft? Draft => HasDraft ? new(_message.Text, [.. _files, .. _nextFiles], _title, _tags, _priority, _topic,
        _commandTopic, _commandIdentity) : null;

    public PublishWindow(AppModel model, PublishDraft? draft = null) : base("Publish", new Border(), 500, 586, resizes: false)
    {
        _model = model;
        _sentTitle = model.Engine.Config.Publish.Title;
        _title = draft?.Title ?? _sentTitle;
        if (draft is not null)
        {
            (_topic, _tags, _priority) = (draft.TopicId, draft.Tags, draft.Priority);
            (_commandTopic, _commandIdentity) = (draft.CommandTopic, draft.CommandIdentity);
            _titleEdited = _title != model.Engine.Config.Publish.Title;
            _message.Text = draft.Message;
            _message.FlowDirection = Direction(draft.Message);
            _files.AddRange(draft.Files);
        }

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
        Content = PD.Fill(new PDPane(_details, message, _fileGroup) { Padding = new Thickness(0, 14, 0, 0) }, bottom: _bar);
        RefreshTopics();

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
        Closing += (_, e) =>
        {
            // Also while quitting: the last save still reads this window.
            if (_model.IsDisposed || !IsLoaded || !HasDraft && !_sending) return;
            e.Cancel = true;
            if (IsVisible) Hide();
        };
        IsVisibleChanged += (_, _) => { if (IsVisible) RefreshTopics(); };
        Loaded += (_, _) => _message.Focus();
        Files();
    }

    private void RefreshTopics()
    {
        if (!_titleEdited) _title = _model.Engine.Config.Publish.Title;
        var topics = _model.Engine.Config.Topics.Where(t => t.Enabled).ToList();
        if (!_commandTopic && !HasDraft && !_sending && !topics.Any(t => t.Id == _topic))
            _topic = _model.Engine.Config.SendTopic?.Id ?? topics.FirstOrDefault()?.Id;
        var choices = topics.Select(t => (t.Id, t.DisplayLabel)).ToList();
        _topicWasAvailable = CanUseTopic;
        var selected = _topicWasAvailable ? _topic!.Value : Guid.Empty;
        if (selected == Guid.Empty && topics.Count > 0) choices.Insert(0, (Guid.Empty, "Choose a topic"));
        _details.Child = topics.Count > 0
            ? new PDGroup("",
                new PDPicker<Guid>("Topic", choices, selected, t =>
                {
                    _topic = t == Guid.Empty ? null : t;
                    _commandTopic = false;
                    _commandIdentity = null;
                    _topicWasAvailable = CanUseTopic;
                    Update();
                }),
                new PDField("Title", _title, s => { _title = s; _titleEdited = true; }, "none", width: 230),
                new PDField("Tags", _tags, s => _tags = s, "extra, comma-separated", width: 230),
                new PDPicker<int>("Priority", [(1, "1 · Min"), (2, "2 · Low"), (3, "3 · Default"), (4, "4 · High"), (5, "5 · Urgent")], _priority, p => _priority = p))
            : new PDGroup(HasDraft || _commandTopic ? "Choose a topic" : "Topic", new PDNothing("No topics — add one in Settings", PDGlyph.Bell, new PDButton("Add a Topic",
                () => _model.ShowSettings("Topics"), "Settings, Topics", small: true)));
        _send.IsEnabled = CanSend;
    }

    internal void SetCommandDraft(PublishDraft draft)
    {
        (_topic, _title, _tags, _priority) = (draft.TopicId, draft.Title, draft.Tags, draft.Priority);
        (_commandTopic, _commandIdentity) = (draft.CommandTopic, draft.CommandIdentity);
        _titleEdited = _title != _model.Engine.Config.Publish.Title;
        _message.Text = draft.Message;
        _files.AddRange(draft.Files);
        RefreshTopics();
        Files();
    }

    internal void RefreshTopic()
    {
        if (_topicWasAvailable != CanUseTopic) RefreshTopics();
    }

    internal void RefreshDefaultTitle()
    {
        if (!_titleEdited) RefreshTopics();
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
        if (FileWindow.Show(dialog, this, saves: false)) AddFiles(dialog.FileNames);
    }

    private void Files()
    {
        _fileGroup.Set(_files.Count == 0 ? [new PDNothing("Drop files here, or Add…")]
            : [.. _files.Select(f => new PDLine(Path.GetFileName(f), glyph: PDGlyph.File, control: H(8,
                Text(RecentPanel.Size(new FileInfo(f) is { Exists: true } i ? i.Length : 0), PDFont.Meta, PDColor.SecondaryInk),
                PDButton.OnlyIcon(PDGlyph.Close, $"Remove {Path.GetFileName(f)}", () => { if (!_sending) { _files.Remove(f); Files(); } }, size: 14).Color(Control.ForegroundProperty, PDColor.Accent))))]);
        Update();
    }

    private bool CanUseTopic => _topic is { } id && _model.Engine.Config.Topic(id) is { Enabled: true } topic &&
        (!_commandTopic || _commandIdentity is not null && _commandIdentity == _model.Engine.Config.CommandIdentity(topic));

    private bool CanSend => !_sending && CanUseTopic && (_files.Count > 0 || !string.IsNullOrWhiteSpace(_message.Text));

    private void Update()
    {
        _fileGroup.IsEnabled = !_sending;
        _send.IsEnabled = CanSend;
        if (!_sending) _bar.Say("");
    }

    private async void Send()
    {
        if (!CanSend || _topic is not { } topic) return;
        _sending = true;
        Update();
        _message.IsReadOnly = true;
        _bar.Say("Sending…");
        var draftTags = _tags;
        var tags = draftTags.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        var draft = _message.Text;
        var draftTitle = _title;
        var files = _files.ToArray();
        var priority = _priority;
        var filesRemoved = 0;
        var textRemoved = false;
        SendOutcome r;
        try { r = await _model.PublishAsync(topic, draft, null, files, draftTitle.Trim(), tags, priority, Sent, excludeDataFiles: true); }
        finally
        {
            _sending = false;
            _message.IsReadOnly = false;
            foreach (var file in _nextFiles)
                if (!_files.Contains(file, StringComparer.OrdinalIgnoreCase)) _files.Add(file);
            _nextFiles.Clear();
            Files();
        }
        _model.Log.Info($"publish {(r.Ok ? "ok" : "failed")}");
        var status = !r.Ok && r.Progress.Count > 0
            ? $"{r.Text}. Only what didn't go out is left to send."
            : r.Text;
        _bar.Say(status, r.Ok ? PDRole.Ready : PDRole.Fix);
        if (IsVisible) _message.Focus();

        // The send awaits on the dispatcher, so each acknowledgement changes the draft before the next part.
        void Sent(SendProgress progress)
        {
            var finished = progress.FilesSent == files.Length && (progress.TextSent || string.IsNullOrWhiteSpace(draft));
            if (!textRemoved && (progress.TextSent || finished))
            {
                textRemoved = true;
                if (_message.Text == draft) _message.Clear();
            }
            if (progress.FilesSent > filesRemoved)
            {
                _files.RemoveRange(0, progress.FilesSent - filesRemoved);
                filesRemoved = progress.FilesSent;
                Files();
            }
            if (!finished) return;
            if (_title == draftTitle) _titleEdited = false;
            _sentTitle = draftTitle;
            _sentTags = draftTags;
            _sentPriority = priority;
        }
    }
}
