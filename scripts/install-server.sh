#!/bin/bash
# Installs the collector for this OS: server/linux (systemd user service) or
# server/macos (root LaunchDaemon). Same environment variables on both.
set -euo pipefail
cd "$(dirname "$0")/.."
case "$(uname -s)" in
  Linux) exec ./server/linux/install.sh ;;
  Darwin) exec ./server/macos/install.sh ;;
  *) echo "Unsupported OS: $(uname -s)" >&2; exit 1 ;;
esac
