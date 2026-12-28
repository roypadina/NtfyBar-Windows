# Contributing to NtfyBar for Windows

Thanks for your interest! Bug reports, feature ideas, docs and code are all welcome.

## Ground rules

- Submit changes to `main` via pull request for the maintainer to review.
- Be respectful. See the [Code of Conduct](CODE_OF_CONDUCT.md).
- Keep changes focused. One logical change per PR, smallest diff that solves it.
- This repo is public. Never commit tokens, real account names, ntfy topics or personal paths.

## Getting started

Use **Windows 11 x64** and the **.NET 10 SDK** for the full build and test suite.
From PowerShell:

```powershell
git clone --recurse-submodules https://github.com/roypadina/NtfyBar-Windows.git
cd NtfyBar-Windows
dotnet build
dotnet test tests/NtfyBar.Core.Tests --no-build
dotnet test tests/NtfyBar.App.Tests --no-build
```

Core tests also run on other systems with the .NET 10 SDK.
Building the installer requires Windows and PowerShell 7.2 or later. See [Build from source](README.md#build-test-and-take-pictures).
The **Windows app** workflow builds the setup and exercises a real update. Run **Test build** by hand to make an
installer artifact for testing on a PC with a throwaway update key.

## Layout

- `src/NtfyBar.Core` contains the config, ntfy streams, publishing, attachments and message storage.
- `src/NtfyBar.App` contains the tray, WPF windows and Windows integration.
- `tests/NtfyBar.Core.Tests` covers Core. `tests/NtfyBar.App.Tests` exercises Windows integration and views. `tools/Pictures` renders the views with invented data.
- `external/NtfyBar` pins the Mac app for shared files. `external/PadinaDesignSystem` supplies the WPF controls and shared kit.
- `publish.ps1` builds the program files. `setup.iss` configures the installer. `Directory.Build.props` sets the app version.

## Workflow

1. **Fork** and branch with `git checkout -b feat/my-thing`.
2. Make your change, run the tests and try it in the built app.
3. Match the surrounding style and keep unrelated changes out. Update the README and changelog for user-visible changes. See [AGENTS.md](AGENTS.md) for changes that affect both apps.
4. Open a **pull request** against `main`. CI must be green and the maintainer must approve.

## Commit messages

Use [Conventional Commits](https://www.conventionalcommits.org), such as `feat: ...`, `fix: ...` or `docs: ...`.

## Feature requests and bugs

- **Feature requests.** Search the [open requests](https://github.com/roypadina/NtfyBar-Windows/issues?q=is%3Aissue+is%3Aopen+label%3Aenhancement) and add a reaction if yours is already there. Otherwise, [open a request](https://github.com/roypadina/NtfyBar-Windows/issues/new?template=feature_request.yml) and say what you're trying to do.
- **Bugs.** Use the [bug report form](https://github.com/roypadina/NtfyBar-Windows/issues/new?template=bug_report.yml).
- **Ko-fi supporters.** You can add your Ko-fi name to put your request at the front of the queue. Timing and scope still depend on the change.
- **Bigger changes.** Open an issue before the PR so we agree on the shape first. Small, focused PRs can come straight in.
- Replies are best effort.
