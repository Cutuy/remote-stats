# Remote Stats

A native macOS menu bar monitor and Windows tray app for Linux (including WSL) and
macOS hosts, inspired by [Stats](https://github.com/exelban/stats).

<img src="docs/screenshot.png" alt="Remote Stats CPU panel with load, history, P/E core bars, and top processes" width="378">
<img src="docs/screenshot-windows.png" alt="Remote Stats Windows client CPU panel connected to a WSL host" width="291">

- CPU and RAM panels with history, load averages, and top-five processes.
- One row of CPU bars: purple P-core threads, teal E-cores on supported Intel hybrid CPUs.
- Network/disk throughput, swap, uptime, and filesystem capacity.
- Small C collector (Linux and macOS) and Swift/WinUI clients. Fixed 1 KiB frames every 2 seconds; the collector sleeps without clients.
- Uses existing SSH keys and host verification. The collector listens on loopback only
  unless you add a Tailscale address.

## Layout

| Path | What |
|---|---|
| `protocol/` | Wire format shared by every collector and client |
| `server/common/` | Collector core: options, listeners, latest-wins delivery, frame encoding, process bookkeeping |
| `server/linux/` | Linux sampler (`/proc`, `/sys`) and systemd user-service installer |
| `server/macos/` | macOS sampler (Mach, sysctl, libproc, IOKit) and LaunchDaemon installer |
| `server/test_server.py` | Collector integration tests on the host OS |
| `clients/macos/` | SwiftUI menu bar client, its build/install scripts and protocol tests |
| `clients/windows/` | WinUI 3 tray client and its tests |

`make server` builds the collector for the OS it runs on; `./scripts/install-server.sh`
runs that OS's installer.

## Install

Requirements: macOS 13+ with Apple command line tools, Linux with a C compiler,
Python 3 and systemd (or a macOS host with command line tools), and working key-based SSH between them. Clone this repository
on both machines in a location of your choice.

**Linux collector**

```sh
./scripts/install-server.sh
# To start at boot without logging in (once per user):
sudo loginctl enable-linger "$USER"
```

**macOS collector** (same command; asks for your password)

```sh
./scripts/install-server.sh
```

It runs as a root LaunchDaemon (`com.cutuy.remote-stats-server`), because macOS lets only
root read other users' and system processes. The binary goes to
`/usr/local/libexec/remote-stats`, logs to `/Library/Logs/remote-stats-server.log`.
Remove it with `sudo launchctl bootout system/com.cutuy.remote-stats-server` and delete
the plist in `/Library/LaunchDaemons`. Memory used follows Activity Monitor (app +
wired + compressed); Page cache is "Cached Files"; Buffers is always 0. P/E bars come
from the CPU clusters (on M5, Super = P and Performance = E).

**Mac client**

```sh
./clients/macos/install.sh
```

Choose `user@host` or an SSH config alias in the app’s settings. The Mac app starts
at login; the Linux user service restarts on failure. Allow Remote Stats in
System Settings → Menu Bar if the labels are hidden.

Set `REMOTE_STATS_PORT` and `REMOTE_STATS_INTERVAL_MS` when installing the server
to override the defaults (47391 and 2000 ms). Match the port in the Mac settings.

**WSL** uses the same installer; the collector detects WSL itself (skips the mirrored
`loopback0` NIC, names WSL's `/init` helpers). Process names show the systemd service
or full executable name instead of truncated `comm`, e.g. `api-gateway`,
`some-tool`, `worker-engine`; other users' processes are tagged `@user`.

**Windows client (direct over Tailscale).** Also listen on the Linux host's Tailscale
address, then point the Windows app at it:

```sh
REMOTE_STATS_BIND="$(tailscale ip -4)" ./scripts/install-server.sh
```

This exposes CPU/memory stats and top process names to your tailnet; restrict it with
Tailscale ACLs if needed. Loopback stays bound for SSH clients.

Build the app on Windows with the .NET 10 SDK (x64 or ARM64; CI builds both):

```powershell
dotnet publish clients/windows/RemoteStats/RemoteStats.csproj -c Release -r win-arm64 -p:Platform=ARM64 -o out/win-arm64
```

Copy the output folder anywhere and run `RemoteStats.exe` (self-contained, no
installer). Enter the collector's Tailscale IP or MagicDNS name in settings. Closing
the window keeps it in the notification area, where the icon shows CPU and RAM bars;
"Start with Windows" adds a per-user Run entry. Settings live in
`%LOCALAPPDATA%\RemoteStats`; crashes are logged to `crash.log` there.

- **Several collectors:** each instance watches one collector in its own window and
  tray icon. Use **New instance…** in the tray menu, or run
  `RemoteStats.exe --instance NAME`; the tray menu also lists the other instances.
  Each has its own settings (`instances\NAME.json`) and "Start with Windows" entry.
  Running an instance that is already open brings its window forward.
- **Fresh data only:** samples reach the window through a latest-wins mailbox, so a
  busy or hidden window never works through a backlog, and the collector never queues
  frames on the link (see [PROTOCOL.md](protocol/PROTOCOL.md)). If no new sample has
  arrived for 2.5 intervals, or one arrived late, the status line says how old the
  data is, the panels dim and the tray bars turn grey.
- Light/dark mode follows Windows and cross-fades instead of snapping (instant when
  Windows animations are off).

## Develop

```sh
make server test                 # collector for this OS (Linux or macOS) + its tests
make mac-client                  # Mac client, native architecture
./clients/macos/test.sh          # Mac client protocol tests
dotnet test clients/windows/RemoteStats.Tests   # Windows client decoder, any OS
```

CPU total is normalized across all logical CPUs; process CPU uses 100% per logical
CPU. RAM used is total minus available; process RAM is RSS. Network counters cover
physical interfaces. [Wire format and metric details](protocol/PROTOCOL.md).

Linux service logs: `journalctl --user -u remote-stats`. Stop with
`systemctl --user disable --now remote-stats`. On Mac, quit from either panel;
the login agent is `com.cutuy.remote-stats` in `~/Library/LaunchAgents`.

[MIT license](LICENSE).
