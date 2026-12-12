# shellcheck shell=bash
# OllMem harness setup, shared by install.sh and update.sh (sourced, not run).
#
# For each AI tool ("harness") on this machine it does two things:
#   1. registers the OllMem MCP server in the tool's own configuration;
#   2. writes a short memory note into the tool's user-wide instructions file,
#      which tells the agent which owner to remember as. The MCP server sends
#      the usage guide itself, so the note stays small.
#
# The caller provides: OS, NONINTERACTIVE, info, note, warn, confirm.

HARNESSES="claude-desktop claude-code cursor vscode copilot jetbrains gemini codex"

case "$OS" in
  Darwin)
    CLAUDE_DESKTOP_CFG="$HOME/Library/Application Support/Claude/claude_desktop_config.json"
    VSCODE_USER_DIR="$HOME/Library/Application Support/Code/User"
    ;;
  *)
    CLAUDE_DESKTOP_CFG="${XDG_CONFIG_HOME:-$HOME/.config}/Claude/claude_desktop_config.json"
    VSCODE_USER_DIR="${XDG_CONFIG_HOME:-$HOME/.config}/Code/User"
    ;;
esac
VSCODE_MCP_CFG="$VSCODE_USER_DIR/mcp.json"
CURSOR_MCP_CFG="$HOME/.cursor/mcp.json"
COPILOT_DIR="${COPILOT_HOME:-$HOME/.copilot}"
COPILOT_MCP_CFG="$COPILOT_DIR/mcp-config.json"
# GitHub Copilot in Rider, IntelliJ and the other JetBrains IDEs.
JETBRAINS_DIR="${XDG_CONFIG_HOME:-$HOME/.config}/github-copilot/intellij"
JETBRAINS_MCP_CFG="$JETBRAINS_DIR/mcp.json"
GEMINI_CFG="$HOME/.gemini/settings.json"
CODEX_CFG="${CODEX_HOME:-$HOME/.codex}/config.toml"

harness_label() {
  case $1 in
    claude-desktop) echo "Claude Desktop" ;;
    claude-code)    echo "Claude Code" ;;
    cursor)         echo "Cursor" ;;
    vscode)         echo "VS Code (GitHub Copilot)" ;;
    copilot)        echo "GitHub Copilot (CLI / desktop app)" ;;
    jetbrains)      echo "JetBrains / Rider (GitHub Copilot)" ;;
    gemini)         echo "Gemini CLI" ;;
    codex)          echo "Codex" ;;
  esac
}

harness_present() {
  case $1 in
    claude-desktop) [ -d "$(dirname -- "$CLAUDE_DESKTOP_CFG")" ] ;;
    claude-code)    command -v claude >/dev/null 2>&1 ;;
    cursor)         [ -d "$HOME/.cursor" ] ;;
    vscode)         [ -d "$VSCODE_USER_DIR" ] ;;
    copilot)        [ -d "$COPILOT_DIR" ] || command -v copilot >/dev/null 2>&1 ;;
    jetbrains)      [ -d "$JETBRAINS_DIR" ] ;;
    gemini)         [ -d "$HOME/.gemini" ] || command -v gemini >/dev/null 2>&1 ;;
    codex)          [ -d "$(dirname -- "$CODEX_CFG")" ] || command -v codex >/dev/null 2>&1 ;;
    *)              return 1 ;;
  esac
}

# The JSON file a harness lists its MCP servers in (none for the two that
# aren't configured through JSON).
harness_config() {
  case $1 in
    claude-desktop) echo "$CLAUDE_DESKTOP_CFG" ;;
    cursor)         echo "$CURSOR_MCP_CFG" ;;
    vscode)         echo "$VSCODE_MCP_CFG" ;;
    copilot)        echo "$COPILOT_MCP_CFG" ;;
    jetbrains)      echo "$JETBRAINS_MCP_CFG" ;;
    gemini)         echo "$GEMINI_CFG" ;;
  esac
}

