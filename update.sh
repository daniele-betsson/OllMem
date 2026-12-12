#!/usr/bin/env bash
# OllMem updater.
#
# Rebuilds an existing installation (created by ./install.sh) from the current
# source, keeping every bit of configuration — including the master encryption
# key — exactly as it is. Use it to roll out new OllMem features, such as the
# browser graph dashboard, onto a machine that already runs OllMem:
#
#   git pull            (or let the updater do it)
#   ./update.sh
#
# The updater can also add a component that wasn't part of the original
# install. The graph dashboard is served by the HTTP API, so an MCP-only
# installation is offered the API automatically (or force it: --add api).
#
# Usage:
#   ./update.sh                  interactive update (run from the repo root)
#   ./update.sh --yes            non-interactive: rebuild what's installed
#   ./update.sh --yes --add api  non-interactive: also add the HTTP API
#
# Agent hooks installed by install.sh (or `ollmem-mcp install-hooks`) for
# Claude Code, Cursor, the GitHub Copilot CLI or the Gemini CLI are refreshed
# to the rebuilt launcher; an agent found without them is offered them
# (non-interactively only with --hooks).
#
# It can also switch how memories are understood — the models: Ollama,
# in-process models with no server (ONNX embeddings + llama.cpp chat), a mix,
# or simple keyword matching. `./update.sh --models` asks again (or pass the
# same model flags as install.sh); it rewrites only the model lines of
# ollmem.env, downloads what the new choice needs, and offers to re-embed
# stored memories when the search model changed.
#
# AI tools are set up like by install.sh: memory notes it wrote are refreshed,
# and a tool found without OllMem is offered it (non-interactively only with
# --register). Existing MCP registrations are left as they are.
#
# What it never touches: ollmem.env answers you gave at install time (other
# than the model lines, and only when you ask to change them), the master
# key, stored memories (except new vectors after a search-model switch, when
# you agree), existing MCP client registrations, anyone else's hooks in the agents'
# hook files, and services you did not install.

set -euo pipefail

# ---------------------------------------------------------------------------
# Output helpers (same conventions as install.sh)
# ---------------------------------------------------------------------------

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

Rebuilds an existing OllMem installation from the current source without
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
  --register           Set up every AI tool found without OllMem: register the
                       MCP server and add the memory note
  --no-instructions    Leave every tool's instructions file alone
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

# ---------------------------------------------------------------------------
# Command-line flags
# ---------------------------------------------------------------------------

OPT_PREFIX=""; OPT_ADD=""; OPT_PORT=""
NO_PULL=false; NONINTERACTIVE=false
OPT_REGISTER=false; NO_NOTES=false
OPT_HOOKS=false; NO_HOOKS=false; OPT_HOOKS_OWNER=""; OPT_HOOKS_CLIENTS=""
OPT_MODELS=false; OPT_MATCHING=""; OPT_EMBEDDINGS=""; OPT_CHAT=""
OPT_OLLAMA_ENDPOINT=""; OPT_EMBED_MODEL=""; OPT_CHAT_MODEL=""
OPT_ONNX_VARIANT=""; OPT_LLAMACPP_MODEL=""; OPT_NO_REEMBED=false

