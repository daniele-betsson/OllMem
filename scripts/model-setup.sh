# shellcheck shell=bash
# OllMem model setup, shared by install.sh and update.sh (sourced, not run).
#
# OllMem uses models for two jobs, and each can run on its own backend:
#
#   meaning search (embeddings)   ollama  — a local Ollama server
#                                 onnx    — in-process, ONNX Runtime (nomic-embed-text v1.5)
#                                 simple  — built-in keyword matching, no model
#   fact extraction (chat)        ollama  — a local Ollama server
#                                 llamacpp — in-process, llama.cpp (any GGUF model)
#                                 none    — built-in rules, no model
#
# The in-process backends need no server and no extra program, for machines
# where Ollama can't run (a managed laptop whose security software blocks it).
#
# The caller provides: NONINTERACTIVE, TTY, BOLD, DIM, RESET, info, note, warn,
# die, ask, confirm, expand_tilde, PREFIX, ENV_FILE, DOTNET, REPO_ROOT, and
# these flag variables (empty = not given):
#   OPT_MATCHING        ollama|llm|local|in-process|simple|custom  (a preset)
#   OPT_EMBEDDINGS      ollama|onnx|simple
#   OPT_CHAT            ollama|llamacpp|none
#   OPT_OLLAMA_ENDPOINT OPT_EMBED_MODEL OPT_CHAT_MODEL   (Ollama)
#   OPT_ONNX_VARIANT    int8|fp32
#   OPT_LLAMACPP_MODEL  ollama:<name>[:<tag>] | a .gguf path | download
#
# It sets: EMBED_BACKEND, CHAT_BACKEND, USE_OLLAMA, OLLAMA_ENDPOINT,
# EMBED_MODEL, CHAT_MODEL, ONNX_VARIANT, ONNX_DIR, LLAMACPP_MODEL,
# LLAMACPP_DOWNLOAD, and PREV_EMBED_BACKEND (what ollmem.env had before).

# ---------------------------------------------------------------------------
# Helpers
# ---------------------------------------------------------------------------

