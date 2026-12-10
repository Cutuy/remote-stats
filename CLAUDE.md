# Notes for agents

## Building the Windows client

The WinUI app (`clients/windows/RemoteStats`) builds only on Windows: the XAML compiler does
not run on Linux/WSL. Build it on a Windows host, not by pushing to trigger CI.

- SDK: .NET 10, per user via `dotnet-install.ps1 -Channel 10.0 -InstallDir %USERPROFILE%\.dotnet -NoPath`
  (no admin, PATH unchanged; call `%USERPROFILE%\.dotnet\dotnet.exe` directly).
- From WSL, copy the working tree to the Windows filesystem first; building from a
  `\\wsl$` path is slow and breaks the XAML compiler.
- Build (ARM64 shown; x64: `-r win-x64 -p:Platform=x64`):
  `dotnet publish clients/windows/RemoteStats/RemoteStats.csproj -c Release -r win-arm64 -p:Platform=ARM64 -o out/win-arm64`
- `dotnet test clients/windows/RemoteStats.Tests` (decoder, mailbox) runs on any OS.

## Layout

Collectors and clients are separate trees: `server/common` (shared core, wire encoding)
plus one sampler per OS in `server/linux` and `server/macos`; clients in `clients/macos`
and `clients/windows`. A new OS implements the `platform_*` functions in
`server/common/server.h`; nothing OS-specific goes into `server/common`.

## macOS collector

Build and test on a Mac (`make server test`). The tests that pause a reader are skipped
there: macOS keeps growing a paused loopback reader's receive buffer, so it never pushes
back. Install with `./scripts/install-server.sh` (root LaunchDaemon, needs sudo).
