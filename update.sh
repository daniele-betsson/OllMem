#!/usr/bin/env bash
# OllMem updater.
#
# Updates an existing installation to the current source, keeping every bit of
# configuration — including the master encryption key — exactly as it is. Use
# it to roll out new OllMem features, such as the browser graph dashboard, onto
# a machine that already runs OllMem:
#
#   git pull            (or let the updater do it)
#   ./update.sh
#
# It rebuilds the tools (OllMem.Mcp, OllMem.Api) from this checkout, then runs
# `ollmem-mcp setup --update`, which can also add a component that wasn't part
# of the original install. The graph dashboard is served by the HTTP API, so an
# MCP-only installation is asked whether to add it (default: no; --add api adds it
# without asking).
#
# Usage:
#   ./update.sh                  interactive update (run from the repo root)
#   ./update.sh --yes            non-interactive: rebuild what's installed
#   ./update.sh --yes --add api  non-interactive: also add the HTTP API
#
# Agent hooks for Claude Code, Cursor, the GitHub Copilot CLI or the Gemini CLI
# are refreshed; an agent found without them is offered them (non-interactively
# only with --hooks).
#
# It can also switch how memories are understood — the models: Ollama,
# in-process models with no server (ONNX embeddings + llama.cpp chat), a mix,
# or simple keyword matching. `./update.sh --models` asks again (or pass the
# same model flags as install.sh); it rewrites only the model lines of
# ollmem.env, downloads what the new choice needs, and offers to re-embed
# stored memories when the search model changed.
#
# What it never touches: ollmem.env answers you gave at install time (other
# than the model lines, and only when you ask to change them), the master
# key, stored memories (except new vectors after a search-model switch, when
# you agree), MCP client registrations, anyone else's hooks in the agents'
# hook files, and services you did not install.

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

usage() {
  cat <<'EOF'
OllMem updater

Usage: ./update.sh [options]

Updates an existing OllMem installation to the current source without
changing any configuration. Run it from the repository root after pulling
new code (it offers to pull for you when the checkout is clean).

Options:
  --prefix PATH        Installation to update        (default: ~/.ollmem)
  --add api|mcp|both   Also install a component the original install skipped
                       (the /graph dashboard, the /admin panel and remote
                       MCP at /mcp need the HTTP API)
  --port N             HTTP API port when adding the API  (default: 5021)
  --no-pull            Never git pull; build the checkout as-is
  --models             Choose the models again (how memories are understood)
  --matching ollama|local|simple|custom   Model preset (implies --models)
  --embeddings ollama|onnx|simple         Meaning search backend (implies --models)
  --chat ollama|llamacpp|none             Fact-extraction backend (implies --models)
  --ollama-endpoint URL / --embed-model NAME / --chat-model NAME   Ollama settings
  --onnx-variant int8|fp32                In-process embedding model
  --llamacpp-model SPEC                   In-process chat model: ollama:<name>[:<tag>],
                                          a .gguf path, or download
  --no-reembed         Don't re-embed stored memories after a search-model switch
  --hooks              Install OllMem's hooks for every agent found without them
                       (Claude Code, Cursor, GitHub Copilot CLI, Gemini CLI)
  --hooks-clients LIST Only these agents, comma-separated: claude,cursor,copilot,gemini
  --no-hooks           Leave every agent's hooks alone (no refresh, no offer)
  --hooks-owner NAME   Owner identity for newly installed hooks
                       (default: OLLMEM_OWNER from ollmem.env, else your login name)
  --yes, -y            Non-interactive: never prompt, take defaults
  -h, --help           Show this help
EOF
}

NO_PULL=false; NONINTERACTIVE=false
for arg in "$@"; do
  case "$arg" in
    --no-pull) NO_PULL=true ;;
    --yes|-y)  NONINTERACTIVE=true ;;
    -h|--help) usage; exit 0 ;;
  esac
done

TTY=/dev/null
if ! $NONINTERACTIVE; then
  if [ -t 0 ]; then
    TTY=/dev/stdin
  elif [ -r /dev/tty ]; then
    TTY=/dev/tty
  else
    die "no interactive terminal available — run from a shell, or use --yes"
  fi
fi

confirm() {
  local prompt=$1 default=${2:-y} answer hint
  if $NONINTERACTIVE; then [ "$default" = y ]; return; fi
  if [ "$default" = y ]; then hint="Y/n"; else hint="y/N"; fi
  printf '%s' "${BOLD}${prompt}${RESET} [${hint}]: "
  IFS= read -r answer < "$TTY" || answer=""
  answer=${answer:-$default}
  case "$answer" in [Yy]*) return 0 ;; *) return 1 ;; esac
}

