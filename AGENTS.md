# For coding agents

NtfyBar for Windows is the C# and WPF twin of the Mac menu-bar app. See [CONTRIBUTING.md](CONTRIBUTING.md) for setup and layout.

On Windows, with the .NET 10 SDK and submodules checked out, run:

```powershell
dotnet build NtfyBar.sln
dotnet test tests/NtfyBar.Core.Tests --no-build
dotnet test tests/NtfyBar.App.Tests --no-build
dotnet run --project tools/Pictures --no-build -- pictures
```

Use invented topics, servers and credentials in this public repo, including tests and pictures.

Both apps need changes to shared behavior, stored formats and wording. Make changes to the shared files listed in `shared.txt` in the Mac repo, then update the pin in `external/NtfyBar` and port and test the Windows changes. If a fix starts here, bring it to the Mac repo and update its twin tracking. Every Mac change gets a line in [MAC-CHANGES.md](MAC-CHANGES.md) before the pin passes it: `to do`, `done` or `not for Windows`. The maintainer decides; ask, never answer for them.

The Twin workflow lists Mac changes without an answer in its run summary, and opens one issue labelled `twin` when a change has waited for a day. Record existing Windows gaps in the [README](README.md).
