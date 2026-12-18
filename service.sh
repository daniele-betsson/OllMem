#!/usr/bin/env bash
# OllMem API service manager.
#
# Sets up the HTTP API of an existing installation as a login service, so it
# starts automatically and keeps running in the background — no terminal
# needed for the graph dashboard or your own apps:
#
#   ./service.sh                 install + start the login service
#   ./service.sh status          is it running? (service state + health check)
#   ./service.sh restart         restart it (e.g. after ./update.sh)
#   ./service.sh logs            tail the API log
#   ./service.sh uninstall       stop it and remove the login service again
#
# macOS uses a launchd agent (com.ollmem.api), Linux a systemd user service
# (ollmem-api). This is `ollmem-mcp service` (also on Windows, as a scheduled
# task), which takes the same commands and options (--prefix, --yes).
set -euo pipefail

mcp="$HOME/.dotnet/tools/ollmem-mcp"
if [ ! -x "$mcp" ]; then
  printf 'error: ollmem-mcp is not installed — run ./install.sh first\n' >&2
  exit 1
fi
exec "$mcp" service "$@"
