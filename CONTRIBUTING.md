# Contributing to hwp-ai

Bug reports, document samples that break, and pull requests are welcome. Korean or English is fine in issues and pull requests (이슈와 PR은 한국어로 써도 됩니다).

## Reporting a bug

Open an issue with:

- the release or commit you used and your operating system,
- the exact command (with `--json`) and its full output,
- a document that reproduces the problem, if one is needed.

**Remove personal data from any document before you attach it.** Names, phone numbers, addresses, seals and signatures in Korean office documents are common. If the problem only shows up in a document you cannot share, describe its structure (tables, text boxes, fields, pictures) instead.

Security problems go through [SECURITY.md](SECURITY.md), not public issues.

## Building

You need the .NET 8 SDK.

```bash
dotnet publish src/HwpAi.Cli -c Release -r linux-x64 --self-contained true -p:PublishSingleFile=true -o publish/linux-x64
```

Use another runtime id (`linux-arm64`, `win-x64`, `win-arm64`, `osx-arm64`, `osx-x64`) for other systems; see [README.md](README.md). If you add or update a dependency, update `THIRD-PARTY-NOTICES.txt` and `NOTICE` in the same pull request.

## Tests

```bash
bash tests/run.sh          # full suite (Linux; also compares with win-x64 under WSL)
bash tests/smoke.sh <bin>  # quick check of one binary
```

Optional development and test tools (not shipped, not needed to build or use `hwp-ai`):

- Python 3.11 or newer for the `tests/*.py` checks (`tomllib` is used).
- `fontTools` (`pip install fonttools`) to regenerate `src/HwpAi.Core/Layout/FontMetrics.tsv` with `tools/gen-font-metrics.py` (open-licensed SIL OFL fallback advance-width numbers only; installed fonts are read directly at runtime).
- `pypdf` (`pip install pypdf`) for `tests/layout_check.py`, which compares `hwp-ai layout` with printed PDFs.

CI (`.github/workflows/release.yml`) runs the tests natively on Linux x64, Windows x64, macOS Apple Silicon and macOS Intel.

`tests/run.sh` must pass before a pull request is merged. Add a test for every bug fix or new option.

## Rules the test suite enforces

- `AGENTS.md`, `docs/cli-reference.md`, everything in `src/HwpAi.Cli/`, C# comments in `src/HwpAi.Core/`, script comments and all CLI messages are English only (no Hangul). Korean text that belongs to a document (sample content, form prompts) is fine.
- Every command supports `--json` and reports failures with a fixed error code (`E_...`) and exit code. Do not change existing codes; add new ones and document them in `docs/cli-reference.md`.
- Editing must not silently drop content. If a save would lose something the engine does not model, fail with `E_CONTENT_LOSS` unless the user passes `--force`.

## Pull requests

- Keep one change per pull request.
- Update `docs/cli-reference.md`, `AGENTS.md` and `CHANGELOG.md` when a command, option, output field or error code changes.
- Only contribute code you wrote yourself or code under a license compatible with MIT, and say where any copied code came from.
- By submitting a pull request you agree that your contribution is licensed under the [MIT License](LICENSE).
