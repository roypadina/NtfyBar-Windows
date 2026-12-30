# Changelog

## [Unreleased]

### Added

- The Welcome includes the switch for sharing anonymous usage data.
- See messages from your ntfy topics as notifications or pop-ups that stay until you act. A topic can also copy its messages to the clipboard, save attachments or run a command.
- Set up a server and topic in Welcome, with an option to save if the connection check fails.
- Click the tray bell to open a searchable panel with topic and unread filters.
- Keep encrypted message history across restarts with retention limits per topic.
- Search History, open a message’s pop-up again, and undo deletions or bulk read changes from History or the panel.
- Choose notifications, pop-ups and sounds by priority. Set a topic shortcut to copy its newest message, run a command on it or send the clipboard.
- See unread counts on the tray bell, choose which click opens the panel, and open or copy the last eight messages from the tray menu.
- Mute one topic or pause all incoming notifications while copying and saving continue.
- Set up multiple servers with no sign-in, a username and password, or an access token.
- Preview a draft topic plan locally and check read access from the Servers page.
- Copy text or open links and files from Windows notification buttons. Click the notification itself to open its message's link, or its pop-up.
- Send a message or files from Publish or from the clipboard with a topic's own shortcut. Explorer's Send to opens Publish with the files filled in.
- Use `ntfybar` in a terminal to check status, manage settings and rules, or prepare a message in Publish. You choose which topics commands can read or send to and whether commands can change protected settings.
- Install and uninstall NtfyBar from Windows. Uninstall asks whether to delete everything NtfyBar saved, logs included, or to keep it. Received files always stay.
- Check for updates from the tray or Settings, with optional automatic installation when the PC is idle.
- Open the NtfyBar Guide for a tour of the panel, topics, pop-ups, shortcuts, rules and History.
- Report a bug or request a feature from NtfyBar, with optional app and system details.
- Review anonymous usage reports or turn them off in Settings.
- Enable JavaScript plugins in Settings, install them from a marketplace or local folder, and choose plugin conditions, actions and popup cards. Five plugins come bundled, including Alert Card and ACK Button. Plugin scripts run in a Windows AppContainer without access to your files or the network.

### Changed

- Start with Windows is off until you turn it on. It runs in the tray without opening Welcome. Reopen Welcome from About any time.
- Settings has General, Topics, Servers, Rules, Plugins and About pages and remembers your place while the app runs.
- Publish has a new layout for composing messages and adding files. A retry sends only the parts that did not go out.
- The panel and windows follow Windows light and dark mode.
- The panel's header shrinks to one line as the list scrolls, so more messages fit.
- Escape clears the search first, then closes the panel.
- Recognized tags appear as symbols in the panel and notifications. An open message lists all its other tags.
- Messages with low or min priority make no sound unless you chose one for the topic or in a rule. The notices about many messages at once are silent too.

### Fixed

- Test Connection names your topics only to the address they are saved for, never to a new or changed one.
- Open starts only pictures, text, PDF, audio and video. Any other file is shown in its folder.
- Files with the same name that arrive together are all kept.
- A message you sent keeps the title you typed, and the same words from another device are not taken for yours.
- What this PC sent stays its own after a restart, a crash or a night offline, also when a rule or a plugin sent it. Before, it could come back as a new message and run rules again.
- A script can change `config.json` or `rules.json` at the moment NtfyBar reads it.
- When a server sends NtfyBar to another address, the notice says so and opens Settings › Servers.
- File Explorer's Send to entry comes back after reinstalling if you kept your data and had it turned on.
- A saved sign-in is only used for the server it was saved for. After the address changes, Settings asks for it again.
- A rule whose topics cannot be read, or whose only topic was removed, never applies to every topic. Turned on again, it waits until you choose its topics.
- Unsaved work survives a quit or an update: a message in Publish, unsaved edits in Settings and a report you were writing are back at the next start. A password or token you had not saved yet has to be typed again.
- An update waits while a password or token typed in Welcome is not saved yet.
- NtfyBar tells you when a damaged message history was replaced, and which file it kept.
- Quitting, signing out of Windows or a damaged settings file does not lose messages or run an action twice.
- Settings keeps changes made elsewhere while a page is open.
- Saving in Settings can repair broken configuration or rules and keeps the invalid file as a backup.
- Notification clicks and requests from another launch arrive even while NtfyBar is starting.
- Marking the search results read leaves unrelated messages unread.
- Message previews show both of their lines at 125% and other display scales.
- The panel opens in its corner after the display scale or the taskbar changes, without a restart.
- Settings warns as soon as a server address uses plain HTTP with sign-in.
- Passwords and tokens entered by hand in the config file are encrypted on startup.
- The app reconnects after sleep and network changes, and tries again after a refused sign-in.
