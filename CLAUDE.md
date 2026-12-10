# Notes for agents

## Building the Windows client

The WinUI app (`windows/RemoteStats`) builds only on Windows: the XAML compiler does
not run on Linux/WSL. Build it on a Windows host, not by pushing to trigger CI.

- SDK: .NET 10, per user via `dotnet-install.ps1 -Channel 10.0 -InstallDir %USERPROFILE%\.dotnet -NoPath`
  (no admin, PATH unchanged; call `%USERPROFILE%\.dotnet\dotnet.exe` directly).
- From WSL, copy the working tree to the Windows filesystem first; building from a
  `\\wsl$` path is slow and breaks the XAML compiler.
- Build (ARM64 shown; x64: `-r win-x64 -p:Platform=x64`):
  `dotnet publish windows/RemoteStats/RemoteStats.csproj -c Release -r win-arm64 -p:Platform=ARM64 -o out/win-arm64`
- `dotnet test windows/RemoteStats.Tests` (decoder, mailbox) runs on any OS.