while [ $# -gt 0 ]; do
  case "$1" in
    --prefix)  OPT_PREFIX=${2:?--prefix needs a value}; shift 2 ;;
    --add)     OPT_ADD=${2:?--add needs a value}; shift 2 ;;
    --port)    OPT_PORT=${2:?--port needs a value}; shift 2 ;;
    --no-pull) NO_PULL=true; shift ;;
    --register) OPT_REGISTER=true; shift ;;
    --no-instructions) NO_NOTES=true; shift ;;
    --hooks)   OPT_HOOKS=true; shift ;;
    --no-hooks) NO_HOOKS=true; shift ;;
    --hooks-owner) OPT_HOOKS_OWNER=${2:?--hooks-owner needs a value}; shift 2 ;;
    --hooks-clients) OPT_HOOKS_CLIENTS=${2:?--hooks-clients needs a value}; shift 2 ;;
    --models)  OPT_MODELS=true; shift ;;
    --matching)        OPT_MATCHING=${2:?--matching needs a value}; OPT_MODELS=true; shift 2 ;;
    --embeddings)      OPT_EMBEDDINGS=${2:?--embeddings needs a value}; OPT_MODELS=true; shift 2 ;;
    --chat)            OPT_CHAT=${2:?--chat needs a value}; OPT_MODELS=true; shift 2 ;;
    --ollama-endpoint) OPT_OLLAMA_ENDPOINT=${2:?--ollama-endpoint needs a value}; shift 2 ;;
    --embed-model)     OPT_EMBED_MODEL=${2:?--embed-model needs a value}; shift 2 ;;
    --chat-model)      OPT_CHAT_MODEL=${2:?--chat-model needs a value}; shift 2 ;;
    --onnx-variant)    OPT_ONNX_VARIANT=${2:?--onnx-variant needs a value}; shift 2 ;;
    --llamacpp-model)  OPT_LLAMACPP_MODEL=${2:?--llamacpp-model needs a value}; shift 2 ;;
    --no-reembed)      OPT_NO_REEMBED=true; shift ;;
    --yes|-y)  NONINTERACTIVE=true; shift ;;
    -h|--help) usage; exit 0 ;;
    *)         die "unknown option: $1 (see --help)" ;;
  esac
done

case "$OPT_ADD" in ""|api|mcp|both) ;; *) die "--add must be api, mcp or both" ;; esac

# ---------------------------------------------------------------------------
# Prompt helpers (honour --yes by falling back to defaults)
# ---------------------------------------------------------------------------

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

ask() {
  local var=$1 prompt=$2 default=${3-} answer
  if $NONINTERACTIVE; then
    printf -v "$var" '%s' "$default"
    return 0
  fi
  printf '%s' "${BOLD}${prompt}${RESET} [${default}]: "
  IFS= read -r answer < "$TTY" || answer=""
  printf -v "$var" '%s' "${answer:-$default}"
}

confirm() {
  local prompt=$1 default=${2:-y} answer hint
  if $NONINTERACTIVE; then
    [ "$default" = y ]
    return
  fi
  if [ "$default" = y ]; then hint="Y/n"; else hint="y/N"; fi
  printf '%s' "${BOLD}${prompt}${RESET} [${hint}]: "
  IFS= read -r answer < "$TTY" || answer=""
  answer=${answer:-$default}
  case "$answer" in [Yy]*) return 0 ;; *) return 1 ;; esac
}

expand_tilde() {
  local var=$1 val
  eval "val=\${$var}"
  case "$val" in "~"*) printf -v "$var" '%s' "$HOME${val#\~}" ;; esac
}

OS=$(uname -s)

# ---------------------------------------------------------------------------
# Locate the source and the installation
# ---------------------------------------------------------------------------

REPO_ROOT=$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd)
[ -f "$REPO_ROOT/OllMem.slnx" ] || die "update.sh must live in the OllMem repository root (OllMem.slnx not found)"

PREFIX=$OPT_PREFIX
[ -n "$PREFIX" ] || ask PREFIX "OllMem installation to update" "$HOME/.ollmem"
expand_tilde PREFIX
ENV_FILE="$PREFIX/ollmem.env"

[ -f "$ENV_FILE" ] || die "no OllMem installation found at $PREFIX — run ./install.sh first"

HAVE_API=false; HAVE_MCP=false
[ -d "$PREFIX/app/api" ] && HAVE_API=true
[ -d "$PREFIX/app/mcp" ] && HAVE_MCP=true
$HAVE_API || $HAVE_MCP || die "$PREFIX contains no built components — run ./install.sh first"

printf '\n%s\n' "${BOLD}OllMem updater${RESET}"
note "installation: $PREFIX"
note "installed:    $($HAVE_API && printf 'HTTP API ')$($HAVE_MCP && printf 'MCP server')"

# ---------------------------------------------------------------------------
# Components to (re)build — offer the API when it's missing, since the
# browser graph dashboard (/graph) is served by it.
# ---------------------------------------------------------------------------

ADD_API=false; ADD_MCP=false
case "$OPT_ADD" in
  api)  ADD_API=true ;;
  mcp)  ADD_MCP=true ;;
  both) ADD_API=true; ADD_MCP=true ;;
