#!/usr/bin/env bash
# OllMem installer (macOS and Linux; on Windows use install.ps1).
#
# Installs OllMem from this checkout as .NET tools, then hands over to
# `ollmem-mcp setup`, which walks you through a complete user installation:
#
#   1. how you want to use OllMem   — MCP server, HTTP API, or both
#   2. how memories are understood  — models via Ollama, models in-process (no
#                                     server: ONNX + llama.cpp), a mix of both,
#                                     or simple keyword matching and rules
#   3. where memories live          — in-memory, SQLite, a git-synced repo,
#                                     or Google Cloud Firestore
#   4. (optional) cloud deployment  — with Firestore persistence the HTTP API
#                                     can be deployed to Firebase (Cloud Run +
#                                     Firebase Hosting)
#
# Setup writes all configuration (including a freshly generated master
# encryption key when persistence is on), smoke-tests the result, and can
# register the MCP server with Claude Desktop, Claude Code, Cursor, VS Code
# (GitHub Copilot), the GitHub Copilot CLI/desktop app, the Gemini CLI and
# Codex, install OllMem's hooks for Claude Code, Cursor, the Copilot CLI and
# the Gemini CLI, and start the HTTP API at login.
#
# Usage:
#   ./install.sh                 interactive install (run from the repo root)
#   ./install.sh --yes --mode both --matching simple --persistence sqlite
#                                non-interactive install (see --help)
#   ./install.sh --uninstall     remove an installation again
#
# Every option is `ollmem-mcp setup`'s. The tools are OllMem.Mcp (`ollmem-mcp`:
# the MCP server, setup and the command line) and OllMem.Api (`ollmem-api`: the
# HTTP API, installed only when you choose it; add it later with
# ./update.sh --add api).
#
# Re-running is safe: it updates the tools to this checkout, keeps the master
# key, and backs up every file it changes.

set -euo pipefail

if [ -t 1 ]; then
  BOLD=$(printf '\033[1m'); DIM=$(printf '\033[2m'); RED=$(printf '\033[31m')
  GREEN=$(printf '\033[32m'); YELLOW=$(printf '\033[33m'); RESET=$(printf '\033[0m')
else
  BOLD=""; DIM=""; RED=""; GREEN=""; YELLOW=""; RESET=""
fi

info()  { printf '%s\n' "${GREEN}==>${RESET} $*"; }
note()  { printf '%s\n' "    ${DIM}$*${RESET}"; }
warn()  { printf '%s\n' "${YELLOW}warning:${RESET} $*"; }
die()   { printf '%s\n' "${RED}error:${RESET} $*" >&2; exit 1; }

NONINTERACTIVE=false; UNINSTALL=false; HELP=false
for arg in "$@"; do
  case "$arg" in
    --yes|-y)    NONINTERACTIVE=true ;;
    --uninstall) UNINSTALL=true ;;
    -h|--help)   HELP=true ;;
  esac
done

TTY=/dev/null
if ! $NONINTERACTIVE && ! $HELP; then
  if [ -t 0 ]; then
    TTY=/dev/stdin
  elif [ -r /dev/tty ]; then
    TTY=/dev/tty
  else
    die "no interactive terminal available — run from a shell, or use --yes with flags"
  fi
fi

confirm() { # "prompt" [default y|n] → 0 for yes; --yes takes the default
  local prompt=$1 default=${2:-y} answer hint
  if $NONINTERACTIVE; then [ "$default" = y ]; return; fi
  if [ "$default" = y ]; then hint="Y/n"; else hint="y/N"; fi
  printf '%s' "${BOLD}${prompt}${RESET} [${hint}]: "
  IFS= read -r answer < "$TTY" || answer=""
  answer=${answer:-$default}
  case "$answer" in [Yy]*) return 0 ;; *) return 1 ;; esac
}

REPO_ROOT=$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd)
[ -f "$REPO_ROOT/OllMem.slnx" ] || die "install.sh must live in the OllMem repository root (OllMem.slnx not found)"
TOOLS_DIR="$HOME/.dotnet/tools"

# ---------------------------------------------------------------------------
# --help: every option is setup's. Show them without installing anything:
# from this checkout when .NET is here, else from an installed ollmem-mcp.
# ---------------------------------------------------------------------------

if $HELP; then
  printf '%s\n\n' "Usage: ./install.sh [options]   (./install.sh --uninstall removes an installation)"
  for candidate in dotnet "$HOME/.dotnet/dotnet"; do
    if { command -v "$candidate" >/dev/null 2>&1 || [ -x "$candidate" ]; } \
       && "$candidate" --list-sdks 2>/dev/null | grep '^10\.' >/dev/null; then
      exec "$candidate" run --project "$REPO_ROOT/src/OllMem.Mcp" --no-launch-profile -v q -- setup --help
    fi
  done
  [ -x "$TOOLS_DIR/ollmem-mcp" ] && exec "$TOOLS_DIR/ollmem-mcp" setup --help
  printf '%s\n' "The options are those of 'ollmem-mcp setup', which needs the .NET 10 SDK:"
  printf '%s\n' "https://dotnet.microsoft.com/download — then run ./install.sh --help again."
  exit 0
fi

# ---------------------------------------------------------------------------
# Uninstall: setup removes the installation, then the tools go.
# ---------------------------------------------------------------------------

