using System.Windows;
using System.Windows.Controls;
using NtfyBar.Core;
using PadinaDesign;
using static PadinaDesign.PD;

namespace NtfyBar.App;

/// <summary>A server being edited. An untouched sign-in can reuse a saved secret.</summary>
internal sealed class ServerEdit
{
    public Guid Id { get; }
    public bool IsNew { get; }
    public bool Dirty { get; set; }
    private string _url;
    public string Url
    {
        get => _url;
        set
        {
            if (!SameOrigin(_url, value)) (Pass, Token) = ("", "");
            _url = value;
        }
    }
    public string Type { get; set; }
    public string User { get; set; }
    public string Pass { get; set; } = "";
    public string Token { get; set; } = "";
    private readonly ServerConfig _original;
    private readonly bool _secretRequired;
    private ServerAuth Saved => _original.Auth;

    public ServerEdit(ServerConfig server, bool isNew = false)
    {
        (Id, IsNew, Dirty, _url, Type, User, _original) = (server.Id, isNew, isNew, server.Url, server.Auth.Type, server.Auth.User ?? "", server);
    }

    public ServerEdit(ServerConfig server, ServerDraft draft) : this(server, draft.IsNew)
    {
        (_url, Type, User, _secretRequired, Dirty) = (draft.Url ?? Url, draft.Type ?? Type, draft.User ?? User, draft.SecretTyped, true);
    }

    public bool HasTypedSecret => Pass.Length > 0 || Token.Length > 0;
    /// <summary>Only what was changed: the rest follows the saved server.</summary>
    public ServerDraft ToDraft() => new(Id, IsNew, Url == _original.Url ? null : Url, Type == Saved.Type ? null : Type,
        Type != AuthTypes.Basic || User == (Saved.User ?? "") ? null : User, _secretRequired || HasTypedSecret);

    public bool HasPass => !_secretRequired && SameOrigin(Url, _original.Url) && Saved is { Type: AuthTypes.Basic, Pass.Length: > 0 };
    public bool HasToken => !_secretRequired && SameOrigin(Url, _original.Url) && Saved is { Type: AuthTypes.Token, Token.Length: > 0 };
    internal bool AddressChanged => Url != _original.Url
        && !Equals(ServerConfig.ValidatedUri(Url), _original.BaseUri);

    internal static bool SameOrigin(string first, string second) =>
        ServerConfig.ValidatedUri(first) is { } a && ServerConfig.ValidatedUri(second) is { } b
        && AttachmentDownloader.SameOrigin(a, b);

    /// <summary>The server as it would be saved, or what is missing.</summary>
    public (ServerConfig? Server, string Problem) Build(ServerConfig? latest = null)
    {
        var current = latest ?? _original;
        var url = AddressChanged ? Url : current.Url;
        var type = !_secretRequired && Type == Saved.Type ? current.Auth.Type : Type;
        var user = User == (Saved.User ?? "") ? current.Auth.User ?? "" : User;
        if (ServerConfig.ValidatedUri(url) is null) return (null, "That is not a server address. Example: https://ntfy.example");
        var currentAuth = SameOrigin(url, current.Url) ? current.Auth : new ServerAuth();
        var keepSavedSecret = !_secretRequired && currentAuth.Type == type;
        var typedHere = SameOrigin(url, Url);
        ServerAuth auth;
        switch (type)
        {
            case AuthTypes.Basic:
                var pass = typedHere && Pass.Length > 0 ? Pass : keepSavedSecret ? currentAuth.Pass : null;
                if (user.Trim().Length == 0 || string.IsNullOrEmpty(pass)) return (null, "Enter the username and the password.");
                auth = ServerAuth.WithBasic(user.Trim(), pass);
                break;
            case AuthTypes.Token:
                var token = typedHere && Token.Trim().Length > 0 ? Token.Trim() : keepSavedSecret ? currentAuth.Token : null;
                if (string.IsNullOrEmpty(token)) return (null, "Enter the access token.");
                auth = ServerAuth.WithToken(token);
                break;
            default:
                auth = new ServerAuth();
                break;
        }
        auth.Extra = currentAuth.Extra;
        return (new ServerConfig { Id = Id, Url = url.Trim(), Auth = auth, Extra = current.Extra }, "");
    }
}