harness_add_filter() {
  case $1 in
    vscode|jetbrains) echo '.servers.ollmem = {"type":"stdio","command":$cmd,"args":[]}' ;;
    copilot) echo '.mcpServers.ollmem = {"type":"local","command":$cmd,"args":[],"tools":["*"]}' ;;
    *)       echo '.mcpServers.ollmem = {"command":$cmd,"args":[]}' ;;
  esac
}

harness_key() {
  case $1 in
    vscode|jetbrains) echo '.servers' ;;
    *)                echo '.mcpServers' ;;
  esac
}

# harness_manual_hint NAME CMD — what to do by hand for a harness not set up.
harness_manual_hint() {
  case $1 in
    claude-code) echo "claude mcp add -s user ollmem $2" ;;
    codex)       echo "add [mcp_servers.ollmem] with command = \"$2\" to $CODEX_CFG" ;;
    *)           echo "add an 'ollmem' server running $2 under \"$(harness_key "$1" | tr -d .)\" in $(harness_config "$1")" ;;
  esac
}

# ---------------------------------------------------------------------------
# Config file editing
# ---------------------------------------------------------------------------

# Codex keeps its MCP servers in TOML ([mcp_servers.NAME] tables), which jq
# can't edit. codex_add CMD appends the table unless one is there already;
# codex_remove deletes it (and its sub-tables such as [mcp_servers.ollmem.env]).
# Both keep a .bak of the previous file.
codex_add() {
  local cmd=$1 escaped
  if [ -f "$CODEX_CFG" ] && grep -q '^\[mcp_servers\.ollmem\]' "$CODEX_CFG"; then
    return 0
  fi
  mkdir -p "$(dirname -- "$CODEX_CFG")"
  [ -f "$CODEX_CFG" ] && cp -- "$CODEX_CFG" "$CODEX_CFG.bak"
  escaped=$(printf '%s' "$cmd" | sed 's/\\/\\\\/g; s/"/\\"/g')
  {
    [ -s "$CODEX_CFG" ] && printf '\n'
    printf '[mcp_servers.ollmem]\ncommand = "%s"\nargs = []\n' "$escaped"
  } >> "$CODEX_CFG"
}

codex_remove() {
  local tmp
  [ -f "$CODEX_CFG" ] && grep -q '^\[mcp_servers\.ollmem[].]' "$CODEX_CFG" || return 0
  tmp=$(mktemp)
  awk '
    /^\[/ { skip = ($0 ~ /^\[mcp_servers\.ollmem[].]/) }
    !skip { print }
  ' "$CODEX_CFG" > "$tmp" && cp -- "$CODEX_CFG" "$CODEX_CFG.bak" && mv -- "$tmp" "$CODEX_CFG"
}

# edit_json FILE FILTER [CMD] — apply a jq filter to FILE (creating it when it
# doesn't exist), keeping a .bak of the previous version. Returns non-zero if
# the file exists but isn't valid JSON.
edit_json() {
  local file=$1 filter=$2 cmd=${3-} tmp
  command -v jq >/dev/null 2>&1 || return 1
  tmp=$(mktemp)
  if [ -s "$file" ]; then
    if jq --arg cmd "$cmd" "$filter" "$file" > "$tmp" 2>/dev/null; then
      cp -- "$file" "$file.bak"
      mv -- "$tmp" "$file"
    else
      rm -f "$tmp"
      return 1
    fi
  else
    mkdir -p "$(dirname -- "$file")"
    jq -n --arg cmd "$cmd" "$filter" > "$tmp" && mv -- "$tmp" "$file"
  fi
}

# ---------------------------------------------------------------------------
# MCP registration
# ---------------------------------------------------------------------------

harness_registered() {
  local file
  case $1 in
    claude-code) claude mcp get ollmem >/dev/null 2>&1 ;;
    codex)       [ -f "$CODEX_CFG" ] && grep -q '^\[mcp_servers\.ollmem\]' "$CODEX_CFG" ;;
    *)
      file=$(harness_config "$1")
      [ -f "$file" ] && command -v jq >/dev/null 2>&1 \
        && jq -e "$(harness_key "$1").ollmem != null" "$file" >/dev/null 2>&1
      ;;
  esac
}

