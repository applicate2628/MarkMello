# MarkMello Agent Rules

These repo-local rules supplement the user's global rules. Keep them short, practical, and specific to this repository.

## Session Quickstart

Before substantial work in this repository, read `docs/agent-quickstart.md`.

## Commit Messages

Commit messages should follow the rules defined in:

- `.agents/GitCommitMessages.md` — commit message format and rules.
- `.agents/GitCommitEmoji.md` — emoji-to-change-type mapping.

Short format:

`:emoji: type(scope)!: short description`

Example:

`:sparkles: feat(api)!: send an email to the customer when a product is shipped`

## Verification Before Closeout

Before claiming MarkMello UI or renderer work is complete, run the narrowest relevant checks first and then the broader checks when the change is ready:

- `dotnet build MarkMello.sln --no-restore`
- `dotnet test MarkMello.sln --no-restore --no-build -m:1 -- xunit.parallelizeTestCollections=false`
- `npm --prefix src\MarkMello.Applicate.Desktop run check:renderer`
- `npm --prefix src\MarkMello.Applicate.Desktop run build:renderer`
- `git diff --check`

For visual renderer changes, also perform or request a manual visual pass. Build success is not visual correctness.

## Terms and Abbreviations

- CLI: Command-Line Interface; a tool invoked from a shell.
- CPU: Central Processing Unit; useful for checking whether a long provider process is still active.
- PID: Process Identifier; numeric operating-system identifier for an exact process.
- Provider: an external model/runtime such as Claude.
- Stderr: standard error stream for diagnostics.
- Stdin: standard input stream used to feed prompt-file contents.
- Stdout: standard output stream for provider results.
- UI: User Interface.