# models_menu VAR DEFAULT "title" "opt1" "opt2" ... → VAR = chosen number (1-based)
models_menu() {
  local var=$1 default=$2 title=$3; shift 3
  local i=1 answer
  printf '\n%s\n' "${BOLD}${title}${RESET}"
  for opt in "$@"; do
    printf '  %d) %s\n' "$i" "$opt"
    i=$((i + 1))
  done
  while true; do
    printf '%s' "${BOLD}Choose [1-$#]${RESET} [${default}]: "
    IFS= read -r answer < "$TTY" || answer=""
    answer=${answer:-$default}
    if [[ "$answer" =~ ^[0-9]+$ ]] && [ "$answer" -ge 1 ] && [ "$answer" -le $# ]; then
      printf -v "$var" '%s' "$answer"
      return
    fi
    warn "please enter a number between 1 and $#"
  done
}

# Ollama keeps its downloads in ~/.ollama/models (or $OLLAMA_MODELS); a model
# pulled there can run in-process without the Ollama server.
models_ollama_root() { printf '%s' "${OLLAMA_MODELS:-$HOME/.ollama/models}"; }

# models_ollama_has NAME[:TAG] → 0 when Ollama has that model on disk
models_ollama_has() {
  local spec=$1 name tag repo
  name=${spec%%:*}; tag=latest
  [ "$spec" != "$name" ] && tag=${spec#*:}
  case "$name" in */*) repo=$name ;; *) repo="library/$name" ;; esac
  [ -f "$(models_ollama_root)/manifests/registry.ollama.ai/$repo/$tag" ]
}

models_ollama_reachable() { curl -fsS --max-time 3 "$1/api/tags" >/dev/null 2>&1; }

# models_env_value NAME → a variable's value as ollmem.env sets it (empty if unset)
models_env_value() {
  [ -f "$ENV_FILE" ] || return 0
  (set +eu; . "$ENV_FILE" >/dev/null 2>&1; eval "printf '%s' \"\${$1:-}\"")
}

# What an existing ollmem.env runs, so a re-run can keep it or see a switch.
models_detect_current() {
  PREV_EMBED_BACKEND=""; PREV_CHAT_BACKEND=""
  [ -f "$ENV_FILE" ] || return 0
  local ollama onnx llama
  ollama=$(models_env_value OLLMEM_OLLAMA)
  onnx=$(models_env_value OLLMEM_ONNX_MODEL_DIR)
  llama=$(models_env_value OLLMEM_LLAMACPP_MODEL)
  if [ -n "$onnx" ]; then PREV_EMBED_BACKEND=onnx
  elif [ "$ollama" != off ]; then PREV_EMBED_BACKEND=ollama
  else PREV_EMBED_BACKEND=simple; fi
  if [ -n "$llama" ]; then PREV_CHAT_BACKEND=llamacpp
  elif [ "$ollama" != off ]; then PREV_CHAT_BACKEND=ollama
  else PREV_CHAT_BACKEND=none; fi
}

models_label() { # backend → words for summaries
  case "$1" in
    ollama)   printf 'Ollama' ;;
    onnx)     printf 'in-process ONNX (nomic-embed-text v1.5)' ;;
    simple)   printf 'simple keyword matching' ;;
    llamacpp) printf 'in-process llama.cpp' ;;
    none)     printf 'built-in rules' ;;
  esac
}

# ---------------------------------------------------------------------------
# The questions
# ---------------------------------------------------------------------------

models_choose() {
  models_detect_current

  OLLAMA_ENDPOINT=${OPT_OLLAMA_ENDPOINT:-$(models_env_value OLLMEM_OLLAMA_ENDPOINT)}
  OLLAMA_ENDPOINT=${OLLAMA_ENDPOINT:-http://localhost:11434}
  EMBED_MODEL=${OPT_EMBED_MODEL:-$(models_env_value OLLMEM_OLLAMA_EMBED_MODEL)}
  EMBED_MODEL=${EMBED_MODEL:-nomic-embed-text}
  CHAT_MODEL=${OPT_CHAT_MODEL:-$(models_env_value OLLMEM_OLLAMA_CHAT_MODEL)}
  CHAT_MODEL=${CHAT_MODEL:-llama3.2}
  ONNX_VARIANT=${OPT_ONNX_VARIANT:-int8}
  case "$ONNX_VARIANT" in int8|fp32) ;; *) die "--onnx-variant must be int8 or fp32" ;; esac
  ONNX_DIR=$(models_env_value OLLMEM_ONNX_MODEL_DIR)
  ONNX_DIR=${ONNX_DIR:-$PREFIX/models/nomic-embed-text-v1.5}
  LLAMACPP_MODEL=${OPT_LLAMACPP_MODEL:-$(models_env_value OLLMEM_LLAMACPP_MODEL)}
  LLAMACPP_DOWNLOAD=false

  EMBED_BACKEND=${OPT_EMBEDDINGS:-}; CHAT_BACKEND=${OPT_CHAT:-}
  local preset=${OPT_MATCHING:-}
  [ -z "$preset" ] && { [ -n "$EMBED_BACKEND" ] || [ -n "$CHAT_BACKEND" ]; } && preset=custom

  if [ -z "$preset" ]; then
    # Recommend what will work here: Ollama when its server answers, else
    # the in-process models.
    local default=2 ollama_hint="not reachable at $OLLAMA_ENDPOINT right now"
    if models_ollama_reachable "$OLLAMA_ENDPOINT"; then default=1; ollama_hint="reachable"; fi
    local current=""
    [ -n "$PREV_EMBED_BACKEND" ] && current=" (now: search $(models_label "$PREV_EMBED_BACKEND"), extraction $(models_label "$PREV_CHAT_BACKEND"))"
    local choice
    models_menu choice "$default" "How should OllMem understand memories?$current" \
      "Ollama      — a local Ollama server runs both models ($ollama_hint)" \
      "In-process  — models run inside OllMem itself, no server needed (for machines where Ollama can't run)" \
      "Custom      — pick the search model and the extraction model separately" \
      "Simple      — built-in keyword matching and rules, no models at all"
    case "$choice" in 1) preset=ollama ;; 2) preset=local ;; 3) preset=custom ;; 4) preset=simple ;; esac
  fi

  case "$preset" in
    llm|ollama)       EMBED_BACKEND=ollama; CHAT_BACKEND=ollama ;;
    local|in-process) EMBED_BACKEND=onnx;   CHAT_BACKEND=llamacpp ;;
    simple)           EMBED_BACKEND=simple; CHAT_BACKEND=none ;;
    custom)           ;;
    *) die "--matching must be ollama (or llm), local, simple or custom" ;;
  esac

  if [ -z "$EMBED_BACKEND" ]; then
    $NONINTERACTIVE && die "--matching custom needs --embeddings ollama|onnx|simple"
    local e
    models_menu e 1 "Meaning search (embeddings) — finds 'lives in Berlin' for 'where is home?':" \
      "In-process ONNX — nomic-embed-text v1.5 inside OllMem (137 MB download, no server)" \
      "Ollama          — $EMBED_MODEL on the Ollama server" \
      "Simple          — keyword matching only"
    case "$e" in 1) EMBED_BACKEND=onnx ;; 2) EMBED_BACKEND=ollama ;; 3) EMBED_BACKEND=simple ;; esac
  fi
  if [ -z "$CHAT_BACKEND" ]; then
    $NONINTERACTIVE && die "--matching custom needs --chat ollama|llamacpp|none"
    local c
    models_menu c 1 "Fact extraction (chat model) — reads conversations for facts, spots contradictions:" \
      "In-process llama.cpp — a GGUF model inside OllMem (Metal on Apple Silicon), no server" \
      "Ollama               — $CHAT_MODEL on the Ollama server" \
      "Rules                — built-in rule-based extraction only"
    case "$c" in 1) CHAT_BACKEND=llamacpp ;; 2) CHAT_BACKEND=ollama ;; 3) CHAT_BACKEND=none ;; esac
  fi

  case "$EMBED_BACKEND" in ollama|onnx|simple) ;; *) die "--embeddings must be ollama, onnx or simple" ;; esac
  case "$CHAT_BACKEND" in ollama|llamacpp|none) ;; *) die "--chat must be ollama, llamacpp or none" ;; esac

  USE_OLLAMA=false
  if [ "$EMBED_BACKEND" = ollama ] || [ "$CHAT_BACKEND" = ollama ]; then
    USE_OLLAMA=true
    [ -n "$OPT_OLLAMA_ENDPOINT" ] || ask OLLAMA_ENDPOINT "Ollama endpoint" "$OLLAMA_ENDPOINT"
    if [ "$EMBED_BACKEND" = ollama ] && [ -z "$OPT_EMBED_MODEL" ]; then
      ask EMBED_MODEL "Ollama embedding model (meaning-fingerprints, ~270 MB)" "$EMBED_MODEL"
    fi
    if [ "$CHAT_BACKEND" = ollama ] && [ -z "$OPT_CHAT_MODEL" ]; then
      ask CHAT_MODEL "Ollama chat model (fact extraction, ~2 GB)" "$CHAT_MODEL"
    fi
  fi

  [ "$CHAT_BACKEND" = llamacpp ] && models_choose_llamacpp
  return 0
}

# Which GGUF the in-process chat model runs.
models_choose_llamacpp() {
  local reuse="ollama:$CHAT_MODEL" have_ollama_model=false
  models_ollama_has "$CHAT_MODEL" && have_ollama_model=true

  if [ -n "$LLAMACPP_MODEL" ] && [ -z "$OPT_LLAMACPP_MODEL" ] && ! $NONINTERACTIVE; then
    confirm "Keep the in-process chat model $LLAMACPP_MODEL?" y && return 0
    LLAMACPP_MODEL=""
  fi

  if [ -z "$LLAMACPP_MODEL" ]; then
    if $NONINTERACTIVE; then
      if $have_ollama_model; then LLAMACPP_MODEL=$reuse; else LLAMACPP_MODEL=download; fi
    else
      local options=() default=1 m
      if $have_ollama_model; then
        options+=("$reuse — reuse the model Ollama already downloaded (no download, no Ollama server needed)")
      fi
      options+=("Download Llama 3.2 3B Instruct (GGUF, 2.0 GB) into $PREFIX/models/chat")
      options+=("A GGUF file you already have")
      models_menu m "$default" "Which model should run in-process for fact extraction?" "${options[@]}"
      $have_ollama_model || m=$((m + 1))
      case "$m" in
        1) LLAMACPP_MODEL=$reuse ;;
        2) LLAMACPP_MODEL=download ;;
        3) ask LLAMACPP_MODEL "Path to the .gguf file (or ollama:<name>[:<tag>])" ""
           [ -n "$LLAMACPP_MODEL" ] || die "no model given" ;;
      esac
    fi
  fi

  case "$LLAMACPP_MODEL" in
    download)
      LLAMACPP_DOWNLOAD=true
      LLAMACPP_MODEL="$PREFIX/models/chat/Llama-3.2-3B-Instruct-Q4_K_M.gguf"
      ;;
    ollama:*)
      models_ollama_has "${LLAMACPP_MODEL#ollama:}" \
        || warn "Ollama has no '${LLAMACPP_MODEL#ollama:}' on disk; chat falls back to $( $USE_OLLAMA && printf 'Ollama' || printf 'rules') until it does"
      ;;
    *)
      expand_tilde LLAMACPP_MODEL
      [ -f "$LLAMACPP_MODEL" ] || warn "$LLAMACPP_MODEL does not exist yet; chat uses the fallback until it does"
      ;;
  esac
}

# ---------------------------------------------------------------------------
# After the build: download what the in-process backends need
# ---------------------------------------------------------------------------

# The `ollmem-mcp` build that runs `models pull` and `reembed`. An API-only
# install gets a private copy under app/tools, used for nothing else.
models_tool_dll() {
  if [ -f "$PREFIX/app/mcp/OllMem.Mcp.dll" ]; then
    printf '%s' "$PREFIX/app/mcp/OllMem.Mcp.dll"
    return
  fi
  if [ ! -f "$PREFIX/app/tools/OllMem.Mcp.dll" ]; then
    "$DOTNET" publish "$REPO_ROOT/src/OllMem.Mcp" -c Release -o "$PREFIX/app/tools" --nologo -v quiet >&2
  fi
  printf '%s' "$PREFIX/app/tools/OllMem.Mcp.dll"
}

models_fetch() {
  local tool
  if [ "$EMBED_BACKEND" = onnx ]; then
    info "Fetching the in-process embedding model (nomic-embed-text v1.5, $ONNX_VARIANT)"
    tool=$(models_tool_dll)
    "$DOTNET" "$tool" models pull embeddings --variant "$ONNX_VARIANT" --dir "$ONNX_DIR" | sed -n '/^  [^ ]*: /p' \
      || warn "could not download the embedding model; run: ollmem-mcp models pull --dir '$ONNX_DIR'"
  fi
  if $LLAMACPP_DOWNLOAD; then
    info "Fetching the in-process chat model (Llama 3.2 3B Instruct, 2.0 GB)"
    tool=$(models_tool_dll)
    "$DOTNET" "$tool" models pull chat --dir "$(dirname "$LLAMACPP_MODEL")" | sed -n '/^  [^ ]*: /p' \
      || warn "could not download the chat model; run: ollmem-mcp models pull chat"
  fi
}

# ---------------------------------------------------------------------------
# Configuration
# ---------------------------------------------------------------------------

# The model block of ollmem.env. Ollama is pinned explicitly (on/off), so a
# temporarily-stopped Ollama can't silently switch a persistent database to
# another embedding space.
models_env_block() {
  echo "# Models: search $(models_label "$EMBED_BACKEND"), extraction $(models_label "$CHAT_BACKEND")"
  if $USE_OLLAMA; then
    echo "OLLMEM_OLLAMA='on'"
    echo "OllMem__Ollama__Enabled='true'"
    echo "OLLMEM_OLLAMA_ENDPOINT='$OLLAMA_ENDPOINT'"
    echo "OllMem__Ollama__Endpoint='$OLLAMA_ENDPOINT'"
    echo "OLLMEM_OLLAMA_EMBED_MODEL='$EMBED_MODEL'"
    echo "OllMem__Ollama__EmbeddingModel='$EMBED_MODEL'"
    echo "OLLMEM_OLLAMA_CHAT_MODEL='$CHAT_MODEL'"
    echo "OllMem__Ollama__ChatModel='$CHAT_MODEL'"
  else
    echo "OLLMEM_OLLAMA='off'"
    echo "OllMem__Ollama__Enabled='false'"
  fi
  if [ "$EMBED_BACKEND" = onnx ]; then
    echo "OLLMEM_ONNX_MODEL_DIR='$ONNX_DIR'"
    echo "OllMem__Onnx__ModelDirectory='$ONNX_DIR'"
  fi
  if [ "$CHAT_BACKEND" = llamacpp ]; then
    echo "OLLMEM_LLAMACPP_MODEL='$LLAMACPP_MODEL'"
    echo "OllMem__LlamaCpp__Model='$LLAMACPP_MODEL'"
  fi
}

# Every line a model block may have written, in this or an older format.
models_env_pattern='^(# Matching:|# Models:|# Embeddings: in-process|OLLMEM_OLLAMA(_[A-Z_]*)?=|OllMem__Ollama__|OLLMEM_ONNX_[A-Z_]*=|OllMem__Onnx__|OLLMEM_LLAMACPP_[A-Z_]*=|OllMem__LlamaCpp__)'

# models_rewrite_env → replace the model block of an existing ollmem.env in
# place, keeping every other line (backed up to ollmem.env.bak first).
models_rewrite_env() {
  cp -- "$ENV_FILE" "$ENV_FILE.bak"
  local tmp="$ENV_FILE.tmp"
  {
    # Everything but the model lines, with blank runs squeezed and none left
    # trailing, then one blank line and the new block.
    grep -Ev "$models_env_pattern" "$ENV_FILE" | cat -s \
      | awk '{ line[NR] = $0 } END { n = NR; while (n > 0 && line[n] == "") n--; for (i = 1; i <= n; i++) print line[i] }'
    printf '\n'
    models_env_block
  } > "$tmp"
  chmod 600 "$tmp"
  mv -- "$tmp" "$ENV_FILE"
}

# ---------------------------------------------------------------------------
# A switch of embedding model: the stored vectors have to follow
# ---------------------------------------------------------------------------

# models_offer_reembed → when the embedding backend changed and memories are
# stored, embed them again with the new model (OPT_NO_REEMBED skips it).
models_offer_reembed() {
  [ -n "$PREV_EMBED_BACKEND" ] || return 0
  [ "$PREV_EMBED_BACKEND" != "$EMBED_BACKEND" ] || return 0
  [ "$EMBED_BACKEND" != simple ] || [ "$PREV_EMBED_BACKEND" != simple ] || return 0

  printf '\n'
  note "Meaning search moved from $(models_label "$PREV_EMBED_BACKEND") to $(models_label "$EMBED_BACKEND")."
  note "Stored memories keep the old model's vectors until they are embedded again;"
  note "until then recall skips them for meaning search."
  if ${OPT_NO_REEMBED:-false}; then
    note "skipped (--no-reembed) — run later: ollmem-mcp reembed --all"
    return 0
  fi
  if ! confirm "Embed the stored memories again now (ollmem-mcp reembed --all)?" y; then
    note "run later: ollmem-mcp reembed --all"
    return 0
  fi

  local tool
  tool=$(models_tool_dll)
  # --all: two models can share a vector size (Ollama's and the in-process
  # nomic-embed-text both have 768) and still not be comparable.
  (set -a; . "$ENV_FILE"; set +a; "$DOTNET" "$tool" reembed --all) \
    || warn "re-embedding failed; run it again with: ollmem-mcp reembed --all"
}

models_summary() {
  local search extraction
  search=$(models_label "$EMBED_BACKEND")
  [ "$EMBED_BACKEND" = ollama ] && search="$search ($OLLAMA_ENDPOINT — $EMBED_MODEL)"
  extraction=$(models_label "$CHAT_BACKEND")
  [ "$CHAT_BACKEND" = ollama ] && extraction="$extraction ($OLLAMA_ENDPOINT — $CHAT_MODEL)"
  [ "$CHAT_BACKEND" = llamacpp ] && extraction="$extraction ($LLAMACPP_MODEL)"
  echo "  Search:        $search"
  echo "  Extraction:    $extraction"
}
