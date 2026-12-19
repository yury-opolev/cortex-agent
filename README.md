# cortex-agent

A personal AI assistant that runs locally on your Windows machine. The AI agent lives inside a Docker container for isolation; a companion Windows service (the Bridge) connects it to the outside world — web UI, Discord, voice, and more.

## How it works

```
Browser / Discord / Voice
        |
  Cortex.Contained.Bridge  (Windows host — manages channels, credentials, web UI)
        |
    SignalR (token-authenticated)
        |
  Cortex.Contained.Agent.Host  (Docker container — AI runtime, tools, memory)
        |
    LLM APIs  (OpenAI, Anthropic, GitHub Copilot, Ollama)
```

- **Agent Host** runs in Docker with no stored secrets. LLM credentials are pushed from the Bridge at startup and held in memory only.
- **Bridge** runs on the Windows host as a service (or console app in dev). It manages channel connections, serves the web UI, and stores all secrets via DPAPI encryption.
- **Ollama sidecar** provides local embeddings for the semantic memory system.

## Features

- Multi-provider LLM support with automatic fallback (OpenAI, Anthropic, GitHub Copilot, Ollama)
- Semantic long-term memory with automatic extraction, deduplication, and compaction
- Channels: web chat, Discord (text + voice messages), local voice (wake word + push-to-talk)
- Sandboxed file system and shell access inside the container
- Task scheduling (one-shot and recurring)
- Speech: Whisper STT, Kokoro/Silero/Windows SAPI TTS
- Web-based settings UI with runtime-configurable memory thresholds

## Tech stack

| Component | Technology |
|-----------|-----------|
| Runtime | .NET 10, ASP.NET Core |
| Real-time | SignalR (typed hub contracts) |
| Container | Docker + Docker Compose |
| Memory store | SQLite + sqlite-vec (vector search) |
| Embeddings | Ollama (qwen3-embedding, 1024d) |
| Secret storage | Windows DPAPI |
| Speech | Whisper.net, Kokoro ONNX, Silero ONNX |
| Discord | Discord.Net |
| Testing | xUnit, NSubstitute |
| Logging | Serilog (with sensitive-data redaction) |

## Source quality

Normal first-party C# builds enforce inclusive limits of **15 cyclomatic complexity,
80 code lines per function, 500 per class, and 6 declared parameters**. Code under
`tests/` keeps complexity 15 and allows 160/1000/12 for the other limits.
The checker uses the installed SDK's Roslyn parser; no source leaves the machine.

Run the whole-source check with `.\scripts\Test-CodeQuality.ps1`. Add
`-IncludeSpeechSidecars` to check initialized `whisper-stt` and `uni-voices`
submodules with their own Python quality gates. Third-party submodules, build
outputs and generated `obj` files are not first-party source.

Counts are syntax-based, not file-length estimates: blank/comment-only lines do
not count; multiline literals do. Partial C# type declarations are aggregated.
Methods, constructors (including primary-constructor parameters), accessors,
local functions and lambdas are checked. Complexity is one plus decisions:
conditionals, loops, catches, nondefault switch arms/cases, guards, short-circuit
Boolean/null operators, conditional access and binary patterns. Nested functions
have their own complexity; their code still contributes to enclosing source size.
Conditional-compilation variants are checked exhaustively (up to eight symbols
per file; more fails explicitly). These defined metrics need not equal CA1502's
score for every C# construct.

`quality/baseline.json` records existing violations, not exemptions for new code.
New violations and increases fail builds. PR CI rejects new/increased baseline
allowances relative to the base branch. After reducing debt, shrink the baseline:
`dotnet run --project tools\Cortex.CodeQuality -- ratchet --root .`
Bootstrap `create-baseline` refuses to overwrite an existing baseline. Use the
`report` command with `--report artifacts\quality\csharp.json` for a full inventory.
Exceeding a limit should prompt a cohesive refactoring, not arbitrary helper
extraction or parameter-bag objects that hide responsibilities.

## Requirements

- Windows 10/11
- .NET 10 SDK
- Docker Desktop with Compose v2

## Quick start

```powershell
# 1. Start the agent container + Ollama
docker-compose up --build

# 2. In another terminal, start the Bridge
dotnet run --project src/Cortex.Contained.Bridge
```

The web UI will be available at `http://localhost:5080`. On first run, a setup wizard walks you through LLM provider configuration.

See [docs/setup-guide.md](docs/setup-guide.md) for full instructions.

## Project structure

```
src/
  Cortex.Contained.Contracts/           Shared interfaces and DTOs
  Cortex.Contained.Agent.Host/          AI agent (runs in Docker)
  Cortex.Contained.Bridge/              Windows service + web UI
  Cortex.Contained.Channels.WebChat/    Web chat channel
  Cortex.Contained.Channels.Discord/    Discord channel
  Cortex.Contained.Channels.Voice/      Voice I/O channel
  Cortex.Speech/              STT/TTS engines
lib/
  memory-mcp/                Semantic memory library (git submodule)
tests/
  Cortex.*.Tests/             Unit and integration tests
  Cortex.Contained.Evals/               LLM evaluation tests
```

## Documentation

| Document | Description |
|----------|-------------|
| [Architecture](docs/architecture.md) | System design, components, data flow, memory system, data persistence |
| [API Reference](docs/api-reference.md) | SignalR hub methods, REST endpoints, built-in tools |
| [Security](docs/security.md) | Threat model, authentication, secret storage, content security |
| [Setup Guide](docs/setup-guide.md) | Prerequisites, configuration, running, testing |
| [Connector Plugin System](docs/connector-plugin-system.md) | **Build your own channel** in any language, out of tree — WebSocket + JSON protocol, pairing, replay, media attachments |
| [MCP Plugin System](docs/mcp-plugin-system.md) | Host-side MCP servers as native agent tools |
| [Design Reference](docs/design-reference.md) | Architecture decision records and design rationale |

## License

See [LICENSE](LICENSE).
