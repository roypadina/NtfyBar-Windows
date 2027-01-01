# Changelog

## [Unreleased]

### Added

- Choose when a pop-up tells you about a new version: when it is out, once a week or never. The tray menu and Settings always show it, with the changes of every version you missed.
- Drag pop-ups to move them, or snooze an unread message for 15 minutes, 1 hour or 4 hours.
- **Copy for Agent** copies a prompt about a received message from its pop-up or menu for an agent session you already have open.

### Fixed

- Untagged messages no longer disappear when they match a tagged message you just sent.
- Old cached messages no longer get mistaken for a message you just sent with the same text.
- Command output shortens private topic names even when invisible characters hide them in labels or text.

## [1.17.1] - 2026-12-30

The first public version, a beta. NtfyBar shows the messages of your ntfy topics by the clock on Windows. Scripts and servers send them with one HTTP request. Each topic decides what happens: a notification, a pop-up that stays until you act, a copy to the clipboard, a saved file, a command, or nothing.

### Added

- Several servers and topics, on ntfy.sh or your own server, with no sign-in, a password or an access token.
- Notifications, pop-ups and sounds by priority. Mute one topic or pause everything, while copying and saving go on.
- A panel with search and filters, and a History that is kept encrypted, with undo for what you delete or mark read.
- Send text and files: from the Publish window, from Explorer's Send to, or with a topic's own shortcut.
- The command `ntfybar`, for the terminal, scripts and agents: status, settings, rules, and a message prepared in Publish. You choose which topics commands may read or send to, and whether they may change protected settings.
- Rules that act on what arrives, and plugins from a marketplace or a folder. Plugin scripts run without access to your files or the network.
- Work in Publish, in Settings and in a report survives a quit or an update.
- A Welcome, a guide, bug reports without a GitHub account, and anonymous usage data that you can look at and turn off, from the Welcome on.
- A setup for one user without administrator rights, and signed updates. A new version that does not start is replaced by the one before.