esac
$HAVE_API && ADD_API=false
$HAVE_MCP && ADD_MCP=false

if ! $HAVE_API && ! $ADD_API && ! $NONINTERACTIVE; then
  printf '\n'
  note "This installation has no HTTP API. New OllMem versions include a browser"
  note "dashboard (http://localhost:<port>/graph) that is served by the API."
  if confirm "Add the HTTP API so you get the dashboard?" y; then
    ADD_API=true
  fi
fi

API_PORT=""
if $HAVE_API || $ADD_API; then
  # An existing install keeps its configured port; adding the API asks for one.
  API_PORT=$(sed -n "s|^ASPNETCORE_URLS='http://localhost:\([0-9]*\)'\$|\1|p" "$ENV_FILE" | head -n1)
  if [ -z "$API_PORT" ]; then
    if [ -n "$OPT_PORT" ]; then API_PORT=$OPT_PORT; else ask API_PORT "Port for the HTTP API" "5021"; fi
    [[ "$API_PORT" =~ ^[0-9]+$ ]] && [ "$API_PORT" -ge 1 ] && [ "$API_PORT" -le 65535 ] || die "not a port number: $API_PORT"
  fi
fi

# ---------------------------------------------------------------------------
# Models — kept as they are unless you ask to change them (--models, a model
# flag, or yes to the question below). See scripts/model-setup.sh.
# ---------------------------------------------------------------------------

. "$REPO_ROOT/scripts/model-setup.sh"
models_detect_current
CHANGE_MODELS=$OPT_MODELS
if ! $CHANGE_MODELS && ! $NONINTERACTIVE; then
  printf '\n'
  note "models now: search $(models_label "$PREV_EMBED_BACKEND"), extraction $(models_label "$PREV_CHAT_BACKEND")"
  confirm "Change how OllMem understands memories (Ollama, in-process models, or simple)?" n && CHANGE_MODELS=true
fi
if $CHANGE_MODELS; then
  if $NONINTERACTIVE && [ -z "$OPT_MATCHING" ] && [ -z "$OPT_EMBEDDINGS" ] && [ -z "$OPT_CHAT" ]; then
    die "--models with --yes needs --matching ollama|local|simple (or --embeddings and --chat)"
  fi
  models_choose
fi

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
      # Resolve to an absolute path: launchers baked into services run with
      # a minimal PATH where a bare 'dotnet' is not found.
      DOTNET=$(command -v -- "$candidate" 2>/dev/null || printf '%s' "$candidate")
      break
    fi
  fi
done
[ -n "$DOTNET" ] || die ".NET 10 SDK not found — ./install.sh can install it for you"

# ---------------------------------------------------------------------------
# Build
# ---------------------------------------------------------------------------

printf '\n'
if [ "$OLD_REV" = "$NEW_REV" ]; then
  info "Rebuilding OllMem at $NEW_REV"
else
  info "Rebuilding OllMem ($OLD_REV → $NEW_REV)"
fi

BUILD_API=false; BUILD_MCP=false
{ $HAVE_API || $ADD_API; } && BUILD_API=true
{ $HAVE_MCP || $ADD_MCP; } && BUILD_MCP=true

if $BUILD_API; then
  "$DOTNET" publish "$REPO_ROOT/src/OllMem.Api" -c Release -o "$PREFIX/app/api" --nologo -v quiet
  note "HTTP API rebuilt"
fi
if $BUILD_MCP; then
  "$DOTNET" publish "$REPO_ROOT/src/OllMem.Mcp" -c Release -o "$PREFIX/app/mcp" --nologo -v quiet
  note "MCP server rebuilt"
fi

# ---------------------------------------------------------------------------
# Configuration — only ever EXTENDED, never rewritten. A newly added API
# gets its listen address appended; everything else stays byte-for-byte.
# ---------------------------------------------------------------------------

if $ADD_API && ! grep -q '^ASPNETCORE_URLS=' "$ENV_FILE"; then
  cp -- "$ENV_FILE" "$ENV_FILE.bak"
  {
    echo
    echo "# HTTP API listen address (added by update.sh on $(date -u +%Y-%m-%dT%H:%M:%SZ))"
    echo "ASPNETCORE_URLS='http://localhost:$API_PORT'"
  } >> "$ENV_FILE"
  note "added the API listen address to $ENV_FILE (previous version in ollmem.env.bak)"