REPO_ROOT=$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd)
[ -f "$REPO_ROOT/OllMem.slnx" ] || die "update.sh must live in the OllMem repository root (OllMem.slnx not found)"
TOOLS_DIR="$HOME/.dotnet/tools"
[ -x "$TOOLS_DIR/ollmem-mcp" ] || [ -d "$HOME/.ollmem/app" ] || die "OllMem is not installed — run ./install.sh first"

# ---------------------------------------------------------------------------
# Refresh the source (skipped when you have local changes)
# ---------------------------------------------------------------------------

OLD_REV=$(git -C "$REPO_ROOT" rev-parse --short HEAD 2>/dev/null || echo "unknown")
if ! $NO_PULL && git -C "$REPO_ROOT" rev-parse --git-dir >/dev/null 2>&1; then
  if [ -n "$(git -C "$REPO_ROOT" status --porcelain 2>/dev/null)" ]; then
    note "local changes in the checkout — skipping git pull, building your working copy"
  elif git -C "$REPO_ROOT" rev-parse --abbrev-ref '@{u}' >/dev/null 2>&1; then
    if confirm "Pull the latest OllMem source (git pull --ff-only)?" y; then
      git -C "$REPO_ROOT" pull --ff-only || warn "git pull failed — building the current checkout instead"
    fi
  else
    note "no upstream remote configured — building the current checkout"
  fi
fi
NEW_REV=$(git -C "$REPO_ROOT" rev-parse --short HEAD 2>/dev/null || echo "unknown")

# ---------------------------------------------------------------------------
# .NET SDK (same detection as install.sh; never installed by the updater)
# ---------------------------------------------------------------------------

DOTNET=""
for candidate in dotnet "$HOME/.dotnet/dotnet"; do
  if command -v "$candidate" >/dev/null 2>&1 || [ -x "$candidate" ]; then
    # No `grep -q` here: it exits on the first match and, under pipefail, a
    # SIGPIPE to dotnet would fail the pipeline despite a match.
    if "$candidate" --list-sdks 2>/dev/null | grep '^10\.' >/dev/null; then
      DOTNET=$(command -v -- "$candidate" 2>/dev/null || printf '%s' "$candidate")
      break
    fi
  fi
done
[ -n "$DOTNET" ] || die ".NET 10 SDK not found — ./install.sh can install it for you"
case "$DOTNET" in "$HOME/.dotnet/"*) export DOTNET_ROOT="$HOME/.dotnet" PATH="$HOME/.dotnet:$PATH" ;; esac

# ---------------------------------------------------------------------------
# Rebuild the tools (or take them from $OLLMEM_TOOL_SOURCE at $OLLMEM_TOOL_VERSION)
# ---------------------------------------------------------------------------

printf '\n'
if [ "$OLD_REV" = "$NEW_REV" ]; then
  info "Rebuilding OllMem at $NEW_REV"
else
  info "Rebuilding OllMem ($OLD_REV → $NEW_REV)"
fi

FEED=${OLLMEM_TOOL_SOURCE:-}
VERSION=${OLLMEM_TOOL_VERSION:-}
if [ -z "$FEED" ]; then
  FEED=$(mktemp -d)
  trap 'rm -rf "$FEED"' EXIT
  VERSION="0.0.0-local.$(date -u +%Y%m%d%H%M%S)"
  for project in OllMem.Mcp OllMem.Api; do
    "$DOTNET" pack "$REPO_ROOT/src/$project" -c Release -o "$FEED" -p:Version="$VERSION" --nologo -v quiet >/dev/null \
      || die "building $project failed"
  done
fi

tool_install() { # PACKAGE — install, or update to this build
  local action=install
  # Not grep -q: under pipefail its early exit can SIGPIPE dotnet.
  "$DOTNET" tool list -g | grep -i "^$1 " >/dev/null && action=update
  "$DOTNET" tool "$action" -g "$1" --add-source "$FEED" ${VERSION:+--version "$VERSION"} >/dev/null
}

tool_install OllMem.Mcp || die "could not update the OllMem.Mcp tool"
note "MCP server rebuilt"
# Only when it is there: setup installs it (from $FEED) when the API is added.
if [ -x "$TOOLS_DIR/ollmem-api" ]; then
  tool_install OllMem.Api || die "could not update the OllMem.Api tool"
  note "HTTP API rebuilt"
fi

# ---------------------------------------------------------------------------
# Everything else is `ollmem-mcp setup --update`.
# ---------------------------------------------------------------------------

code=0
"$TOOLS_DIR/ollmem-mcp" setup --update --add-source "$FEED" "$@" < "$TTY" || code=$?
if [ "$OLD_REV" != "$NEW_REV" ]; then
  note "source: $OLD_REV → $NEW_REV"
fi
exit $code
