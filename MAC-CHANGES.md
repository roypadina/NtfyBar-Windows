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