fi

if $CHANGE_MODELS; then
  models_rewrite_env
  note "model settings rewritten in $ENV_FILE (previous version in ollmem.env.bak)"
  models_fetch
fi

# ---------------------------------------------------------------------------
# Launchers — regenerated so template improvements ship with updates.
# ---------------------------------------------------------------------------

mkdir -p "$PREFIX/bin"

if $BUILD_API; then
  cat > "$PREFIX/bin/ollmem-api" <<EOF
#!/usr/bin/env bash
# Starts the OllMem HTTP API with the configuration from ollmem.env.
set -euo pipefail
set -a; . "$ENV_FILE"; set +a
${DOTNET_ROOT:+export DOTNET_ROOT="$DOTNET_ROOT"
}exec "$DOTNET" "$PREFIX/app/api/OllMem.Api.dll" "\$@"
EOF
  chmod +x "$PREFIX/bin/ollmem-api"
fi

if $BUILD_MCP; then
  cat > "$PREFIX/bin/ollmem-mcp" <<EOF
#!/usr/bin/env bash
# Starts the OllMem MCP server (stdio) with the configuration from ollmem.env.
set -euo pipefail
set -a; . "$ENV_FILE"; set +a
# Lets 'ollmem-mcp install-hooks' point Claude Code's hooks at this launcher.
export OLLMEM_LAUNCHER="$PREFIX/bin/ollmem-mcp"
${DOTNET_ROOT:+export DOTNET_ROOT="$DOTNET_ROOT"
}exec "$DOTNET" "$PREFIX/app/mcp/OllMem.Mcp.dll" "\$@"
EOF
  chmod +x "$PREFIX/bin/ollmem-mcp"
fi

# Mirror the PATH choice made at install time: if any launcher of this
# installation is already linked into ~/.local/bin, keep the set complete.
LINKED=false
for name in ollmem-api ollmem-mcp; do
  link="$HOME/.local/bin/$name"
  if [ -L "$link" ]; then
    case "$(readlink -- "$link")" in "$PREFIX"/*) LINKED=true ;; esac
  fi
done
if $LINKED; then
  $BUILD_API && ln -sf "$PREFIX/bin/ollmem-api" "$HOME/.local/bin/ollmem-api"
  $BUILD_MCP && ln -sf "$PREFIX/bin/ollmem-mcp" "$HOME/.local/bin/ollmem-mcp"
fi

# ---------------------------------------------------------------------------
# Agent hooks — refresh installed ones (new launcher path, timeouts or events
# ship with updates), offer them to agents found without them.
# ---------------------------------------------------------------------------

HOOKS_STATE=""
HOOK_CLIENTS="claude cursor copilot gemini"
add_hooks_state() { HOOKS_STATE="${HOOKS_STATE}    - $1"$'\n'; }

hook_client_label() {
  case $1 in
    claude)  echo "Claude Code" ;;
    cursor)  echo "Cursor" ;;
    copilot) echo "GitHub Copilot CLI" ;;
    gemini)  echo "Gemini CLI" ;;
  esac
}

hook_client_file() {
  case $1 in
    claude)  echo "$HOME/.claude/settings.json" ;;
    cursor)  echo "$HOME/.cursor/hooks.json" ;;
    copilot) echo "${COPILOT_HOME:-$HOME/.copilot}/hooks/ollmem.json" ;;
    gemini)  echo "$HOME/.gemini/settings.json" ;;
  esac
}

hook_client_present() {
  case $1 in
    claude)  command -v claude >/dev/null 2>&1 || [ -d "$HOME/.claude" ] ;;
    cursor)  command -v cursor-agent >/dev/null 2>&1 || [ -d "$HOME/.cursor" ] ;;
    copilot) command -v copilot >/dev/null 2>&1 || [ -d "${COPILOT_HOME:-$HOME/.copilot}" ] ;;
    gemini)  command -v gemini >/dev/null 2>&1 || [ -d "$HOME/.gemini" ] ;;
    *)       return 1 ;;
  esac
}

hook_client_installed() {
  local file; file=$(hook_client_file "$1")
  [ -f "$file" ] && grep -Eq 'ollmem[^"]*hook +session-start' "$file"
}

hook_client_wanted() {
  [ -z "$OPT_HOOKS_CLIENTS" ] && return 0
  case ",$OPT_HOOKS_CLIENTS," in *,"$1",*) return 0 ;; esac
  return 1
}

if [ -n "$OPT_HOOKS_CLIENTS" ]; then
  for _c in $(printf '%s' "$OPT_HOOKS_CLIENTS" | tr ',' ' '); do
    case " $HOOK_CLIENTS " in *" $_c "*) ;; *) die "--hooks-clients: unknown agent '$_c' (use: claude,cursor,copilot,gemini)" ;; esac
  done
fi

# The owner the existing hooks run as: ollmem.env first, else the command
# line of any agent's installed session-start hook.
hooks_owner() {
  local owner client file
  owner=$(set +eu; . "$ENV_FILE" >/dev/null 2>&1; printf '%s' "${OLLMEM_OWNER:-}")
  if [ -z "$owner" ]; then
    for client in $HOOK_CLIENTS; do
      hook_client_installed "$client" || continue
      file=$(hook_client_file "$client")
      owner=$(sed -nE "s/.*hook session-start( --client [a-z]+)? --owner ('[^']*'|[^\" ]*).*/\2/p" "$file" | head -n1)
      owner=${owner#\'}; owner=${owner%\'}
      [ -n "$owner" ] && break
    done
  fi
  printf '%s' "$owner"
}

