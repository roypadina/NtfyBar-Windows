using System.Net.Http;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;
using NtfyBar.Core;
using PadinaDesign;
using PadinaKit;
using static PadinaDesign.PD;

namespace NtfyBar.App;

internal sealed class PluginEdits
{
    public string Section { get; set; } = "Installed";
    public string NewMarketplace { get; set; } = "";
    public string Status { get; set; } = "";
    public bool Busy { get; set; }
    public List<(string Source, MarketplaceEntry Entry)> Available { get; set; } = [];
}

internal sealed partial class SettingsWindow
{
    private static readonly string[] PluginSections = ["Installed", "Available", "Sources"];
    private const string MarketplaceCaption = "NtfyBar only contacts marketplaces when you press Refresh or Install. Every file is checked against its published SHA-256 before anything is written.";

    private UIElement PluginsPage()
    {
        if (Engine.Plugins is not { } manager) return new PDPane([new PDNothing("The plugin host is unavailable.")]);
        var edit = _model.Edits.Plugins;

        IEnumerable<UIElement?> groups = edit.Section switch
        {
            "Available" => Available(),
            "Sources" => Sources(),
            _ => Installed(),
        };
        return new PDPane(
        [
            new PDGroup("", new PDBlock(new PDSegments<string>("Show", PluginSections.Select(x => (x, x)),
                edit.Section, section => { edit.Section = section; edit.Status = ""; Refresh(); }))),
            manager.HostProblem is { } failure ? new PDBlock(Text(failure, PDFont.BodyStrong, PDColor.RoleInk(PDRole.Fix), wrap: true)) : null,
            edit.Status.Length == 0 ? null : new PDBlock(Text(edit.Status, PDFont.Small, wrap: true)),
            .. groups,
        ]);

        void Refresh()
        {
            if (_pages.Open == "Plugins") _pages.Refresh();
        }

        void Apply(Action change)
        {
            try { change(); edit.Status = ""; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            { edit.Status = ex.Message; }
            Refresh();
        }

        IEnumerable<UIElement> Installed()
        {
            yield return new PDGroup("", "Cards appear in a topic's Popup › Style; conditions and actions appear in a rule's pickers — after you enable the plugin.", null,
                new PDBlock(new PDButton("Reload Plugins", Engine.ReloadPlugins, "Read the plugins' files again", small: true)));
            if (manager.Packages.Count == 0) yield return new PDNothing("No plugins yet. Browse Available, or add a folder under Sources.");
            foreach (var package in manager.Packages)
            {
                var manifest = package.Manifest;
                var title = manifest?.Name ?? package.Id;
                var source = package.IsInstalled ? "Marketplace" : package.Source == "bundled" ? "Bundled" : "Local folder";
                var rows = new List<UIElement?>
                {
                    new PDLine(manifest is null ? source : $"{manifest.Version} · {source}", control: H(6,
                        package.Verified ? null : new PDPill("Unverified", PDGlyph.Shield, PDRole.Turn),
                        package.IsInstalled ? new PDButton("Uninstall", () =>
                        {
                            if (Ask(this, $"Uninstall {title}?", "Its saved data and permissions are removed. You can install it again from Available.",
                                    "Uninstall", danger: true)) Apply(() =>
                            {
                                manager.Uninstall(package);
                                PluginAppContainer.TryRemovePackage(package.Id, package.Source);
                            });
                        }, "Remove this plugin", small: true) : null)),
                };
                if (manifest is not null)
                {
                    if (manifest.Author is { } author) rows.Add(new PDBlock(Text($"by {author.Name}", PDFont.Small, wrap: true)));
                    var providers = manifest.Providers.OfType<PluginManifest.Provider>();
                    rows.Add(new PDBlock(Text("Adds: " + string.Join(" · ", providers.Select(p =>
                        $"{p.Name} — " + (p.Kind == "condition" ? "rule condition" : manifest.Popup is null ? "rule action" : "popup card for a topic or a rule"))),
                        PDFont.Small, wrap: true)));
                    if (package.State == PluginState.NeedsConsent)
                        rows.Add(new PDLine(Engine.Config.Plugins.Grants.ContainsKey(package.Id) ? "Asks for new permissions." : "Not enabled yet.",
                            control: new PDButton("Review and Enable…", () =>
                            {
                                if (Consent(manifest, package.Verified)) Apply(() => manager.Consent(package));
                            }, "See what it asks for, then allow it", small: true)));
                    else if (package.State is PluginState.Active or PluginState.Disabled)
                        rows.Add(new PDToggle("Enabled", package.State == PluginState.Active, enabled => Apply(() => manager.SetEnabled(package, enabled))));
                    if (package.State == PluginState.Active)
                        foreach (var permission in PluginPermissions.Consent.Keys.Where(manifest.Permissions.Contains))
                            rows.Add(new PDToggle(PluginPermissions.Consent[permission],
                                PluginManager.Granted(package, Engine.Config.Plugins, permission),
                                on => Apply(() => manager.SetPermission(package, permission, on)),
                                $"Plugin says: {manifest.PermissionReasons?.GetValueOrDefault(permission)}"));
                }
                foreach (var message in package.Errors.Concat(package.RuntimeProblem is { } problem ? [problem] : Array.Empty<string>()))
                    rows.Add(new PDBlock(Text(message, PDFont.Small, PDColor.RoleInk(PDRole.Turn), wrap: true)));
                yield return new PDGroup(title, manifest?.Description ?? "", null, [.. rows]);
            }
        }

        IEnumerable<UIElement> Available()
        {
            yield return new PDGroup("", MarketplaceCaption, null,
                new PDBlock(new PDButton(edit.Busy ? "Loading…" : "Refresh", () => _ = Fetch(), "Ask the marketplaces for their plugins", small: true)
                    { IsEnabled = !edit.Busy }));
            foreach (var (source, entry) in edit.Available)
            {
                var conflict = manager.InstallConflict(entry.Id, source);
                var installedPackage = manager.Packages.FirstOrDefault(p => p.IsInstalled && p.Id == entry.Id);
                var installed = installedPackage?.Manifest;
                if (installedPackage is not null && (installed is null || !PluginManifest.TryVersion(installed.Version, out _)))
                    conflict ??= "The installed version could not be read. Uninstall the plugin first.";
                var label = installed is null || conflict is not null ? "Install…" : PluginManifest.CompareVersions(entry.Version, installed.Version) > 0 ? "Update…" : "Installed";
                var verified = source == PluginSettings.OfficialMarketplace;
                yield return new PDGroup(entry.Name, entry.Description, null,
                    new PDLine(entry.Version, control: H(6, verified ? null : new PDPill("Unverified", PDGlyph.Shield, PDRole.Turn),
                        conflict is not null ? Text(conflict, PDFont.Small, wrap: true)
                        : label == "Installed" ? new PDPill(label, PDGlyph.Check, PDRole.Done)
                        : new PDButton(label, () => _ = Install(entry, source), "Download it and see what it asks for", small: true) { IsEnabled = !edit.Busy })),
                    new PDBlock(Text(entry.Permissions.Length == 0 ? "No extra permissions"
                        : "Asks for: " + string.Join(" · ", entry.Permissions.Select(p => PluginPermissions.Consent.GetValueOrDefault(p ?? "") ?? p)),
                        PDFont.Small, wrap: true)),
                    new PDBlock(Text("From " + (verified ? "the official marketplace" : source), PDFont.Small, wrap: true)));
            }
        }

        IEnumerable<UIElement> Sources()
        {
            var settings = Engine.Config.Plugins;
            yield return new PDGroup("Local folders",
                "For developing your own plugins: a folder with plugin.json, or a folder of such folders. Local plugins are marked as unverified.", null,
                [
                    .. settings.LocalFolders.OfType<string>().Select(path => new PDLine(path, said: true, control: Remove(() =>
                        Apply(() => manager.Change(p => p.LocalFolders.Remove(path)))))),
                    new PDBlock(H(8,
                        new PDButton("Add Folder…", () =>
                        {
                            var picker = new OpenFolderDialog { Title = "Choose a folder with a plugin in it" };
                            if (FileWindow.Show(picker, this))
                                Apply(() => manager.Change(p =>
                                {
                                    if (!p.LocalFolders.Contains(picker.FolderName, StringComparer.OrdinalIgnoreCase))
                                        p.LocalFolders.Add(picker.FolderName);
                                }));
                        }, "Choose a folder with a plugin in it", small: true),
                        new PDButton("Reload Plugins", Engine.ReloadPlugins, "Read the plugins' files again", small: true))),
                ]);
            var address = new PDField("Marketplace address", edit.NewMarketplace, text => edit.NewMarketplace = text, hint: "https://…/marketplace.json");
            yield return new PDGroup("Marketplaces",
                [
                    .. settings.Marketplaces.OfType<string>().Select(url => new PDLine(
                        url == PluginSettings.OfficialMarketplace ? "Official (NtfyBar-Plugins)" : url, said: true, control: Remove(() =>
                        {
                            edit.Available.RemoveAll(item => item.Source == url);
                            Apply(() => manager.Change(p => p.Marketplaces.Remove(url)));
                        }))),
                    address,
                    new PDBlock(new PDButton("Add", () =>
                    {
                        var url = edit.NewMarketplace.Trim();
                        if (!Marketplace.Address(url, out _)) { address.Problem = "Enter an HTTPS marketplace address."; return; }
                        edit.NewMarketplace = "";
                        Apply(() => manager.Change(p =>
                        {
                            if (!p.Marketplaces.Contains(url)) p.Marketplaces.Add(url);
                        }));
                    }, "Add this marketplace", small: true)),
                ]);
        }

        async Task Fetch()
        {
            if (edit.Busy) return;
            edit.Busy = true;
            edit.Status = "";
            Refresh();
            try
            {
                var found = new List<(string, MarketplaceEntry)>();
                var failures = new List<string>();
                foreach (var source in Engine.Config.Plugins.Marketplaces.OfType<string>().ToArray())
                {
                    try { found.AddRange((await Task.Run(() => Marketplace.Fetch(source))).Select(entry => (source, entry))); }
                    catch (Exception ex) when (NetworkError(ex))
                    {
                        var host = Marketplace.Address(source, out var uri) ? uri.Host : "marketplace";
                        failures.Add($"Couldn't load {host}: {ErrorText(ex)}");
                    }
                }
                edit.Available = found.Where(item => Engine.Config.Plugins.Marketplaces.Contains(item.Item1)).ToList();
                edit.Status = failures.Count == 0 ? $"{edit.Available.Count} plugin{(edit.Available.Count == 1 ? "" : "s")} available."
                    : failures[0] + (failures.Count > 1 ? $" ({failures.Count - 1} more failed)" : "");
            }
            finally { edit.Busy = false; Refresh(); }
        }

        async Task Install(MarketplaceEntry entry, string source)
        {
            if (edit.Busy) return;
            edit.Busy = true;
            edit.Status = $"Downloading and verifying {entry.Name}…";
            Refresh();
            try
            {
                var prepared = await Task.Run(() => manager.PrepareInstall(entry, source));
                edit.Status = "";
                if (!IsVisible || !Consent(prepared.Manifest, source == PluginSettings.OfficialMarketplace)) return;
                manager.Install(prepared);
                edit.Section = "Installed";
            }
            catch (Exception ex) when (NetworkError(ex)) { edit.Status = ErrorText(ex); }
            finally { edit.Busy = false; Refresh(); }
        }

        static PDButton Remove(Action action) => PDButton.OnlyIcon(PDGlyph.Delete, "Remove", action, PDButtonKind.Quiet);
        static bool NetworkError(Exception ex) => ex is IOException or HttpRequestException or OperationCanceledException or UnauthorizedAccessException;
        static string ErrorText(Exception ex) => ex is OperationCanceledException ? "Download timed out." : ex.Message;
    }

    private bool Consent(PluginManifest manifest, bool verified)
    {
        var details = new List<UIElement?>
        {
            !verified ? new PDBlock(Text("Unverified source. Only continue if you trust whoever made this plugin.",
                PDFont.BodyStrong, PDColor.RoleInk(PDRole.Turn), wrap: true)) : null,
            manifest.Author is { } author ? new PDBlock(Text($"by {author.Name}", PDFont.Small, wrap: true)) : null,
            new PDBlock(Text(PluginPermissions.ImplicitConsent, PDFont.Body, wrap: true)),
        };
        foreach (var permission in PluginPermissions.Consent.Keys.Where(manifest.Permissions.Contains))
        {
            details.Add(new PDBlock(V(4, Text(PluginPermissions.Consent[permission], PDFont.Body, wrap: true),
                Text($"Why: {manifest.PermissionReasons?.GetValueOrDefault(permission)}", PDFont.Small, wrap: true))));
        }
        details.Add(new PDBlock(Text("Plugins can never run commands, use the network, read your clipboard or files, change your settings, or subscribe to topics.",
            PDFont.Small, wrap: true)));
        PDWindow dialog = null!;
        var cancel = new PDButton("Cancel", () => dialog.DialogResult = false, "Leave the plugin off (Esc)") { IsCancel = true };
        var allow = new PDButton("Allow and Enable", () => dialog.DialogResult = true, "Allow all this and turn the plugin on", PDButtonKind.Filled);
        dialog = new PDWindow($"Enable “{manifest.Name}” {manifest.Version}?",
            Fill(new PDPane([new PDGroup("It will be able to", [.. details])]), bottom: new PDSaveBar(cancel, allow)), 540, 530)
        {
            Owner = this, ShowInTaskbar = false, WindowStartupLocation = WindowStartupLocation.CenterOwner,
        };
        return dialog.ShowDialog() == true;
    }
}
