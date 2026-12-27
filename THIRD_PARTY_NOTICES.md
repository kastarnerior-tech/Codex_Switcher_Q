# Third-Party Notices

## Runtime Dependencies

All 10 production projects in `src/` (`Core`, `Security`, `Storage`, `Profiles`, `Launcher`, `ProcessManager`, `Diagnostics`, `Updater`, `UI`, `App`) have **zero third-party NuGet dependencies** and rely solely on the .NET 10 / WPF / Windows Forms platform libraries.

## Test Dependencies (`tests/` only)

- `Microsoft.NET.Test.Sdk` (17.11.1) — MIT
- `xunit` (2.9.2) — Apache-2.0
- `xunit.runner.visualstudio` (2.8.2) — Apache-2.0

## Build Tooling

- Inno Setup (offline Windows installer compiler) — Inno Setup License

## Upstream Architectural References

**Codex Switcher Q** is an independent C# / .NET 10 / WPF implementation written from scratch; no source code from upstream repositories was copied into `src/`. The design benefited from studying publicly documented behavior and approaches in the following MIT-licensed projects:

- `kociden/chatgpt-switcher` — MIT
- `groov33/chatgpt-switcher` — MIT
- `AliNajafpour/chatgpt-switcher` — MIT
- `AI-Native-Lab/chatgpt-multi-accounts` — MIT
- `GUHPY/multidesktop` — MIT