run_install_hooks() { # CLIENT OWNER
  local client=$1 owner=$2 out
  if out=$("$PREFIX/bin/ollmem-mcp" install-hooks --client "$client" --owner "$owner" 2>&1); then
    printf '%s\n' "$out" | sed 's/^/    /'
    if ! grep -q '^OLLMEM_OWNER=' "$ENV_FILE"; then
      cp -- "$ENV_FILE" "$ENV_FILE.bak"
      {
        echo
        echo "# Owner identity of the agent hooks (added by update.sh on $(date -u +%Y-%m-%dT%H:%M:%SZ))"
        printf 'OLLMEM_OWNER=%q\n' "$owner"
      } >> "$ENV_FILE"
    fi
    return 0
  fi
  printf '%s\n' "$out" | sed 's/^/    /'
  warn "updating the $(hook_client_label "$client") hooks failed — run: $PREFIX/bin/ollmem-mcp install-hooks --client $client --owner $owner"
  return 1
}

if $BUILD_MCP && ! $NO_HOOKS; then
  HOOKS_OWNER=$(hooks_owner)
  OFFERED_NOTE=false
  for client in $HOOK_CLIENTS; do
    hook_client_wanted "$client" || continue
    label=$(hook_client_label "$client")
    if hook_client_installed "$client"; then
      [ -n "$HOOKS_OWNER" ] || HOOKS_OWNER=${OPT_HOOKS_OWNER:-$(id -un)}
      printf '\n'
      info "Refreshing the $label hooks"
      if run_install_hooks "$client" "$HOOKS_OWNER"; then
        add_hooks_state "$label: up to date (owner: $HOOKS_OWNER)"
      else
        add_hooks_state "$label: FAILED"
      fi
    elif grep -q '^# Persistence: in-memory' "$ENV_FILE"; then
      : # nothing survives between hook runs with in-memory persistence
    elif hook_client_present "$client"; then
      WANT_HOOKS=$OPT_HOOKS
      if ! $WANT_HOOKS && ! $NONINTERACTIVE; then
        if ! $OFFERED_NOTE; then
          printf '\n'
          note "OllMem can hook into your coding agents: a memory briefing at session start,"
          note "a guard that blocks repeating a recorded dead end, and memory extraction"
          note "when a session ends. Each agent's hook file is backed up first."
          OFFERED_NOTE=true
        fi
        confirm "Install OllMem's hooks for $label ($(hook_client_file "$client"))?" y && WANT_HOOKS=true
      fi
      if $WANT_HOOKS; then
        if [ -n "$OPT_HOOKS_OWNER" ]; then
          HOOKS_OWNER=$OPT_HOOKS_OWNER
        elif [ -z "$HOOKS_OWNER" ]; then
          ask HOOKS_OWNER "Owner identity the hooks recall and remember as" "$(id -un)"
        fi
        info "Installing the $label hooks"
        if run_install_hooks "$client" "$HOOKS_OWNER"; then
          add_hooks_state "$label: installed (owner: $HOOKS_OWNER)"
        else
          add_hooks_state "$label: FAILED"
        fi
      else
        add_hooks_state "$label: not installed — add with: ./update.sh --hooks --hooks-clients $client, or $PREFIX/bin/ollmem-mcp install-hooks --client $client --owner <owner>"
      fi
    fi
  done