internal sealed partial class SettingsWindow
{
    // ---- Servers ----

    private UIElement Servers()
    {
        var edits = _model.Edits;
        edits.PruneRemoved("Servers");
        var pending = edits.Servers.Values.FirstOrDefault(e => e.IsNew);
        if (edits.Server is not { } chosen || (edits.ServerRemoved(chosen) && edits.Servers.GetValueOrDefault(chosen)?.Dirty != true))
            edits.Server = pending?.Id ?? Engine.Config.Servers.FirstOrDefault()?.Id;
        bool InUse(string id) => Engine.Config.Topics.Any(t => $"{t.ServerId}" == id);
        var list = new PDList("Servers", id => { edits.Server = Guid.Parse(id); _pages.Refresh(fromTop: true); }, "Add a server", AddServer, "Remove this server", id => RemoveServer(Guid.Parse(id)), id => !InUse(id), "A topic still uses this server: remove or move the topic first");
        list.Set(Engine.Config.Servers.Select(s => new PDListItem($"{s.Id}", Host(s), s.Auth.Type switch { AuthTypes.Basic => "Username and password", AuthTypes.Token => "Access token", _ => "No sign-in" }, PDGlyph.Globe))
            .Concat(pending is null ? [] : [new PDListItem($"{pending.Id}", "New server", "Not saved yet", PDGlyph.Globe)]), $"{edits.Server}");
        if (edits.Server is { } removed && edits.ServerRemoved(removed))
            return Beside(list, RemovedEditor("This server was removed from config.json.", () => edits.Servers.Remove(removed)));
        return edits.Server is { } id ? Beside(list, ServerEditor(id))
            : new PDEmpty("No server yet", "Add your own ntfy server, or https://ntfy.sh.", PDGlyph.Globe, PDRole.News, new PDButton("Add a Server", AddServer, "Its address and your sign-in", PDButtonKind.Filled));
    }

    private void AddServer()
    {
        var edits = _model.Edits;
        if (edits.Servers.Values.FirstOrDefault(e => e.IsNew) is not { } edit)
        {
            edit = new ServerEdit(new ServerConfig { Url = "" }, isNew: true);
            edits.Servers[edit.Id] = edit;
        }
        edits.Server = edit.Id;
        _pages.Refresh();
    }

    private void RemoveServer(Guid id)
    {
        if (Engine.Config.Server(id) is { } server)
        {
            if (!Ask(this, "Remove this server?", $"The address {Host(server)} and its sign-in are deleted from NtfyBar.", "Remove", danger: true)) return;
            _model.Try(c => c.Servers.RemoveAll(s => s.Id == id));
        }
        _model.Edits.Servers.Remove(id);
        _model.Edits.Server = null;
        _pages.Refresh();
    }

