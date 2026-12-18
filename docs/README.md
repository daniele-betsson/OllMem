# OllMem documentation

Welcome! The docs are split into two parts, depending on who you are:

## 🙋 I want to *use* OllMem

Simple guides — no prior knowledge needed:

1. [What is OllMem?](user-guide/what-is-ollmem.md) — what it does, explained simply
2. [Getting started](user-guide/getting-started.md) — install it and store your first memory in 5 minutes
3. [Using OllMem](user-guide/usage.md) — everything you can do: remember, extract, recall, explore
4. [Configuration](user-guide/configuration.md) — every setting, what it does, and when to change it

## 🛠️ I want to *build on* or *extend* OllMem

Technical guides for developers:

1. [Architecture](developer-guide/architecture.md) — how the pieces fit together, project layout, namespace affinity + owner links, PRD traceability
2. [Extending the model backend](developer-guide/extending-models.md) — plug in different LLMs and embedding models (Ollama models, cloud APIs, your own)
3. [Extending storage](developer-guide/extending-storage.md) — plug in different databases, blob networks (Walrus/IPFS) and audit ledgers
4. [Remote access](developer-guide/remote-access.md) — `/mcp` over HTTP, its access keys and OAuth 2.1 server, and the admin API
5. [The bench](../bench/README.md) — measure recall, dead-end matching and the hooks against a real server

## Quick links

| I want to… | Read this |
|------------|-----------|
| Run the HTTP API | [Getting started](user-guide/getting-started.md) |
| Add or remove the HTTP API after installing | [Getting started → HTTP API](user-guide/getting-started.md#adding-or-removing-the-http-api) |
| Give Claude Desktop (or any MCP client) a memory | [Using OllMem → MCP server](user-guide/usage.md#give-your-ai-assistant-a-memory-mcp) |
| Keep memories after a restart | [Configuration → Persistence](user-guide/configuration.md#keeping-memories-forever-persistence) |
| Share one memory across all my machines | [Configuration → Git storage](user-guide/configuration.md#git-storage--one-memory-on-all-your-machines) |
| Use different owner ids on different machines | [Using OllMem → One person, several machines](user-guide/usage.md#one-person-several-machines) |
| See which owners are linked | [Using OllMem → Linked identities](user-guide/usage.md#linked-identities) |
| Use a different Ollama model | [Configuration → Models](user-guide/configuration.md#the-brain-model-settings) |
| Use OpenAI/Anthropic/other cloud models | [Extending models](developer-guide/extending-models.md) |
| Use my memory from claude.ai or another machine | [Using OllMem → Remote MCP](user-guide/usage.md#use-it-from-anywhere-remote-mcp) |
| Browse, confirm or clean up memories | [Using OllMem → Admin panel](user-guide/usage.md#the-admin-panel-admin) |
| Back up, restore or move to another backend | [Using OllMem → Backups](user-guide/usage.md#backups-and-moving-between-machines-export-import-migrate) |
| Store a README or design doc | [Using OllMem → Documents](user-guide/usage.md#documents-v1documents) |
| Find out why a memory keeps coming up | [Using OllMem → Why](user-guide/usage.md#why-was-this-mentioned-v1memoriesidwhy) |
| Share lessons between projects of the same kind | [Using OllMem → Projects and domains](user-guide/usage.md#projects-and-domains) |
| Turn recurring lessons into a Claude Code skill | [Using OllMem → Skills](user-guide/usage.md#skills-compiled-from-memory) |
| Run OllMem in Docker | [Using OllMem → Container](user-guide/usage.md#running-it-in-a-container) |
| Measure recall quality | [bench/README.md](../bench/README.md) |
| Store vectors in pgvector / a graph DB / IPFS | [Extending storage](developer-guide/extending-storage.md) |