# harness_register NAME CMD
harness_register() {
  local current
  case $1 in
    claude-code)
      # 'claude mcp add' refuses a name that exists, so look first.
      current=$(claude mcp get ollmem 2>/dev/null | sed -n 's/^ *Command: //p')
      [ "$current" = "$2" ] && return 0
      [ -z "$current" ] || claude mcp remove -s user ollmem >/dev/null 2>&1 || true
      claude mcp add -s user ollmem "$2" >/dev/null 2>&1
      ;;
    codex) codex_add "$2" ;;
    *)     edit_json "$(harness_config "$1")" "$(harness_add_filter "$1")" "$2" ;;
  esac
}

harness_unregister() {
  case $1 in
    claude-code)
      command -v claude >/dev/null 2>&1 || return 0
      claude mcp remove -s user ollmem >/dev/null 2>&1 || true
      ;;
    codex) codex_remove ;;
    *)
      harness_registered "$1" || return 0
      edit_json "$(harness_config "$1")" "del($(harness_key "$1").ollmem)"
      ;;
  esac
}

# ---------------------------------------------------------------------------
# The memory note
# ---------------------------------------------------------------------------

# The user-wide instructions file of a harness. Claude Desktop and Cursor keep
# theirs in the app's settings, so they have none.
harness_note_file() {
  case $1 in
    claude-code) echo "$HOME/.claude/CLAUDE.md" ;;
    codex)       echo "$(dirname -- "$CODEX_CFG")/AGENTS.md" ;;
    gemini)      echo "$HOME/.gemini/GEMINI.md" ;;
    copilot)     echo "$COPILOT_DIR/copilot-instructions.md" ;;
    jetbrains)   echo "$JETBRAINS_DIR/global-copilot-instructions.md" ;;
    vscode)      echo "$VSCODE_USER_DIR/prompts/ollmem.instructions.md" ;;
  esac
}

# The agent scope id, matching the one that agent's hooks write under.
harness_agent() {
  case $1 in
    claude-code) echo "claude-code" ;;
    codex)       echo "codex" ;;
    gemini)      echo "gemini-cli" ;;
    copilot)     echo "copilot-cli" ;;
    jetbrains)   echo "copilot-jetbrains" ;;
    vscode)      echo "vscode" ;;
  esac
}