fi

# ---------------------------------------------------------------------------
# AI tools — MCP registration and memory notes (see scripts/harness-setup.sh)
# ---------------------------------------------------------------------------

HARNESS_STATE=""
if $BUILD_MCP; then
  . "$REPO_ROOT/scripts/harness-setup.sh"
  NOTE_OWNER=${OPT_HOOKS_OWNER:-$(hooks_owner)}
  HARNESS_ADD_ALL=$OPT_REGISTER
  HARNESS_REFRESH=false
  HARNESS_NOTES=true
  $NO_NOTES && HARNESS_NOTES=false
  printf '\n'
  info "Checking your AI tools"
  harness_setup "$PREFIX/bin/ollmem-mcp" "${NOTE_OWNER:-$(id -un)}"
fi

# ---------------------------------------------------------------------------
# Restart a running API service so the update takes effect immediately
# ---------------------------------------------------------------------------

# A service counts only if it runs this installation's launcher: updating a
# second install (another --prefix) must not restart the first one's API.
service_runs_this_install() {
  local def=$1
  [ -f "$def" ] && grep -F -- "$PREFIX/bin/ollmem-api" "$def" >/dev/null 2>&1
}

API_RESTARTED=false
if $BUILD_API; then
  # Query the job directly: piping `launchctl list` into grep -q trips
  # pipefail via SIGPIPE when grep exits on the first match.
  if [ "$OS" = Darwin ] && launchctl list com.ollmem.api >/dev/null 2>&1 \
     && service_runs_this_install "$HOME/Library/LaunchAgents/com.ollmem.api.plist"; then
    if launchctl kickstart -k "gui/$(id -u)/com.ollmem.api" >/dev/null 2>&1; then
      API_RESTARTED=true
      note "restarted the launchd service com.ollmem.api"
    else
      warn "could not restart com.ollmem.api — restart it manually (launchctl kickstart -k gui/$(id -u)/com.ollmem.api)"
    fi
  elif command -v systemctl >/dev/null 2>&1 \
       && systemctl --user is-active ollmem-api >/dev/null 2>&1 \
       && service_runs_this_install "${XDG_CONFIG_HOME:-$HOME/.config}/systemd/user/ollmem-api.service"; then
    if systemctl --user restart ollmem-api >/dev/null 2>&1; then
      API_RESTARTED=true
      note "restarted the systemd user service ollmem-api"
    else
      warn "could not restart ollmem-api — run: systemctl --user restart ollmem-api"
    fi
  elif $HAVE_API && [ -n "$API_PORT" ] \
       && curl -fsS --max-time 2 "http://localhost:$API_PORT/health" >/dev/null 2>&1; then
    warn "an ollmem-api is running on port $API_PORT outside a service — restart it yourself to pick up the update"
  fi
fi

# Re-embed after the API restart, so nothing running keeps writing vectors
# from the old search model while this runs.
if $CHANGE_MODELS; then
  ENCRYPTED_STORE=$(models_env_value OLLMEM_MASTER_KEY_BASE64)
  if [ -n "$ENCRYPTED_STORE" ]; then
    models_offer_reembed
  fi
fi

# ---------------------------------------------------------------------------
# Smoke test — prove the updated build actually runs
# ---------------------------------------------------------------------------

SMOKE_API="skipped"; SMOKE_MCP="skipped"

