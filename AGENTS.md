# AGENTS.md

Guidance for coding agents working in this repository.

SafeFile encrypts files and folders locally into `.safe` vaults (Argon2id +
AES-256-GCM). It is a .NET 10 solution with an Avalonia desktop app, a CLI, and
a shared core library.

## Where to look first

| Topic | Source |
|---|---|
| Detailed rules for crypto, I/O modes, UI behavior, and tests | `.github/copilot-instructions.md` |
| Core API and vault format | `SafeFile.Core/README.md` |
| CLI commands, JSON output, and exit codes | `SafeFile.Cli/README.md` |
| User-facing features | `README.md` |

Read the matching section of `.github/copilot-instructions.md` before changing
an area. This file is only a summary. If a document disagrees with the code,
trust the code and point out the difference.

## Layout

```text
SafeFile.Core/          Cryptography, vault format, file I/O, shared services
SafeFile/               Avalonia desktop app (MVVM, CommunityToolkit.Mvvm)
SafeFile.Cli/           Command-line interface (safefile)
SafeFile.Core.Tests/    xUnit tests for Core and the desktop view models
SafeFile.Cli.Tests/     xUnit tests that run the built CLI executable
```

`SafeFile.Core` must not depend on Avalonia, show prompts, or know about the UI.

## Commands

```powershell
dotnet build SafeFile.slnx
dotnet run --project SafeFile/SafeFile.csproj
dotnet test SafeFile.Core.Tests
dotnet test SafeFile.Cli.Tests
```

- Build the full solution before finishing. Keep it free of warnings.
- Close a running desktop app before building; it locks the output files.
- Run the tests that cover the code you changed. From WSL, use `dotnet.exe`.

## Safety rules

- Never log or print passwords, keys, plaintext, or folder-name mappings.
- Never reuse a nonce, change the vault format, or weaken validation or KDF
  limits as a side effect of another task. Existing vaults must stay readable.
- Zero password and key buffers that you own, in a `finally` block.
- Do not overwrite an existing output unless the user explicitly enabled it.
- Decryption never deletes output, except the partial output it created itself
  when `DeleteIncompleteDecryptionOutput` is on (off by default).
- Skip symlinks, junctions, and other reparse points.
- Use bounded channels and pass cancellation through every pipeline stage.

## Desktop UI rules

- Put logic in view models, and use compiled bindings in AXAML.
- Add every UI string to both `SafeFile/Resources/Strings.resx` (English) and
  `Strings.vi.resx` (Vietnamese) with identical keys. Use `{loc:Tr Key}` in
  AXAML and `LocalizationService` in code.
- Do not hard-code colors. Use the theme brushes in `App.axaml` and the shared
  `status` text classes. Check both the light and dark themes.
- Every page must stay usable at 960×600.
- Give inputs and icon-only buttons an `AutomationProperties.Name`.
- Keep scanning, hashing, and crypto work off the UI thread.
- Show submit-time failures through `IErrorDialogService`.

## Tests

- Add a regression test for each bug fix and each view-model behavior change.
- Use temporary directories, and cheap KDF parameters where the test allows it.
- Without a UI thread, `Progress<T>` callbacks arrive on the thread pool. Make
  anything they touch in a test thread-safe.

## Working in the repository

- Keep changes focused, and preserve uncommitted work that is not yours.
- Work on a branch such as `feat/<topic>`. Commit, push, or open a pull request
  only when asked.
- Write commit subjects in the imperative mood, for example
  `Add encrypt --volume-size to write vaults in parts`. Do not add AI
  attribution or co-author trailers.
- Update the relevant README and `.github/copilot-instructions.md` when
  behavior changes.
