#!/bin/bash
# Install the macOS collector as a root LaunchDaemon (root reads every process; a
# user-level collector would see only that user's). Builds as you, installs with sudo.
set -euo pipefail
cd "$(dirname "$0")/../.."
make server
label=com.cutuy.remote-stats-server
install_dir=/usr/local/libexec/remote-stats
plist="/Library/LaunchDaemons/$label.plist"
staged="$(mktemp -d)"
trap 'rm -rf "$staged"' EXIT
python3 - "$install_dir/remote-stats-server" "$staged/$label.plist" "$label" <<'PY'
import ipaddress, os, plistlib, sys
binary, destination, label = sys.argv[1:]
port = int(os.environ.get('REMOTE_STATS_PORT', '47391'))
interval = int(os.environ.get('REMOTE_STATS_INTERVAL_MS', '2000'))
if not 1 <= port <= 65535 or not 500 <= interval <= 60000:
    raise SystemExit('Invalid port or sample interval (500..60000ms)')
# Extra listen addresses (e.g. a Tailscale IP for direct Windows clients).
# Loopback is always kept for SSH-tunnelled clients.
binds = ['127.0.0.1']
for item in os.environ.get('REMOTE_STATS_BIND', '').replace(',', ' ').split():
    address = str(ipaddress.IPv4Address(item))
    if address not in binds:
        binds.append(address)
if len(binds) > 4:
    raise SystemExit('At most four listen addresses')
arguments = [binary, '--port', str(port), '--interval-ms', str(interval)]
for b in binds:
    arguments += ['--bind', b]
with open(destination, 'wb') as f:
    plistlib.dump({
        'Label': label,
        'ProgramArguments': arguments,
        'RunAtLoad': True,
        # A Tailscale address that is not up yet fails to bind; retry until it is.
        'KeepAlive': True,
        'ThrottleInterval': 10,
        'Nice': 10,
        'LowPriorityIO': True,
        'ProcessType': 'Utility',
        'StandardErrorPath': '/Library/Logs/remote-stats-server.log',
    }, f)
PY
echo "Installing $install_dir/remote-stats-server and $plist (sudo)."
sudo /bin/bash -s "$PWD/bin/remote-stats-server" "$staged/$label.plist" "$install_dir" "$plist" "$label" <<'SH'
set -euo pipefail
binary="$1" staged="$2" install_dir="$3" plist="$4" label="$5"
launchctl bootout "system/$label" 2>/dev/null || true
install -d -o root -g wheel -m 755 "$install_dir"
install -o root -g wheel -m 755 "$binary" "$install_dir/remote-stats-server"
install -o root -g wheel -m 644 "$staged" "$plist"
launchctl bootstrap system "$plist"
SH
sleep 1
launchctl print "system/$label" | grep -E '^\s*(state|pid|last exit code)' || true
echo "Logs: /Library/Logs/remote-stats-server.log"