smoke_test_api() {
  local log="$PREFIX/smoke-api.log" pid i
  # A restarted service already answers; otherwise boot the launcher briefly.
  if $API_RESTARTED; then
    for i in $(seq 1 30); do
      curl -fsS --max-time 2 "http://localhost:$API_PORT/health" >/dev/null 2>&1 && return 0
      sleep 1
    done
    return 1
  fi
  "$PREFIX/bin/ollmem-api" >"$log" 2>&1 &
  pid=$!
  for i in $(seq 1 30); do
    if curl -fsS --max-time 2 "http://localhost:$API_PORT/health" >/dev/null 2>&1; then
      kill "$pid" 2>/dev/null || true; wait "$pid" 2>/dev/null || true
      rm -f "$log"
      return 0
    fi
    kill -0 "$pid" 2>/dev/null || break
    sleep 1
  done
  kill "$pid" 2>/dev/null || true; wait "$pid" 2>/dev/null || true
  return 1
}

smoke_test_mcp() {
  local out="$PREFIX/smoke-mcp.log" req pid i
  req='{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2024-11-05","capabilities":{},"clientInfo":{"name":"ollmem-updater","version":"1.0"}}}'
  # Keep stdin open after the request: closing it immediately makes the server
  # shut its transport down before the initialize response is flushed.
  ( printf '%s\n' "$req"; sleep 15 ) | "$PREFIX/bin/ollmem-mcp" >"$out" 2>"$out.err" &
  pid=$!
  for i in $(seq 1 30); do
    grep -q '"jsonrpc"' "$out" 2>/dev/null && break
    kill -0 "$pid" 2>/dev/null || break
    sleep 1
  done
  kill "$pid" 2>/dev/null || true; wait "$pid" 2>/dev/null || true
  if grep -q '"jsonrpc"' "$out" 2>/dev/null; then
    rm -f "$out" "$out.err"
    return 0
  fi
  return 1
}

if confirm "Run a quick smoke test of the updated build?" y; then
  printf '\n'
  info "Running smoke tests"
  if $BUILD_API; then
    if smoke_test_api; then
      SMOKE_API="passed"; note "HTTP API answers on http://localhost:$API_PORT/health ✓"
    else
      SMOKE_API="FAILED"; warn "the HTTP API did not answer on /health — see $PREFIX/smoke-api.log"
    fi
  fi
  if $BUILD_MCP; then
    if smoke_test_mcp; then
      SMOKE_MCP="passed"; note "MCP server answers the initialize handshake ✓"
    else
      SMOKE_MCP="FAILED"; warn "the MCP server did not answer — see $PREFIX/smoke-mcp.log(.err)"
    fi
  fi
fi

# ---------------------------------------------------------------------------
# Summary
# ---------------------------------------------------------------------------

printf '\n%s\n\n' "${BOLD}${GREEN}OllMem is up to date.${RESET}"

echo "  Installation:  $PREFIX"
if [ "$OLD_REV" != "$NEW_REV" ]; then
  echo "  Source:        $OLD_REV → $NEW_REV"
else
  echo "  Source:        $NEW_REV"
fi
if $BUILD_API && $BUILD_MCP; then
  echo "  Smoke test:    API $SMOKE_API, MCP $SMOKE_MCP"
elif $BUILD_API; then
  echo "  Smoke test:    API $SMOKE_API"
else
  echo "  Smoke test:    MCP $SMOKE_MCP"
fi
if $CHANGE_MODELS; then
  models_summary
  note "               restart open agent sessions (Claude Code, Cursor, …): their"
  note "               ollmem-mcp servers keep the old models until they start again"
fi
if [ -n "$HARNESS_STATE" ]; then
  echo "  AI tools:"
  printf '%s' "$HARNESS_STATE"
fi
if [ -n "$HOOKS_STATE" ]; then
  echo "  Agent hooks:"
  printf '%s' "$HOOKS_STATE"
fi
printf '\n'

if $BUILD_API; then
  if $ADD_API; then
    echo "  New component:        HTTP API (added to this installation)"
  fi
  if $API_RESTARTED; then
    echo "  API service:          restarted — the update is live"
  else
    echo "  Start the HTTP API:   $PREFIX/bin/ollmem-api"
  fi
  echo "  Graph dashboard:      http://localhost:$API_PORT/graph"
  note "                      open it in a browser to explore your memory graph"
fi
