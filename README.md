# NtfyBar for Windows

NtfyBar is a Windows tray app for [ntfy](https://ntfy.sh). Scripts and servers send push messages with one HTTP request, and NtfyBar shows them on your PC as a notification or a pop-up that stays until you act. Each topic decides what its messages do: notify, copy to the clipboard, save attachments, run a command, or nothing.

## Install and set up

The first release is being prepared. The installer is unsigned for now. Windows may show “Windows protected your PC,”
and Smart App Control may block it.

1. When it is available, download and run `NtfyBar-Setup.exe` from [Releases](https://github.com/roypadina/NtfyBar-Windows/releases) on Windows 11. Setup installs for your account and includes the .NET runtime.
2. Open NtfyBar from Start. In **Welcome**, enter the server address, sign-in if needed, and the name of a topic. On a public server, use a long random topic name and keep it private. A new topic shows notifications. **Settings › Topics** has the rest, such as **Copy the message to the clipboard** and **Download attachments**.
3. Click **Connect** to check read access and save. If the server is unavailable, **Save Anyway** lets you keep the setup and try later. You can reopen Welcome from **About NtfyBar** or use **Add a Topic** in the empty panel.

Open **NtfyBar Guide** from the bell's menu, Settings or About for a short tour.

## Updates

Use **Check for Updates…** in the bell's menu, or open **Settings › General › Software Update**. You can turn on automatic installation there. It waits until the PC is idle and NtfyBar has finished sending, downloading and running commands. Updates in the background start without a window. Setup restores the previous version if the updated app fails to start.

## Read and receive

Click the bell by the clock to open the panel. It may be behind the tray overflow arrow. Right-click it for the menu. The bell shows the unread count, up to **9+**, with red for urgent messages. Small icons can show a dot. The tooltip shows the full count. **Settings › General** can swap what left- and right-click do.

- Search by title, text, file name or topic label. Use **Unread** and **All Topics** to narrow the panel. Scroll down for older messages. Topics left out of the panel are still available in **History**.
- Opening a row marks it read. The mark-read button beside search applies to the current results, and **Mark Older as Read** applies to matching messages older than the one you picked. The panel and History offer **Undo** for ten seconds after deletion or marking a group read.
- Open or copy a message from its row. Files can download on demand. Use the row menu to mute its topic, delete it from this PC, show its pop-up again, or go directly to the message in History.
- Open **History** from the panel or **History…** from the tray menu. Pick a topic or search titles and messages. Double-click a message or select it and press **Enter** to show its pop-up. **Mark All Read** marks every topic. **Clear…** deletes the selected topic's messages, or all messages under **All topics**, even when a search is active.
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

In Explorer, select files and choose **Show more options > Send to > NtfyBar** after enabling the entry in General. In PowerShell, from the app folder, use `.\NtfyBar.exe --send "notes.txt" "photo.png"`. Both open Publish with the files filled in, and nothing goes out before you click **Send**. To send at once, name the topic by its label or name before the files: `.\NtfyBar.exe --topic "Notes" --send "notes.txt"`. If no single enabled topic has that name, Publish opens instead. `NtfyBar.exe` prints no text, and PowerShell does not wait for it. `Start-Process -Wait` waits until the running NtfyBar has taken the files, not until they are sent; if NtfyBar was not running, it waits until you quit NtfyBar. Zip folders first. Each send can include up to 20 files of up to 100 MiB each, subject to the server's limits.

## Files and privacy

- `%APPDATA%\NtfyBar\config.json` stores settings, including server addresses, usernames and topic names. Passwords and tokens use Windows DPAPI with CurrentUser scope and are stored as `dpapi:` values, together with the server address they belong to. If you change an address in the file, enter the sign-in again in Settings.
- In the same folder, `state.json` stores message timestamps and IDs used to resume each stream. `sent.dat` keeps encrypted hashes of what you sent in the last week, so that NtfyBar knows it again when it comes back; it holds no text. `recent.dat` stores message history with its read state, fetched long text and saved file paths. History follows each topic’s retention limits, which default to 500 messages and 30 days. The entire history file uses the same Windows account's DPAPI protection. If the history cannot be read, NtfyBar keeps it beside the new one as `recent.dat.….bak` and tells you its name.
- After a quit with unsent or unsaved work, `drafts.dat` in the same folder holds it until the next start: the message and file paths in Publish, unsaved edits in Settings and an unsent report. It has the same DPAPI protection. A password or token you had not saved is never in it and has to be typed again.
- Received files stay in the configured download folder. The app marks them as internet downloads where the file system supports it. The rolling log at `%LOCALAPPDATA%\NtfyBar\logs\ntfybar.log` records diagnostics such as counts, message IDs and HTTP status codes. It omits message text, titles, topic names, server addresses and credentials.
- In builds with **Settings › General › Usage Data**, daily anonymous reports include app and Windows versions, feature settings, grouped totals and counts, other installed Padina apps, and a random installation ID. The switch clears the ID and pending counts when turned off. **Show the last report** lets you see what was sent. Usage reports omit topic names, server addresses, messages and file paths.
- Report forms attach app and system details only if you leave that option on. They include whether Windows notifications are allowed, the number of topics and whether notifications are paused. You can review your own report before sending it. Reports can be published as GitHub issues.
- Marketplace downloads use HTTPS and each file is checked against its published SHA-256. Installed files and per-plugin data are stored in `Plugins` and `PluginData` under the settings folder. Plugins get a redacted view of the message that triggered them. Additional permissions are listed before you enable a plugin and can be switched off in Settings.
- Windows runs each plugin in its own child process, with separate processes for previews and at most four workers at once. JavaScript globals live as long as the worker. Reloading, ten minutes idle, or making room for another plugin can reset them. Use plugin storage for data that needs to survive. Windows job limits cap memory and process creation and restrict selected desktop and clipboard operations. Each worker runs in its own Windows AppContainer with no capabilities, which blocks direct access to your files and the network. If Windows cannot start the worker that way, the plugin does not run.
- Your ntfy server carries the messages and may cache them and retain attachments. Use HTTPS for sign-in and keep topic names and attachment links private.

The Windows and Mac apps use the same message format and can share message plans. Windows uses Windows notifications, Windows sounds and PowerShell. Apple Shortcuts are available on the Mac. [Mac app](https://github.com/roypadina/NtfyBar) · [Message format](docs/PROTOCOL.md)

## Uninstall

Open **Windows Settings › Apps › Installed apps › NtfyBar › Uninstall**. Setup closes NtfyBar and removes its startup entry, Explorer Send to shortcut and notification registration. It also asks whether to delete everything NtfyBar has saved on this PC. **Yes** removes both NtfyBar folders above: settings, sign-ins, message history, plugins and logs. A file that another program has open goes at the next sign-in. **No** keeps them for a later installation. Files you received stay in your download folder either way.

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

## License

[MIT](LICENSE). Tag shortcodes come from [ntfy](https://github.com/binwiederhier/ntfy) (Apache-2.0) and [GitHub gemoji](https://github.com/github/gemoji) (MIT).