if $UNINSTALL; then
  [ -x "$TOOLS_DIR/ollmem-mcp" ] || die "ollmem-mcp is not installed — nothing to uninstall"
  "$TOOLS_DIR/ollmem-mcp" setup "$@" < "$TTY"
  # The tools are shared: they go only with the last installation that uses them.
  remaining=$("$TOOLS_DIR/ollmem-mcp" setup --installations) || die "could not list the remaining installations; the tools were kept"
  if [ -n "$remaining" ]; then
    note "kept the OllMem tools — still used by: $(printf '%s' "$remaining" | tr '\n' ' ')"
  else
    for tool in OllMem.Api OllMem.Mcp; do
      if dotnet tool uninstall -g "$tool" >/dev/null 2>&1; then
        note "removed the $tool tool"
      fi
    done
  fi
  exit 0
fi

# ---------------------------------------------------------------------------
# .NET 10 SDK — builds and runs OllMem.
# ---------------------------------------------------------------------------

DOTNET=""
find_dotnet() {
  for candidate in dotnet "$HOME/.dotnet/dotnet"; do
    if command -v "$candidate" >/dev/null 2>&1 || [ -x "$candidate" ]; then
      # No `grep -q` here: it exits on the first match and, under pipefail, a
      # SIGPIPE to dotnet would fail the pipeline despite a match.
      if "$candidate" --list-sdks 2>/dev/null | grep '^10\.' >/dev/null; then
        DOTNET=$(command -v -- "$candidate" 2>/dev/null || printf '%s' "$candidate")
        return 0
      fi
    fi
  done
  return 1
}

printf '\n%s\n' "${BOLD}OllMem installer${RESET}"; info "Checking dependencies"
if find_dotnet; then
  note ".NET 10 SDK found ($DOTNET)"
else
  warn ".NET 10 SDK not found"
  if confirm "Install the .NET 10 SDK into ~/.dotnet now?"; then
    command -v curl >/dev/null 2>&1 || die "curl is required — install it with your package manager and re-run"
    info "Downloading dotnet-install.sh from microsoft.com"
    installer=$(mktemp)
    curl -fsSL https://dot.net/v1/dotnet-install.sh -o "$installer"
    bash "$installer" --channel 10.0 --install-dir "$HOME/.dotnet"
    rm -f "$installer"
    export DOTNET_ROOT="$HOME/.dotnet" PATH="$HOME/.dotnet:$PATH"
    find_dotnet || die ".NET installation did not produce a working 10.x SDK"
    note "add this to your shell profile to use 'dotnet' yourself:"
    note "  export DOTNET_ROOT=\"\$HOME/.dotnet\"; export PATH=\"\$HOME/.dotnet:\$PATH\""
  else
    die "OllMem needs the .NET 10 SDK: https://dotnet.microsoft.com/download"
  fi
fi

# ---------------------------------------------------------------------------
# The tools, built from this checkout (or taken from $OLLMEM_TOOL_SOURCE, a
# folder of OllMem.Mcp / OllMem.Api packages, at $OLLMEM_TOOL_VERSION).
# ---------------------------------------------------------------------------

FEED=${OLLMEM_TOOL_SOURCE:-}
VERSION=${OLLMEM_TOOL_VERSION:-}
if [ -z "$FEED" ]; then
  FEED=$(mktemp -d)
  trap 'rm -rf "$FEED"' EXIT
  # A version of its own each time, so a re-run always updates the tools.
  VERSION="0.0.0-local.$(date -u +%Y%m%d%H%M%S)"
  info "Building OllMem (dotnet pack, first run downloads packages)"
  for project in OllMem.Mcp OllMem.Api; do
    "$DOTNET" pack "$REPO_ROOT/src/$project" -c Release -o "$FEED" -p:Version="$VERSION" --nologo -v quiet >/dev/null \
      || die "building $project failed"
  done
fi

tool_install() { # PACKAGE — install, or update to this build
  local action=install
  # Not grep -q: under pipefail its early exit can SIGPIPE dotnet (see find_dotnet).
  "$DOTNET" tool list -g | grep -i "^$1 " >/dev/null && action=update
  "$DOTNET" tool "$action" -g "$1" --add-source "$FEED" ${VERSION:+--version "$VERSION"} >/dev/null
}

tool_install OllMem.Mcp || die "could not install the OllMem.Mcp tool"
# The API tool is updated when it is there; setup installs it (from $FEED) only
# when you choose the API.
if [ -x "$TOOLS_DIR/ollmem-api" ]; then
  tool_install OllMem.Api || die "could not update the OllMem.Api tool (is the API running? stop it and re-run)"
fi
note "ollmem-mcp ${VERSION} installed in $TOOLS_DIR"
case ":$PATH:" in
  *":$TOOLS_DIR:"*) ;;
  *) note "$TOOLS_DIR is not on your PATH — add: export PATH=\"\$PATH:$TOOLS_DIR\"" ;;
esac

# ---------------------------------------------------------------------------
# Everything else is `ollmem-mcp setup`.
# ---------------------------------------------------------------------------

# The tools find a ~/.dotnet runtime through DOTNET_ROOT (setup bakes it into the launchers).
# Setup itself runs `dotnet tool`, so that dotnet has to be on PATH too.
case "$DOTNET" in "$HOME/.dotnet/"*) export DOTNET_ROOT="$HOME/.dotnet" PATH="$HOME/.dotnet:$PATH" ;; esac

code=0
"$TOOLS_DIR/ollmem-mcp" setup --add-source "$FEED" "$@" < "$TTY" || code=$?
exit $code
