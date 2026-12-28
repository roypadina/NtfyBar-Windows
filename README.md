# NtfyBar for Windows

NtfyBar is a Windows tray app for [ntfy](https://ntfy.sh). It shows messages from your topics and can share text, pictures and files between a PC, a phone and a Mac. Set each device to use the same server and topic. The clipboard is sent only when you ask.

## Install and set up

1. Download and run `NtfyBar-Setup.exe` from [Releases](https://github.com/roypadina/NtfyBar-Windows/releases) on Windows 11. Setup installs for your account and includes the .NET runtime.
2. Open NtfyBar from Start. In **Welcome**, enter the server address, sign-in if needed, and the same topic name as on your other device. On a public server, use a long random topic name and keep it private. Leave **Share the clipboard** on to copy incoming text and save and copy files.
3. Click **Connect** to check read access and save. If the server is unavailable, **Save Anyway** lets you keep the setup and try later. You can reopen Welcome from **About NtfyBar** or use **Set Up NtfyBar** in the empty panel.

Open **NtfyBar Guide** from the bell's menu, Settings or About for a short tour.

## Updates

Use **Check for Updates…** in the bell's menu, or open **Settings › General › Software Update**. You can turn on automatic installation there. It waits until the PC is idle and NtfyBar has finished sending and downloading. Updates in the background start without a window. Setup restores the previous version if the updated app fails to start.

## Read and receive

Click the bell by the clock to open the panel. It may be behind the tray overflow arrow. Right-click it for the menu. The bell shows a dot when there are unread messages.

- Search by title, text, file name or topic label. Use **Unread** and, with multiple topics, **All Topics** to narrow the list. Opening a row marks it read. The mark-read button beside search applies to the current results. The tray menu's **Mark All Read** applies to the whole history.
- Open or copy a message from its row. Files can download on demand. Use the row menu to mute its topic or delete the message from this PC. The panel offers a brief Undo after deletion or marking a group read.
- Pause incoming notifications from the panel menu or mute a single topic from a row. Messages still arrive and follow the topic's clipboard and download settings.
- Windows notifications offer **Copy** for text, **Open** for a web link or attachment, and **Open folder** for saved files. Click the notification body for the panel. Files saved in quick succession share one notification, and only the last copied file stays on the clipboard.
- The server can replay cached messages after a disconnect. Those at most five minutes old are handled like new messages. Older ones appear in the panel with a summary notification if allowed. Your own sends appear as read and do not trigger clipboard changes or incoming notifications.

## Settings

- **General** saves changes as you make them. Turn on Start with Windows or Explorer's Send To entry here. If Windows blocks notifications, copying and saving still work. Set a unique device tag for each device so they can tell their own sends apart. The default tag is `ntfybar-win`, the default sender name is the PC name, and received files go to `Downloads\NtfyBar` in your user folder by default. Restart after editing `config.json` by hand.
- **Topics** needs **Save** for edits. **Send Test Message** publishes to the saved topic and can appear on other devices. Turn on **Also what came while away** to handle older cached messages like new ones. Removing a topic clears its messages from the panel.
- **Servers** needs **Save** for edits. Use the final server address because redirects are refused. **Test Connection** checks the draft sign-in and read access to enabled topics on that server. Leave a saved password or token field blank to keep it. Move or remove its topics before removing a server.
- **About** shows the installed version and opens Welcome, the guide and the report forms. Use **Report a Bug…** or **Request a Feature…** from the bell’s menu to send a report.

## Send

**Send Clipboard** in the panel or tray menu and the global shortcut **Ctrl+Alt+Shift+C** use the last enabled send topic, or the only enabled topic. With no such choice, Publish opens. Files on the clipboard take precedence, then a picture as PNG, then text.

Use **Publish** to pick an enabled topic and write a message or attach files. Add or drop files onto the window, then click **Send** or press **Ctrl+Enter**. The text goes first, followed by one message per file.

In Explorer, select files and choose **Show more options > Send to > NtfyBar** after enabling the entry in General. In PowerShell, from the app folder, use `.\NtfyBar.exe --send "notes.txt" "photo.png"`. Both use the same topic choice as Send Clipboard and fill in the files if Publish opens. Zip folders first. Each send can include up to 20 files of up to 100 MiB each, subject to the server's limits.

## Files and privacy

- `%APPDATA%\NtfyBar\config.json` stores settings, including server addresses, usernames and topic names. Passwords and tokens use Windows DPAPI with CurrentUser scope and are stored as `dpapi:` values.
- In the same folder, `state.json` stores message timestamps and IDs used to resume each stream. `recent.dat` stores the last 200 messages with their read state, fetched long text and saved file paths. The entire history file uses the same Windows account's DPAPI protection.
- Received files stay in the configured download folder. The app marks them as internet downloads where the file system supports it. The rolling log at `%LOCALAPPDATA%\NtfyBar\logs\ntfybar.log` records diagnostics such as counts, message IDs and HTTP status codes. It omits message text, titles, topic names, server addresses and credentials.
- In builds with **Settings › General › Usage Data**, daily anonymous reports include app and Windows versions, feature settings, grouped totals and counts, other installed Padina apps, and a random installation ID. The switch clears the ID and pending counts when turned off. **Show the last report** lets you see what was sent. Usage reports omit topic names, server addresses, messages and file paths.
- Report forms attach app and system details only if you leave that option on. They include whether Windows notifications are allowed, the number of topics and whether notifications are paused. You can review your own report before sending it. Reports can be published as GitHub issues.
- Your ntfy server carries the messages and may cache them and retain attachments. Use HTTPS for sign-in and keep topic names and attachment links private.

The Windows and Mac apps use the same clipboard protocol. Windows uses native notifications and a 200-message panel. The Mac app also has persistent popups, full history, quiet hours, rules, shell commands and plugins. [Mac app](https://github.com/roypadina/NtfyBar) · [Clipboard protocol](docs/PROTOCOL.md)

## Uninstall

Open **Windows Settings › Apps › Installed apps › NtfyBar › Uninstall**. Setup closes NtfyBar and removes its startup entry, Explorer Send to shortcut and notification registration. Your settings, messages and downloaded files stay on the PC. To remove them yourself, delete the NtfyBar data folders above and your configured download folder.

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
