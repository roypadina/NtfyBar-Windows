# Changes in the Mac app, and what happens with them here

One line for each change in the [Mac app](https://github.com/roypadina/NtfyBar) since the first Windows version, and for each known gap.
The maintainer decides which changes come to Windows. The Twin workflow lists the changes that have no answer, and is red when the
pin `external/NtfyBar` has passed one. States: `to do`, `done` and the commit here, `not for Windows:` and the reason, `no answer yet`.

| What | Mac | Date | State |
|---|---|---|---|
| The rule action that runs an Apple Shortcut; Windows runs PowerShell commands | – | 2026-12-28 | not for Windows: PowerShell commands do this job |
| A calmer Thread pop-up: one message is one plain card | `500086d` | 2026-12-28 | done `27dca40` |
| Closed rows and the closed Capsule name their topic | `3a0aa63` | 2026-12-28 | done `27dca40` |
| A saved login is only used for its server; Settings keep newer edits | `6848634`, `0c03ec7`, `9f4367e` | 2026-12-29 | done `74ead15` |
| Quitting finishes open work, alerts and copies are not lost or repeated, plugins get what they declare | `9d6953e`, `0c03ec7` | 2026-12-29 | done `74ead15` |
| Version numbers and release texts | `d90c587` | 2026-12-29 | not for Windows: the Mac app's own |
| After a partial send only the rest is left to send; what is added during a send stays | `11a7284`, `ab73c37` | 2026-12-29 | done `74ead15` |
| A rule with unreadable topics matches none; waiting commands are checked again before they start, survive a quit and keep the order of the messages; a half-edited settings file is not applied | `2a81959`, `ab73c37` | 2026-12-29 | done `74ead15` |
| Plugins: cards and history follow the topic's present server, refused sends are reported, a removed source loses its permissions, a failed install keeps the old files, one bad marketplace entry is skipped | `2a81959`, `ab73c37` | 2026-12-29 | done `74ead15` |
| A damaged message history is kept as a copy and a new one starts; the Mac app also tells the user its file name | `2a81959` | 2026-12-29 | done `0cd82d9` |
| Unsent and unsaved work (Publish, Settings, a report) is back after a quit, not only held at an update | `11a7284`, `ab73c37` | 2026-12-29 | done `0cd82d9` |
| A rule whose only topic was removed keeps that scope, so turning it on again does not apply it to every topic | `2a81959` | 2026-12-29 | done `0cd82d9` |
| Version number, release texts and the README of 1.16.3 | `e05ff47`, `ef139d9` | 2026-12-29 | not for Windows: the Mac app's own |
| Discard Edit in Settings: one click drops an unsaved edit of a topic, a server or a rule | `7156485` | 2026-12-29 | done `00ccfdc` |
| The Mac app in Simplified Chinese: every text can be translated, the Chinese, dates in the language of the app | `eac5c21`, `92c5b19` | 2026-12-29 | not for Windows: for now, the maintainer's decision |
| An unsent report keeps its choices, and is stored at every edit | `e5d5c57` | 2026-12-29 | done `1f77524` |
| Version number, release texts, Guide pages and the README of 1.17.0 | `536cce0` | 2026-12-29 | not for Windows: the Mac app's own |
| Sender name and device tag as fields in Settings | `43526ab` | 2026-12-30 | done `ca75ee6` |
| What was sent from here is stored as sent, has its own sign and is never unread; "Sent" in the Recent menu | `43526ab` | 2026-12-30 | done `da6a4a3` |
| Files that arrive together show one notice; a failed download is reported | `43526ab` | 2026-12-30 | done `76d8eda` |
| A download folder of your choice, opened from the menu | `43526ab` | 2026-12-30 | done `76d8eda` |
| Send with NtfyBar in Finder (Windows: Send to) opens Publish; `--topic` and `--send` on the command line | `43526ab` | 2026-12-30 | done `7b71cef` |
| Test Connection, Show Log, pictures in pop-ups, search by topic and file name, Copy and Open per message, Mute and a plan per priority on the topic page, a notice when a server refuses | `43526ab` | 2026-12-30 | done `da6a4a3` |
| Where the Mac went further: a typed title stays on a sent message, a test never names topics to an address that is not saved yet, a redirect has its own notice text, the same words from another device are not taken for our own, files with one name that arrive together are all kept, Open starts only harmless file types | `43526ab` | 2026-12-30 | done `fbb7005` |
| Tests of the command line port | `c6fbdaa`, `7840c88` | 2026-12-30 | not for Windows: tests of the Mac app's own code |
| What was sent from here is known again after a restart, a crash or a long time offline, also what rules and plugins sent | `bb31aa4`, `3b783bb`, `5b12c52`, `d4ab315` | 2026-12-30 | done `b3ad92c` |
| The command `ntfybar`: status, settings, topics, servers, rules, mute, pause, plugins and messages, with permissions that only the user gives; `--send` is part of it | `aca0cdb`, `67bae27`, `5fc206c`, `3c22a8a`, `8d41cb1`, `0e2830f` | 2026-12-30 | done `9a4bb20` |
| A message in Publish keeps its topic when that is switched off or removed | `b6b3b04` | 2026-12-30 | done `9a4bb20` |
| The first-run window includes the switch for sharing anonymous usage data, and nothing is sent before it was shown | `33074de`, `cde42c5` | 2026-12-30 | done `5a5d6dd` |
| What was sent is known again with an answer that was lost, also with empty tags or a line break; a long file name keeps its type; a command answer never shows a full topic name | `6a18bb7`, `647815a` | 2026-12-30 | done `74bb351` |
| Tests of the test round | `ffd8613`, `35bebc2`, `22e7135`, `9871f10`, `1659bb1`, `6e38698` | 2026-12-30 | not for Windows: tests of the Mac app's own code |
| Version number, release texts, Guide pages and the README of 1.18.0 | `c05eca7`, `ba90f18` | 2026-12-30 | not for Windows: the Mac app's own |
| Settings say when the pop-up about a new version comes (when it is out, once a week, never); a found version always shows in the menu and Settings, with the changes of every missed version; pop-ups can be moved and snoozed | `afad4ce`, `7693d6c`, `789fc23`, `f8c994f` | 2026-12-31 | done `b043c84` |
| Version number, release texts and an older changelog cleaned up for 1.19.0 | `34d65c4`, `a520b3f`, `57245fd` | 2026-12-31 | not for Windows: the Mac app's own |
| Copy for Agent: a button and menu item that copies a prompt about a received message, for an agent session that is already running | `3156c88` | 2027-01-01 | done `cc9af45` |
| History keeps what happened to each message (shown, snoozed, closed by itself, what was clicked, why it was not shown) and the app's own notices, with buttons that still work; snooze from the lists; a sender's web request only from a pop-up; days to keep as a free number; Undo after Clear fixed | `87b1100`, `d19a698`, `866c04d`, `2170e71` | 2027-01-01 | done `2bc25f2` |
