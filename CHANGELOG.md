# Changelog

## [Unreleased]

### Added

- Share text, pictures and files with other devices through an ntfy topic.
- Set up a server and topic in Welcome, with an option to save if the connection check fails.
- Click the tray bell to open a searchable panel with topic and unread filters.
- Keep the latest 200 messages and their read state across restarts, encrypted for your Windows account.
- Mark messages read or unread, delete them from the panel and undo deletions.
- Mute one topic or pause all incoming notifications while copying and saving continue.
- Set up multiple servers with no sign-in, a username and password, or an access token.
- Send a test message from the Topics page and check read access from the Servers page.
- Copy text or open links and files from Windows notification buttons.
- Send from the clipboard with a global shortcut, or send files through Explorer or `--send`.
- Install and uninstall NtfyBar from Windows, with settings, messages and downloads kept on uninstall.
- Check for updates from the tray or Settings, with optional automatic installation when the PC is idle.
- Open the NtfyBar Guide for a tour of the panel, topics, clipboard sharing and sending.
- Report a bug or request a feature from NtfyBar, with optional app and system details.
- Review anonymous usage reports or turn them off in Settings.

### Changed

- Start with Windows runs in the tray without opening Welcome. Reopen Welcome from About any time.
- Settings has General, Topics, Servers and About pages and remembers your place while the app runs.
- Publish has a new layout for composing messages and adding files, and keeps your draft if a send fails.
- The panel and windows follow Windows light and dark mode.
- The panel's header shrinks to one line as the list scrolls, so more messages fit.
- Escape clears the search first, then closes the panel.
- Recognized tags appear as symbols in the panel and notifications.

### Fixed

- Notification clicks and requests from another launch arrive even while NtfyBar is starting.
- Marking the search results read leaves unrelated messages unread.
- Message previews show both of their lines at 125% and other display scales.
- The panel opens in its corner after the display scale or the taskbar changes, without a restart.
- Settings warns as soon as a server address uses plain HTTP with sign-in.
- Passwords and tokens entered by hand in the config file are encrypted on startup.
- The app reconnects after sleep and network changes, and tries again after a refused sign-in.