harness_note_body() { # OWNER AGENT
  cat <<EOF
<!-- ollmem:begin (written by OllMem's install and update scripts; edits inside are overwritten) -->
## Memory (OllMem)

You have persistent memory through the \`ollmem_*\` MCP tools.

- Pass \`owner: "$1"\` on every call. Use scope \`user\` with scopeId \`$1\` for facts about the
  person, and scope \`agent\` with scopeId \`$2\` for lessons about how to work.
- Before substantive work, call \`ollmem_recall\` with a description of the task, and pass
  \`project\` (the repository name) when you are in one.
- Save a durable fact with \`ollmem_remember\` as soon as you learn it, and an approach you gave
  up on with \`ollmem_log_abandoned\`.
- If you have a memory of your own, keep using it: OllMem complements it.
<!-- ollmem:end -->
EOF
}

# managed: holds our block · own: mentions the tools in the person's words, or
# has a damaged block — either way, not ours to edit · absent: neither.
harness_note_state() { # FILE
  [ -f "$1" ] || { echo absent; return; }
  if grep -q '^<!-- ollmem:begin' "$1" && grep -q '^<!-- ollmem:end -->' "$1"; then
    echo managed
  elif grep -qE 'ollmem[_:]' "$1"; then
    echo own
  else
    echo absent
  fi
}

# FILE without our block and without trailing blank lines.
harness_note_rest() {
  [ -f "$1" ] || return 0
  awk '/^<!-- ollmem:begin/ { skip = 1 }
       !skip { line[++n] = $0 }
       /^<!-- ollmem:end -->/ { skip = 0 }
       END { while (n > 0 && line[n] ~ /^[[:space:]]*$/) n--; for (i = 1; i <= n; i++) print line[i] }' "$1"
}

# harness_note_write NAME OWNER — add or refresh the block, keeping the rest of
# the file (and a .bak of it when something changes).
harness_note_write() {
  local file rest tmp
  file=$(harness_note_file "$1")
  rest=$(harness_note_rest "$file")
  if [ -z "$rest" ] && [ "$1" = vscode ]; then
    rest=$'---\napplyTo: \'**\'\n---'
  fi
  tmp=$(mktemp)
  {
    [ -z "$rest" ] || printf '%s\n\n' "$rest"
    harness_note_body "$2" "$(harness_agent "$1")"
  } > "$tmp"
  if ! cmp -s "$tmp" "$file"; then
    mkdir -p "$(dirname -- "$file")"
    [ -s "$file" ] && cp -- "$file" "$file.bak"
    # Written through, so a symlinked instructions file stays a symlink.
    cat "$tmp" > "$file"
  fi
  rm -f "$tmp"
}

harness_note_remove() { # NAME
  local file rest
  file=$(harness_note_file "$1")
  [ -n "$file" ] && [ "$(harness_note_state "$file")" = managed ] || return 0
  rest=$(harness_note_rest "$file")
  cp -- "$file" "$file.bak"
  if [ "$1" = vscode ] && [ "$rest" = $'---\napplyTo: \'**\'\n---' ]; then
    rm -f "$file" "$file.bak"
  elif [ -n "$rest" ]; then
    printf '%s\n' "$rest" > "$file"
  else
    : > "$file"
  fi
}

# ---------------------------------------------------------------------------
# Setting everything up
# ---------------------------------------------------------------------------

HARNESS_STATE=""; HARNESS_HINTS=""

# Yes without asking when the caller said so, never silently otherwise.
harness_wants() { # PROMPT
  $HARNESS_ADD_ALL && return 0
  $NONINTERACTIVE && return 1
  confirm "$1" y
}

# harness_setup CMD OWNER — set up every harness found here. The caller sets:
#   HARNESS_ADD_ALL  true: add whatever is missing without asking
#   HARNESS_REFRESH  true: rewrite an existing registration with CMD
#   HARNESS_NOTES    false: leave instruction files alone
# It fills HARNESS_STATE (what happened) and HARNESS_HINTS (tools not found).
harness_setup() {
  local cmd=$1 owner=$2 h label status file
  HARNESS_STATE=""; HARNESS_HINTS=""
  for h in $HARNESSES; do
    label=$(harness_label "$h")
    if ! harness_present "$h"; then
      HARNESS_HINTS="${HARNESS_HINTS}  - $label: $(harness_manual_hint "$h" "$cmd")"$'\n'
      continue
    fi

    if harness_registered "$h" && ! $HARNESS_REFRESH; then
      status="already registered"
    elif harness_wants "Register OllMem with $label?"; then
      if harness_register "$h" "$cmd"; then
        status="registered"
      else
        warn "could not register with $label"
        HARNESS_STATE="${HARNESS_STATE}    - $label: FAILED — $(harness_manual_hint "$h" "$cmd")"$'\n'
        continue
      fi
    elif harness_registered "$h"; then
      status="registration left as it is"
    else
      HARNESS_STATE="${HARNESS_STATE}    - $label: not registered"$'\n'
      continue
    fi

    file=$(harness_note_file "$h")
    if ! $HARNESS_NOTES; then
      :
    elif [ -z "$file" ]; then
      status="$status; no instructions file to write"
    elif [ "$(harness_note_state "$file")" = own ]; then
      status="$status; your own OllMem instructions kept"
    elif [ "$(harness_note_state "$file")" = managed ] \
         || harness_wants "Add a short OllMem memory note (owner '$owner') to $file?"; then
      if harness_note_write "$h" "$owner"; then
        status="$status; memory note in $file"
      else
        warn "could not write $file"
      fi
    else
      status="$status; no memory note"
    fi
    HARNESS_STATE="${HARNESS_STATE}    - $label: $status"$'\n'
  done
}
