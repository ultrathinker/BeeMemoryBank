# Contributing to BeeMemoryBank

Thank you for your interest in contributing to BeeMemoryBank! This document will help you get started.

## Prerequisites

- [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0)
- SQLite (bundled with the project: `Microsoft.Data.Sqlite.Core` plus the native SQLite3 Multiple Ciphers library from `SQLite3MC.PCLRaw.bundle`; see [docs/sqlite-engine.md](docs/sqlite-engine.md))

## Getting Started

### Clone and Build

```bash
git clone https://github.com/ultrathinker/BeeMemoryBank.git
cd BeeMemoryBank
dotnet build BeeMemoryBank.slnx
```

### Run Tests

> **Prerequisite:** the ONNX embedding model is gitignored and must be present for the
> test suite to run — startup constructs the embedding generator. Download it into
> `libs/BeeMemoryBank.Embeddings/Models/model.onnx` (the CI workflow `build.yml` does this
> automatically before testing). Without it, a fresh-clone test run fails on the embedding path.

Run the classes you touched (the tool builds once, compares the tests found with the tests executed, and refuses the
large `BeeMemoryBank.Integration.Tests` project without a class):

```bash
python tools/test-run/run_tests.py BeeMemoryBank.Core.Tests
python tools/test-run/run_tests.py BeeMemoryBank.Integration.Tests --class SomeTests
```

How the whole suite is run, the settings and the rules for flaky tests: `docs/dev/TESTING.md`.

### Mobile UI Tests (Maestro)

The project includes Maestro YAML tests in `mobile/maestro-tests/`. These run against a physical Android device with a BeeMemoryBank test node.

Tests reference the unlock password via the `${BMB_TEST_PASSWORD}` environment variable. Copy `mobile/maestro-tests/.env.example` to `.env` and fill in your own test-node credentials (never a production password) before running.

```bash
cp mobile/maestro-tests/.env.example mobile/maestro-tests/.env
# edit .env

# Run a single test
~/.maestro/bin/maestro test -e BMB_TEST_PASSWORD=... mobile/maestro-tests/<test>.yaml

# Run all tests
~/.maestro/bin/maestro test -e BMB_TEST_PASSWORD=... mobile/maestro-tests/
```

Key conventions:
- Files prefixed with `_` are helpers (e.g. `_go_home.yaml`), not standalone tests
- `z_` prefix = tests that run last (e.g. `z_lock_and_reunlock.yaml`)
- Each test is self-contained: creates its own data, never depends on other tests
- Dynamic names use `'a' + Date.now()` / `'f' + Date.now()` (Gboard-safe, no CamelCase)
- Always `pressKey: back` after `inputText` to dismiss keyboard before tapping buttons
- Use `scrollUntilVisible` with `timeout: 30000` instead of `extendedWaitUntil` for list items
- AutomationId in XAML → `com.beememorybank.mobile:id/XxxYyy` in Maestro
- ToolbarItem AutomationId → tap by `text:` (not `id:`), e.g. `text: "SaveToolbarButton"`

### Run the Application

```bash
# API server (port 5300)
dotnet run --project server/BeeMemoryBank.Api

# Web frontend (proxies to API, port 5301)
dotnet run --project server/BeeMemoryBank.Web
```

## Project Structure

```
BeeMemoryBank/
├── server/
│   ├── BeeMemoryBank.Api/          REST API backend (minimal APIs, port 5300)
│   ├── BeeMemoryBank.Web/          Razor Pages frontend (proxies to Api, port 5301)
│   ├── BeeMemoryBank.Cli/          `bmb` command-line tool
│   └── BeeMemoryBank.BlindNode/    the blind node's own host (+ BlindCli, BlindConsole)
├── libs/                           Core, Crypto, Storage, Sync, Vault, Search, Embeddings, Hosting,
│                                   Blind.AppCore, Blind.PhoneClient and the other shared libraries
├── desktop/                        Windows/macOS tray app, the node it supervises, the blind-copy desktop app
├── mobile/                         .NET MAUI apps (Android, iPhone; full and blind) and the Maestro tests
├── tests/                          xUnit test projects, one per library or program (BeeMemoryBank.*.Tests)
├── tools/                          Migrator, ReleaseTool, SeedGen, Updater, blind-link, blind-e2e, ios-e2e ...
└── docs/                           architecture, sync, blind node, ADRs
```

## Code Style

The project uses these conventions (enforced via `Directory.Build.props` and `.editorconfig`):

- **Language version:** C# latest (`LangVersion=latest`)
- **Nullable reference types:** enabled (`Nullable=enable`)
- **Implicit usings:** enabled
- **Indentation:** 4 spaces (no tabs)
- **Charset:** UTF-8 with LF line endings
- **System directives:** sorted first (`dotnet_sort_system_directives_first = true`)
- **Trailing whitespace:** trimmed (except in Markdown files)
- **Final newline:** inserted automatically

### Key Patterns

- All repositories inherit `BaseRepository(DbConnectionFactory)` and use [Dapper](https://github.com/DapperLib/Dapper)
- Interfaces live in `libs/BeeMemoryBank.Core/Interfaces/`
- Models live in `libs/BeeMemoryBank.Core/Models/`
- API endpoints are minimal APIs (`MapGroup`/`MapGet`/`MapPost`) in `server/BeeMemoryBank.Api/Endpoints/`
- Request/Response records in `server/BeeMemoryBank.Api/Models/Requests.cs` and `Responses.cs`
- Migrations are embedded SQL files in `libs/BeeMemoryBank.Storage/Migrations/NNN_name.sql`; `040_baseline.sql` is the whole schema (generated, never edited). Numbering, the golden file, the lists to update and the squash tests: `docs/dev/MIGRATIONS.md`
- UI uses [Shoelace 2](https://shoelace.style/) web components
- Every script and stylesheet a Razor page names carries `asp-append-version="true"`: the address becomes `file.js?v=<hash of the content>`, so a changed file is a new address and a browser cannot keep the copy of an older version (there is no version number to raise by hand). The Web host sends `Cache-Control: public, max-age=31536000, immutable` for `?v=` addresses and `no-cache` (revalidate, a 304 when unchanged) for any other script or style, such as a file a script loads itself. `StaticAssetCachingTests` fails for a page tag without it
- All code, comments, and UI text must be in English

## Pull Request Process

1. **Fork** the repository
2. Create a **feature branch** from `main` (`git checkout -b feature/my-feature`)
3. Make your changes and add tests where applicable
4. Ensure the tests of the areas you touched pass (`tools/test-run`, see `docs/dev/TESTING.md`) and run the quick
   checks before a PR: `python tools/prepr/prepr_check.py --linux none`
5. Ensure the solution builds without errors (`dotnet build BeeMemoryBank.slnx`)
6. Open a **Pull Request** against `main`
7. Address review feedback

### PR Guidelines

- Keep PRs focused on a single concern
- Write clear commit messages
- Add tests for new functionality
- Update documentation if your change affects public APIs or user-facing behavior

## Reporting Issues

- Use [GitHub Issues](../../issues) to report bugs or request features
- Use the provided bug report and feature request templates
- Include version, OS, and reproduction steps for bug reports

## License

By contributing, you agree that your contributions will be licensed under the [GNU Affero General Public License v3.0](LICENSE).