    private UIElement ServerEditor(Guid id)
    {
        var edits = _model.Edits;
        if (!edits.Servers.TryGetValue(id, out var edit) || !edit.Dirty)
            edits.Servers[id] = edit = new ServerEdit(Engine.Config.Server(id)!);
        var used = Engine.Config.Topics.Any(t => t.ServerId == id);
        PDButton test = null!;
        PDSaveBar bar = null!;
        bar = new PDSaveBar(
            edit.IsNew ? new PDButton("Cancel", () => { edits.Servers.Remove(id); edits.Server = null; _pages.Refresh(); }, "Drop this new server (Esc)") { IsCancel = true } : null,
            edit.IsNew ? null : new PDButton("Remove Server…", () => RemoveServer(id), used ? "A topic still uses this server: remove or move the topic first" : "Delete its address and sign-in from this PC") { IsEnabled = !used },
            edit.Dirty && !edit.IsNew ? DiscardEdit(() => edits.Servers.Remove(id)) : null,
            test = new PDButton("Test Connection", Test, "Asks the server with this sign-in, without saving"),
            new PDButton("Save", Save, "Save this server (Enter)", PDButtonKind.Filled) { IsDefault = true });
        if (edit.Dirty && !edit.IsNew) bar.Say("Not saved yet");
        var fields = new ServerFields(edit, () => { edit.Dirty = true; bar.Say("Not saved yet"); });
        return PD.Fill(new PDPane(fields.Group), bottom: bar);

        void Save()
        {
            Engine.ReloadIfChangedOnDisk();
            if (edit.Build(Engine.Config.Server(id)) is { Server: null, Problem: var incomplete }) { bar.Say(incomplete, PDRole.Fix); return; }
            var problem = _model.Update(c =>
            {
                var at = c.Servers.FindIndex(s => s.Id == id);
                if (at < 0 && !edit.IsNew) throw new IOException("This server was removed from config.json.");
                var (server, missing) = edit.Build(at < 0 ? null : c.Servers[at]);
                if (server is null) throw new IOException(missing);
                if (at < 0) c.Servers.Add(server); else c.Servers[at] = server;
            });
            if (problem.Length > 0) { bar.Say(problem, PDRole.Fix); return; }
            edits.Servers.Remove(id);
            _pages.Refresh();
            CurrentBar?.Say("Saved", PDRole.Ready);
        }

        async void Test()
        {
            var (server, missing) = edit.Build();
            if (server is null) { bar.Say(missing, PDRole.Fix); return; }
            test!.IsEnabled = false;
            bar.Say("Asking the server…");
            var r = await Engine.TestConnectionAsync(server, Engine.Config.Topics.Where(t => t.Enabled && t.ServerId == id).Select(t => t.Topic));
            test.IsEnabled = true;
            bar.Say(r.Describe(), r.Check == ConnectionCheck.Ok ? PDRole.Ready : PDRole.Fix);
        }
    }
}

/// <summary>Address and sign-in: the same lines in Settings and in the welcome window.</summary>
internal sealed class ServerFields
{
    private readonly ServerEdit _edit;
    private readonly Action _changed;
    private readonly PDGroup _group;
    private readonly PDField _url;
    private PDSecret? _secret;

    public ServerFields(ServerEdit edit, Action changed, string title = "Server", string caption = "The sign-in is stored encrypted for your Windows account. Redirects are never followed: enter the server's final address.")
    {
        (_edit, _changed) = (edit, changed);
        _url = new PDField("Address", edit.Url, s =>
        {
            var same = ServerEdit.SameOrigin(edit.Url, s);
            edit.Url = s;
            if (!same) _secret?.Box.Clear();
            Changed();
        }, "https://ntfy.sh");
        _group = new PDGroup(title, caption, null);
        Lines();
    }

    public PDGroup Group => _group;
    public PDField Address => _url;

    private void Changed()
    {
        Warn();
        if (_secret is { } secret)
        {
            var hint = (_edit.Type == AuthTypes.Basic ? _edit.HasPass : _edit.HasToken)
                ? "Saved. Type to replace it" : _edit.Type == AuthTypes.Token ? "tk_…" : "";
            PDHint.SetText(secret.Box, hint);
            System.Windows.Automation.AutomationProperties.SetHelpText(secret.Box, hint);
        }
        _changed();
    }

    private void Warn() => _url.Problem = _edit.Type != AuthTypes.None && _edit.Url.Trim().StartsWith("http://", StringComparison.OrdinalIgnoreCase) ? "Plain http sends your password unencrypted." : "";

    private void Lines()
    {
        Warn();
        if (_url.Parent is Panel p) p.Children.Remove(_url);
        List<UIElement?> lines =
        [
            _url,
            new PDPicker<string>("Sign-in", [(AuthTypes.None, "No sign-in"), (AuthTypes.Basic, "Username and password"), (AuthTypes.Token, "Access token")], _edit.Type, t => { _edit.Type = t; Changed(); Lines(); }),
        ];
        _secret = null;
        if (_edit.Type == AuthTypes.Basic)
        {
            lines.Add(new PDField("Username", _edit.User, s => { _edit.User = s; Changed(); }));
            lines.Add(_secret = new PDSecret("Password", s => { _edit.Pass = s; Changed(); }, _edit.HasPass ? "Saved. Type to replace it" : ""));
        }
        else if (_edit.Type == AuthTypes.Token) lines.Add(_secret = new PDSecret("Token", s => { _edit.Token = s; Changed(); }, _edit.HasToken ? "Saved. Type to replace it" : "tk_…"));
        _group.Set([.. lines]);
    }
}
