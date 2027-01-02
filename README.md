# NtfyBar for Windows

NtfyBar is a Windows tray app for [ntfy](https://ntfy.sh). Scripts and servers send push messages with one HTTP request, and NtfyBar shows them on your PC as a notification or a pop-up that stays until you act. Each topic decides what its messages do: notify, copy to the clipboard, save attachments, run a command, or nothing.

## Install and set up

This is a beta and the setup file is not signed yet. Windows may show “Windows protected your PC”. If you trust the
download, choose **More info**, then **Run anyway**. Smart App Control can block the app completely. The SHA-256 of the
file is in the release notes, and the source code is public. To check the download, run this in PowerShell and compare:

```powershell
(Get-FileHash "$HOME\Downloads\NtfyBar-Setup.exe").Hash.ToLower()
```

1. Download [**NtfyBar-Setup.exe**](https://github.com/roypadina/NtfyBar-Windows/releases/latest/download/NtfyBar-Setup.exe) and run it on 64-bit Windows 11. What is new is in the [release notes](https://github.com/roypadina/NtfyBar-Windows/releases/latest). Setup installs for your account, needs no administrator rights and includes the .NET runtime.
2. Open NtfyBar from Start. In **Welcome**, enter the server address, sign-in if needed, and the name of a topic. On a public server, use a long random topic name and keep it private. A new topic shows notifications. **Settings › Topics** has the rest, such as **Copy the message to the clipboard** and **Download attachments**.
3. Click **Connect** to check read access and save. If the server is unavailable, **Save Anyway** lets you keep the setup and try later. You can reopen Welcome from **About NtfyBar** or use **Add a Topic** in the empty panel.

Open **NtfyBar Guide** from the bell's menu, Settings or About for a short tour.

## Updates

Use **Check for Updates…** in the bell's menu, or open **Settings › General › Updates**. Choose when the new-version pop-up appears there: when it is out, once a week or never. You can turn on automatic installation there. It waits until the PC is idle and NtfyBar has finished sending, downloading and running commands. Updates in the background start without a window. Setup restores the previous version if the updated app fails to start.

## Read and receive

Click the bell by the clock to open the panel. It may be behind the tray overflow arrow. Right-click it for the menu. The bell shows the unread count, up to **9+**, with red for urgent messages. Small icons can show a dot. The tooltip shows the full count. **Settings › General** can swap what left- and right-click do.

- Search by title, text, file name or topic label. Use **Unread** and **All Topics** to narrow the panel. Scroll down for older messages. Topics left out of the panel are still available in **History**.
- Opening a row marks it read. The mark-read button beside search applies to the current results, and **Mark Older as Read** applies to matching messages older than the one you picked. The panel and History offer **Undo** for ten seconds after deletion or marking a group read.
- Open or copy a message from its row. Files can download on demand. Use the row menu to mute its topic, delete it from this PC, show its pop-up again, or go directly to the message in History.
- Open **History** from the panel or **History…** from the tray menu. Pick a topic or search titles and messages. Click a message to open it in place, with its buttons. Double-click it to show its pop-up. The arrow keys, **Space**, **Enter** and **Delete** work as in the panel. **Mark All Read** marks every topic. **Clear…** deletes the selected topic's messages, or all messages and NtfyBar's own notices under **All topics**, even when a search is active.
- An open message lists **What happened to it**, in the panel and in History: shown as a pop-up or sent to Windows notifications, snoozed, dismissed or closed by itself, what you clicked, whether its command ran, or why it was not shown (a muted topic, a pause, many messages at once or a PC that was away). A closed row says the outcome in one line. Steps are kept from this version on and go when their message goes.
- NtfyBar's own notices, such as saved files or a server that refuses the sign-in, stand between the messages as **From NtfyBar**, with their buttons.
- A button that sends a web request for the sender works only on a pop-up. The lists show **Show Pop-up** instead.
- Drag a pop-up to move it, or use **Snooze** to bring an unread message back after 15 minutes, 1 hour or 4 hours. **Snooze** is in the panel and in History too, also when the pop-up is gone.
- **Copy for Agent** in a received message's pop-up or menu copies a prompt you can paste into an agent session you already have open.
- The tray menu's **Recent** submenu has Copy and Open actions for the last eight messages. **Dismiss All Pop-ups** closes the pop-ups.
- Pause incoming notifications from the panel menu or mute a single topic from a row. Messages still arrive and follow the topic's clipboard and download settings.
- Windows notifications offer **Copy** for text, **Open** for a web link or attachment, and **Open folder** for saved files. **Open** starts only pictures, text, PDF, audio and video; any other file is shown in its folder. Click the notification itself to open the link of its message, or its pop-up if it has none. That also marks the message read. Low and min priority make no sound unless you chose one for the topic or in a rule. Files saved in quick succession share one notification, and only the last copied file stays on the clipboard.
- The server can replay cached messages after a disconnect. Those at most five minutes old are handled like new messages. Older ones appear in the panel with a summary notification if allowed. Your own sends say "sent from here" with the title you typed, count as read and do not trigger clipboard changes or incoming notifications.

## Settings

- **General** saves changes as you make them. Start with Windows and Explorer's Send To entry start off; turn them on here. If Windows blocks notifications, copying and saving still work. Set a unique device tag for each device so they can tell their own sends apart. The default tag is `ntfybar-win`, the default sender name is the PC name, and received files go to `Downloads\NtfyBar` in your user folder by default. Settings are in `%APPDATA%\NtfyBar\config.json` and `rules.json`. Valid edits to them, by hand, by a script or by an agent, apply within a few seconds, without a restart. Keep each server's and topic's `id`. Saving in Settings can repair a broken file and keeps a copy as `config.json.invalid` or `rules.json.invalid`.
- **Topics** needs **Save** for edits. Choose notifications, pop-ups and a sound by message priority. The local test uses an example message to preview the draft plan. Turn on **Also what came while away** to handle older cached messages like new ones. Removing a topic clears its history.
- A topic can register shortcuts for **Copy latest message**, **Run command on latest message**, and **Send clipboard to this topic**. Commands run in PowerShell. The command shortcut copies its output to the clipboard.
- **Servers** needs **Save** for edits. Use the final server address because redirects are refused. **Test Connection** asks the server with the sign-in in the fields, without saving, and checks that it may read the enabled topics. A new or changed address gets no topic names before you save it. Leave a saved password or token field blank to keep it. Move or remove its topics before removing a server.
- **Rules** holds exceptions. When a message matches, a rule can copy text, open a link, publish, run a command or show a popup. Removing the only topic of a rule switches the rule off. It matches nothing until you choose its topics.
- Unsaved edits of topics, servers and rules stay when you close Settings, quit or update. **Discard Edit** drops one.
- **Plugins** has Installed, Available and Sources. Refresh Available to see marketplace plugins. Review each plugin’s permissions before enabling it. Add a folder under Sources to load a local plugin, then use **Reload Plugins** after editing its files. Enabled plugin steps appear in Rules, and cards such as Alert Card and ACK Button appear in a topic’s **Popup › Style**.
- **About** shows the installed version and opens Welcome, the guide and the report forms. Use **Report a Bug…** or **Request a Feature…** from the bell’s menu to send a report.

## Send

**Send clipboard to this topic**, a shortcut you can record for each topic in **Settings › Topics › Shortcuts**, sends what you copied, from any app. Files on the clipboard take precedence, then a picture as PNG, then text. The clipboard is sent only when you press it.

Use **Publish** to pick an enabled topic and write a message or attach files. Add or drop files onto the window, then click **Send** or press **Ctrl+Enter**. The text goes first, followed by one message per file. If a send only partly succeeds, Publish keeps the unsent parts for retry. A message you have not sent is still there after you close the window, quit or update.

In Explorer, select files and choose **Show more options › Send to › NtfyBar** after enabling it in General. Publish opens with the files ready for review. Zip folders first. A send from Publish can include up to 20 files of up to 100 MiB each, subject to the server's limits.

### Command line

Open **Settings › General › Command line** to see whether `ntfybar` works in new terminals. An installed copy adds its `bin` folder to your user PATH on startup. You can also call `bin\ntfybar.exe` directly. Run `ntfybar --help` for the full list.

```powershell
ntfybar status --json
ntfybar settings set bellOpens panel
ntfybar topics mute Notes --for 2h
ntfybar messages list --topic Notes --limit 10 --json
ntfybar compose --topic Notes --text "Draft for review"
ntfybar send --topic Notes --text "Build finished" -- "report.txt"
```

Use an ID, an ID prefix of at least four characters, or a label for a topic. Status and saved settings can be read with the app closed. Exit 0 means done, 1 means refused or failed, 2 means wrong usage, and 3 means the command needs the running app. Output goes to stdout and reasons go to stderr. Use `--json` for machine-readable results. To read from a file or standard input, use a UTF-8 file or `-` where supported. Supply tokens and passwords through the corresponding `--…-stdin` option.

Commands can check status, read saved settings, test a saved server, and change ordinary settings such as Start with Windows. Only you can grant permission to read or send messages in **Settings › Topics › Command line**. In **Settings › General › Command line**, you can allow protected changes such as shortening history or silencing alerts. Only you can change a topic's private name, server or command, change a server's address, sign out, or remove topics and servers in Settings. Use **Settings › Rules** to enable rules with steps that run, open or send something or with a regular expression, and **Settings › Plugins** to install plugins or grant consent and permissions. Only you can turn on usage data, clear History, and press **Send** on a draft in Publish.

The older `ntfybar --send "report.txt"` form can start NtfyBar. To send to a named topic, use `ntfybar --topic Notes --send "report.txt"`. With a topic and permission to send to it, it sends immediately. Without send permission or a topic, it opens Publish for review and exits 1. Nothing has been sent. Commands cannot send folders or files in NtfyBar's data folder. A program that runs as you can still read and change NtfyBar's files itself.

## Files and privacy

- `%APPDATA%\NtfyBar\config.json` stores settings, including server addresses, usernames and topic names. Passwords and tokens use Windows DPAPI with CurrentUser scope and are stored as `dpapi:` values, together with the server address they belong to. If you change an address in the file, enter the sign-in again in Settings.
- In the same folder, `state.json` stores message timestamps and IDs used to resume each stream. `sent.dat` keeps encrypted hashes of what you sent in the last week, so that NtfyBar knows it again when it comes back; it holds no text. `recent.dat` stores message history with its read state, what happened to each message, fetched long text and saved file paths. History follows each topic’s retention limits, which default to 500 messages and 30 days (1 to 365 days). The entire history file uses the same Windows account's DPAPI protection. If the history cannot be read, NtfyBar keeps it beside the new one as `recent.dat.….bak` and tells you its name. `notices.jsonl` holds NtfyBar's own notices: what kind each was, the topic's label and what you did; never a message's text, a file's name, an address or a topic name. It is not encrypted, and is kept as long as the topic that keeps messages the longest.
- After a quit with unsent or unsaved work, `drafts.dat` in the same folder holds it until the next start: the message and file paths in Publish, unsaved edits in Settings and an unsent report. It has the same DPAPI protection. A password or token you had not saved is never in it and has to be typed again.
- Received files stay in the configured download folder. The app marks them as internet downloads where the file system supports it. The rolling log at `%LOCALAPPDATA%\NtfyBar\logs\ntfybar.log` records diagnostics such as counts, message IDs and HTTP status codes. It omits message text, titles, topic names, server addresses and credentials.
- In builds with **Settings › General › Usage Data**, daily anonymous reports include app and Windows versions, feature settings, grouped totals and counts, other installed Padina apps, and a random installation ID. Command line data includes whether protected changes are allowed, whether any topic allows commands to read, whether any topic allows commands to send, and the number of commands answered. The switch is also on Welcome’s Ready page. It clears the ID and pending counts when turned off. **Show the last report** lets you see what was sent. Usage reports omit topic names, server addresses, messages and file paths.
- Report forms attach app and system details only if you leave that option on. They include whether Windows notifications are allowed, the number of topics and whether notifications are paused. You can review your own report before sending it. Reports can be published as GitHub issues.
- Marketplace downloads use HTTPS and each file is checked against its published SHA-256. Installed files and per-plugin data are stored in `Plugins` and `PluginData` under the settings folder. Plugins get a redacted view of the message that triggered them. Additional permissions are listed before you enable a plugin and can be switched off in Settings.
- Windows runs each plugin in its own child process, with separate processes for previews and at most four workers at once. JavaScript globals live as long as the worker. Reloading, ten minutes idle, or making room for another plugin can reset them. Use plugin storage for data that needs to survive. Windows job limits cap memory and process creation and restrict selected desktop and clipboard operations. Each worker runs in its own Windows AppContainer with no capabilities, which blocks direct access to your files and the network. If Windows cannot start the worker that way, the plugin does not run.
- Your ntfy server carries the messages and may cache them and retain attachments. Use HTTPS for sign-in and keep topic names and attachment links private.

The Windows and Mac apps use the same message format and can share message plans. Windows uses Windows notifications, Windows sounds and PowerShell. Apple Shortcuts are available on the Mac. [Mac app](https://github.com/roypadina/NtfyBar) · [Message format](docs/PROTOCOL.md)

## Uninstall

Open **Windows Settings › Apps › Installed apps › NtfyBar › Uninstall**. Setup closes NtfyBar and removes its startup entry, Explorer Send to shortcut, notification registration and command folder from PATH. It also asks whether to delete everything NtfyBar has saved on this PC. **Yes** removes both NtfyBar folders above: settings, sign-ins, message history, plugins and logs. A file that another program has open goes at the next sign-in. **No** keeps them for a later installation. Files you received stay in your download folder either way.

## Build, test and take pictures

Use the [.NET 10 SDK](https://dotnet.microsoft.com/download). The WPF windows use the shared design in `external/PadinaDesignSystem`.

```sh
git clone --recurse-submodules https://github.com/roypadina/NtfyBar-Windows.git
cd NtfyBar-Windows
dotnet build NtfyBar.sln -v q -m:1 --disable-build-servers
```

The solution builds on macOS and Linux with `EnableWindowsTargeting`. Run Core tests on any supported .NET platform with `dotnet test tests/NtfyBar.Core.Tests`. Run `dotnet test NtfyBar.sln` on Windows to include the WPF tests. Live ntfy.sh tests are opt-in with `NTFYBAR_LIVE_TEST=1`. See the [Windows 11 test plan](docs/TESTPLAN.md).

On Windows, run `dotnet run --project tools/Pictures -c Release -- pictures` to render light and dark PNGs with invented data. CI also uploads the `pictures` artifact.

To build a setup on Windows with PowerShell 7.2 or later:

```powershell
./publish.ps1 -Out ./publish
./external/PadinaDesignSystem/windows/Setup/build-setup.ps1 -Script ./setup.iss -Source ./publish -Out ./setup
```

The **Windows app** workflow creates the setup and tests a signed update. For a release build, its `WINDOWS_UPDATE_PUBLIC_KEY` repository variable supplies the public verification key and the signing process runs separately.

## Support

[Support the project on Ko-fi](https://ko-fi.com/roypadina).

## License

[MIT](LICENSE). Tag shortcodes come from [ntfy](https://github.com/binwiederhier/ntfy) (Apache-2.0) and [GitHub gemoji](https://github.com/github/gemoji) (MIT).
