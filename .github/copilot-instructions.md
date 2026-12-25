# SafeFile Copilot Instructions

## Project

- .NET 10 application with Avalonia UI and reusable `SafeFile.Core`.
- Encrypted files use the `.safe` extension.
- Preserve existing user changes and keep Core independent from UI.

## Core crypto and format

- Derive 32-byte keys with Argon2id.
  - Default: 64 MiB, 4 iterations, up to 2 CPUs.
  - Allowed: 16–256 MiB, 1–20 iterations, parallelism 1–16 for cross-machine portability.
  - Use the shared async KDF helper so public workflows do not block the caller thread; check cancellation before scheduling.
- Encrypt chunks with AES-256-GCM.
  - Nonce: 4-byte random vault prefix + 8-byte little-endian chunk index.
  - Filename uses index `0`; data starts at index `1`. Never reuse a nonce.
  - AAD contains chunk index and `IsLastChunk`.
- Vault header v1 is 47 bytes. In its flags byte, bit 0 means the output filename is protected, bit 1 selects SHA-256, and bit 2 selects MD5; values are `0` for none, `1` for AES, `3` for SHA-256, and `5` for MD5. Selector bits without bit 0, combined selectors, and unknown high bits are invalid.
- Chunk size must be 1–16 MiB.
- Bound total in-flight chunks across channels/reordering. Require estimated resident chunk buffers, including active consumers, to use at most half of GC available memory.
- Enforce encryption password length from `AppSettings.MinPasswordLength`; decryption remains compatible with older vaults.
- The 4-byte password verifier is computed from the Argon2-derived key, never directly from the password.
- Validate mode, chunk order, nonce prefix, sizes, authentication tags, final chunk, and trailing/truncated data before accepting a vault.
- Zero internal password copies and master keys; do not mutate the caller's password buffer.
- Text encryption uses `TextCryptoService` and the same `Argon2Kdf`, shared
  async KDF helper, and `AesGcmEngine` primitives as vault encryption. Text
  format v1 fixes Argon2id at 64 MiB, 4 iterations, parallelism 2 and represents
  its binary `SFTX` payload as unprefixed Base64URL. Decrypt remains compatible
  with the legacy `SAFETEXT1.` prefix.
- Text plaintext and hash input are limited to 1,000,000 .NET characters.
  Reject oversized encoded payloads and declared ciphertext lengths before
  expensive work or large attacker-controlled allocations.

## I/O modes

- `EncryptFileAsync` / `DecryptFileAsync`: one file, `VaultMode.File`; for standalone output-name encryption, shorten the plaintext stem on UTF-8 boundaries when necessary, preserve its extension, then encrypt and Base64URL-encode it. Keep the complete authenticated original name inside the vault. These APIs return the actual output path.
- File and individual PerFile-vault decryption report monotonic `IProgress<double>`
  values from vault bytes consumed. Report 0 before expensive work, throttle
  intermediate callbacks to 0.1% increments, keep them below 100%, and report
  exactly 1 only after the final authenticated chunk has been validated.
- `EncryptFolderZipAsync`: `ZipArchive → bounded Pipe → crypto pipeline → one .safe`; AES uses the reversible filename ciphertext while SHA-256 and MD5 use direct unsalted UTF-8 filename hashes. Encrypt returns the actual vault path.
- ZIP and PerFile folder encryption accept operation-scoped excluded descendant
  folders. Skip each excluded folder and its complete subtree, base progress and
  source statistics only on included files, and reject the source root, outside
  paths, and reparse points. Keep the optional API parameters at the end.
- Exclusion lists are not settings. Normalize absolute paths with the platform
  path comparer, deduplicate them, collapse child selections beneath a selected
  parent, and clear them on Reset or when the primary source changes.
- `DecryptFolderZipAsync`: decrypt to a temporary ZIP and extract directly to
  the requested destination while preserving partial output on failure.
- ZIP decryption progress uses two monotonic phases: decrypting the vault to
  the temporary ZIP reports 0–60%, and extracting the ZIP reports 60–100% by
  uncompressed bytes written. Throttle callbacks to 0.1% increments and report
  100% only after extraction completes.
- `EncryptFolderPerFileAsync` / `DecryptFolderPerFileAsync`: one `VaultMode.PerFile` vault per regular file while preserving relative paths. AES, SHA-256, or MD5 protects each visible vault name; decrypt reads the header and restores the authenticated AES-encrypted name stored inside each vault.
- By default a failed or cancelled decrypt must not delete files or directories
  from the configured output folder. Only when the user opts in through
  `DeleteIncompleteDecryptionOutput` may it delete the partial output it created
  itself. Otherwise preserve completed outputs and any partial output
  produced before the failure so the UI can report each vault independently.
- `PerFileProgress` reports the source path, per-file percentage, and a
  structured `PerFileResult`: `InProgress`, `Succeeded`,
  `DestinationExists`, or `Failed`.
- `DecryptOutputFileNameAsync` decrypts only standalone AES Base64URL output names with the password and runs Argon2 off the caller thread; SHA-256 and MD5 names require vault metadata because they are not reversible.
- `ReadVaultMetadataAsync` validates the password and decrypts only the
  authenticated filename chunk, not the file contents. It returns the complete
  original filename, vault filesystem metadata, format/mode, output-filename mode,
  chunk size, KDF parameters, and algorithm.
- File and ZIP encryption default `overwriteExisting` to `false`. Use
  create-new semantics unless the caller explicitly enables overwrite.
- File decryption also defaults `overwriteExisting` to `false` for both clear
  and restored encrypted filenames. Only use create semantics after explicit
  overwrite confirmation.
- Derive the vault key and final encrypted output path before opening the destination; never create a clear-name staging vault or truncate the requested placeholder path when filename encryption is enabled.
- For `None`, `Sha256`, and `Md5`, check a known existing output before Argon2id. In
  PerFile mode treat expected collisions as normal control flow: report
  `DestinationExists` and continue without throwing per file. Retain
  `FileMode.CreateNew` handling for race conditions. AES keeps its current flow
  because its randomized final name depends on salt and the derived key.
- Skip symlinks, junctions, and other reparse points.
- Folder destinations must be outside the source tree.
- Empty directories do not need to be preserved.
- Streaming folder progress is based on source bytes read and reaches 100% only after the crypto pipeline completes.

## UI integration contract

- Construct one `FileEncryptor` per active UI operation; shared instances do not provide independent concurrent progress state.
- Convert passwords to UTF-8 bytes, pass the byte array to Core, and zero the caller-owned array in UI `finally` blocks.
- Pass `AppSettings.GetChunkSizeBytes()` and `GetKdfParameters()` to encrypt operations.
- Filename protection is not stored in `AppSettings`. Read `OutputFileNameMode` from the encryption form and pass it explicitly to the relevant Core method; it defaults to `None`, while the enabled UI defaults to `Md5`.
- Build encrypted destinations under `AppSettings.DefaultOutputPath` and
  decrypted destinations under `AppSettings.DefaultDecryptOutputPath`, creating
  the configured root when necessary. Keep these two output roots visually and
  semantically distinct. Defaults are `Documents/SafeFile/Encrypted` and
  `Documents/SafeFile/Decrypted`.
- Always use the path returned by `EncryptFileAsync`, `DecryptFileAsync`, and `EncryptFolderZipAsync`; filename encryption can change the basename.
- For encrypted-name file decrypt, `destinationPath` supplies the parent directory and Core restores the authenticated full basename.
- ZIP and PerFile decrypt destination folders must not already exist. Folder destinations must be outside the source tree.
- Use `IProgress<double>` for file/ZIP progress and `IProgress<PerFileProgress>` for current source path plus per-file progress.
- Await `DecryptOutputFileNameAsync` to preview a standalone encrypted name. It may return a shortened stem; full vault decrypt restores the complete stored filename.
- Use `ReadVaultMetadataAsync` after an explicit **Check password** action when
  the UI needs the complete authenticated original filename. Do not invoke it
  on password-field changes because it runs Argon2id.
- Pass the encryption-form overwrite checkbox to `EncryptFileAsync`,
  `EncryptFolderZipAsync`, and `EncryptFolderPerFileAsync`. PerFile mode may
  reuse an existing destination directory; without overwrite it preserves
  collisions, continues with later files, and reports collected errors last.
- Pass the decryption-form overwrite checkbox to `DecryptFileAsync`. With the
  checkbox disabled, an existing plaintext file must be rejected and preserved
  on the first and every subsequent attempt.
- Handle `OperationCanceledException` as cancellation; key-verifier `InvalidOperationException` or `CryptographicException` as wrong password/tampering; `InvalidDataException` as malformed vault data; and path/I/O exceptions as user-correctable selection conflicts.
- Core never shows prompts. The UI owns pickers, overwrite/naming decisions, password confirmation, success/error messages, and cancellation-token lifetime.
- Tools text encryption does not request password confirmation. It enforces
  `AppSettings.MinPasswordLength`; Tools text and standalone-filename decryption
  require only a non-empty password for compatibility.

## Folder-name protection

- Folder-name protection lives in
  `SafeFile.Core/Services/FolderNameProtectionService` and is shared by the
  desktop app and the CLI. It uses `TextCryptoService` to encrypt its manifest.
- Never rename the selected root. Change only descendant directory names;
  regular filenames and file contents remain untouched.
- Store the SFTX-encrypted manifest as `.safefile-names` inside the selected
  root. Do not recognize `.safefile-folders.map`. While the manifest exists,
  show a prominent warning not to delete, rename, edit, or move it.
- Manifest format is `SafeFileFolderMap`, version 1. Its `/`-separated
  `originalPath` and `protectedPath` values start with the selected root
  basename and are never absolute. Never log plaintext manifests or mappings.
- Serialize manifest JSON as direct UTF-8 Unicode without unnecessary
  `\uXXXX` escaping. Enforce a manifest-specific 64 MiB plaintext byte limit;
  do not apply or relax the Tools text limit of 1,000,000 .NET characters.
- AES directory names are random unpadded Base64URL tokens. SHA-256 and MD5 names are
  lowercase hashes of full logical original paths. Tokens have no `d_` prefix,
  and existing mappings always retain their token.
- Flush and atomically replace the encrypted manifest before renaming folders
  deepest first. Encrypt discovers new clear folders below both clear and
  protected parents. Decrypt restores mapped folders and leaves new unmapped
  clear folders unchanged.
- Cancellation/crash does not roll back. The manifest preserves resumable
  desired state; rerunning either direction converges and completed reruns are
  idempotent.
- Original-only mappings are pending Encrypt, protected-only mappings are
  pending Decrypt, both paths are a conflict, and neither path is stale. Never
  guess a manually renamed token. Skip symlinks, junctions, and reparse points.
- Existing manifests lock password and AES/SHA-256/MD5 mode. Password edits invalidate
  verification without running Argon2; use explicit **Check manifest**. Zero
  UI-owned password bytes in `finally`.
- Route operation, mode, counts, cancellation, cleanup, and failure logs through
  the Serilog-backed `Microsoft.Extensions.Logging` pipeline without sensitive
  manifest or password data.

## Current Avalonia UI behavior

- The main window opens centered at 1280×720 and can shrink to 960×600; every
  page must stay usable at that size. On a smaller work area it opens fitted to
  the screen.
- Never hard-code a color in a view or view model: use the theme brushes. State
  text uses the shared `status` text class with `active`, `success`, `warning`,
  or `error`, bound to boolean view-model properties. Fluent controls take the
  accent set in `App.axaml`, not the Windows accent.
- Inputs share one style in `App.axaml`: 40 px high, 8 px corners, and a ring on
  focus. Put an input's icon and its show/hide button inside it, through
  `InnerLeftContent` and `InnerRightContent` with `InputButtonTheme`.
- Cards use the `card` class, and option groups inside a card start with a
  `group-title`. Use the icons in `App.axaml`, not emoji or text symbols.
- A drop zone is centered with a primary button while it is empty. Once a source
  is selected it becomes one row with outlined buttons, so that the main action
  is the only primary button. Its dashed outline is a `drop-outline` rectangle.
- Encrypt, Decrypt, and Folder Names pin their main action below the scrollable
  content, and Decrypt pins its password there too. The main button is disabled while input is
  missing, and `ReadinessHint` says what is missing.
- Enter in a password box runs the main action. Ctrl+1–7 switch pages, Ctrl+O
  picks files, and Ctrl+Shift+O picks a folder. Give every input and icon-only
  button an `AutomationProperties.Name`.
- The encryption view supports selecting or dropping files, folders, or both,
  and **Add** extends the selection. Multiple files are encrypted sequentially
  into independent `.safe` vaults under the configured encrypted-output root; a
  failed file does not prevent later selected files from being attempted.
- With two or more files selected, the user may instead put them in one named
  vault (`EncryptBundleZipAsync`). Several items with a folder among them always
  share one vault. Adding items keeps the excluded folders, so that nothing
  excluded gets encrypted. The items must have different names, compared
  without case. The name defaults to that of the first file's folder. With
  encrypted file names the chosen method names the vault: hide the name box and
  show the name of the decrypted folder instead.
- Every mode except PerFile can write the vault in parts
  (`FileEncryptor.VolumeSizeBytes`). Part sizes are fixed presets in
  decimal units (2 GB is 2,000,000,000 bytes), each larger
  than the biggest chunk size plus `VaultVolumes.Overhead`; off by default.
- Multi-file encryption progress is weighted by the selected files' total byte
  size. The source summary shows the selection count; its filename and path
  tooltips list every selected item on numbered lines.
- Do not add algorithm, chunk-size, or worker-count controls back to the encryption form. Those operational values come from Settings.
- Keep filename protection on the encryption form only; it is intentionally
  absent from Settings. When enabled, show MD5, SHA-256, and AES in that order with
  MD5 as the default and put their explanations in tooltips. Describe MD5 as shorter name
  obfuscation, not cryptographic security.
- The encryption form includes an overwrite checkbox for file, ZIP, and
  PerFile output. PerFile may reuse an existing destination directory.
- `ConfirmPasswordToggle` controls whether the confirmation label/input are visible and whether matching-password validation runs.
- Both encryption password inputs have independent show/hide controls.
- The encryption status bar is owned by `EncryptViewModel`, not `MainWindowViewModel`. It is hidden before an operation, shown during progress, and retained after success, cancellation, or failure until the user closes it. Its close button cancels while encryption is active.
- Keep status messages on their own row below the output preview/actions so long output names cannot hide them. Truncate long preview names visually with an ellipsis.
- Show the Folder processing controls only when the selected encryption source
  is a folder. Collapse empty status-message rows so the output/action card
  sizes itself to its visible content.
- Show the multi-folder exclusion picker only for folder encryption. Lock its
  add/remove/clear controls while encryption is active, and calculate the source
  size and file count after exclusions are applied.
- The decryption view parses the unauthenticated header after file selection,
  but only verifies the password and reveals authenticated metadata when the
  user presses **Check password**.
- The decryption view accepts one file, multiple `.safe` files, a folder, and
  drag-and-drop. Keep the picker/drop zone independent from the queue/detail
  region so long metadata does not change the source-selection layout. The drop
  zone becomes compact once the queue has vaults.
- Scan decryption folders and parse vault headers off the Avalonia UI thread.
  Collect immutable scan results, then add queue rows on the UI thread in small
  batches and renumber only once. Use the same asynchronous path for exclusion
  rescans so folders containing thousands of vaults do not freeze the window.
- Decryption exclusions filter physical folders while scanning vault queues;
  they do not filter entries inside ZIP vaults. Removing an exclusion rescans
  the selected folder sources and restores eligible queue items. Adding an
  exclusion immediately removes matching queued vaults, including directly
  selected vaults below that branch. Clear exclusions with Clear all and Reset.
- Show each queued vault in a table with vault basename, authenticated original
  filename, size, per-item progress, and success/failure state. In the details
  panel, visually truncate the vault and authenticated original filename with
  an ellipsis. Their tooltips show the full source path and complete original
  filename respectively.
- Show the progress bar of a queued vault only once its decryption has started.
- Lock every picker, drop zone, queue mutation, password field, and option while
  `IsDecrypting` is true. A batch failure must not stop subsequent valid vaults;
  preserve each row's result and show the aggregate result after the batch.
- Show the reason of a failed or invalid vault in its own row, not only in the
  details panel.
- Display the password-check result below the password in the pinned bar. Clear the verified state
  and metadata when the password changes.
- Keep only the File details section beside Options; aggregate
  batch results belong in the bottom progress/status bar. Reset previous item
  progress and result states when a new decrypt batch starts while retaining
  already verified metadata.
- Match the decryption status-bar layout to encryption: show the current vault
  name above the progress bar, expose its full path in a tooltip, and show
  smoothed byte-based speed and ETA beside the aggregate batch result.
- Use the shared `TransferMetricsEstimator` for Encrypt and Decrypt. Keep bytes
  actually transferred separate from workload resolved: success contributes
  the complete file, failure contributes only observed progress, a skipped or
  existing destination contributes no artificial throughput, and cancellation
  does not resolve the active file. Resolved failed/skipped work must still be
  removed from the ETA denominator.
- A vault in parts is one queue row, added through its `.safe.001` file, with
  the part count and total size of all parts. A missing part makes the row
  invalid and is named in its error. Selecting only a later part asks for the
  first one. A scanned folder with later parts but no `.001` also gives an
  invalid row; the CLI fails that vault with `missing_volume`.
- The decryption view offers overwrite, delete-incomplete (off by default), and
  open-folder options. Overwrite
  applies only to `File` and individual `PerFile` vault outputs; a ZIP
  destination folder must remain new. Do not re-add the removed automatic
  collision-renaming option.
- All `ProgressBar` controls use the theme's `AccentBrush`.
- Hide a status bar's progress and percentage when no work ran, such as after a scan.
- Floor incomplete percentage labels: 99.52% displays as 99%. Display 100% only
  after the operation reports the exact completed value `1.0`.
- PerFile encryption's overall progress is
  `(completed file count + current file progress) / total file count`; do not
  display the current file percentage as the overall percentage.
- PerFile encryption continues after item failures. Its bottom status bar shows
  succeeded/failed/remaining counts, and its final dialog groups collisions and
  other failures into short localized summaries instead of listing every path.
- Every submit-time failure on encryption, decryption, Tools, Settings, and Logs is
  shown through `IErrorDialogService`, not as inline error text.
- The Tools page contains four compact tabs: Encrypt text, Decrypt text,
  Hash, and Password generator. Encrypt/decrypt text automatically use
  the self-contained Base64URL text format. Decrypt auto-detects text through
  the decoded `SFTX` magic; otherwise it treats the input as a standalone AES
  encrypted filename. The `.safe` suffix is optional in this form. A 64-hex
  SHA-256 filename or 32-hex MD5 filename is not reversible, and Tools does not
  offer vault selection.
- Encrypt text and decrypted plaintext can be copied or saved. Their suggested
  filename is `lowercase_hex(SHA256(UTF8(original content))) + ".txt"`.
  Decrypted standalone filenames can only be copied. Hash offers MD5,
  SHA-1, SHA-256 (default), SHA-384, and SHA-512 from .NET only, with HEX and
  Base64 output, for text or for one file. The result can be copied but not
  saved, and compared with a pasted hash. Warn that MD5 and SHA-1 are not
  secure, and clear the result when the input changes. Hash files with
  `FileHasher` off the UI thread, with progress and Cancel; do not read a file
  again until the user asks.
- Password generation uses `RandomNumberGenerator`, defaults to 10 characters,
  and accepts lengths 4–64. At least one group must be selected, and every
  selected uppercase, lowercase, number, or special-character group must occur
  at least once. Ambiguous characters can be excluded. Never log generated
  passwords or any Tools input/output/password/hash content.
- Cache one ViewModel instance per main-shell page. The bottom status bars stay
  owned by their individual pages rather than the main shell.
- Settings exposes appearance, performance, password/KDF, and separate
  encrypted/decrypted output roots. It does not expose filename encryption or a
  naming policy.
- Language (`en` or `vi`, default `en`) and theme (`Light` or `Dark`) are staged
  in Settings and take effect only after **Save settings**. Do not place these
  controls back in the header. Restoring defaults only populates the form; Save
  is still required.
- On the first run (no `settings.json`), initialize Theme from Avalonia platform
  color settings. Use Dark when the platform preference is unavailable. Persist
  that initial choice; subsequent launches honor the saved Theme.
- UI text belongs in neutral-English `Resources/Strings.resx` and Vietnamese
  `Resources/Strings.vi.resx`. Use `{loc:Tr Key}` in AXAML and
  `LocalizationService` for runtime strings. Both resource files must have
  identical keys. Language changes refresh the live resource bindings; do not
  recreate the Settings page.
- Main navigation includes Encrypt, Decrypt, Folder Names, Tools, Logs,
  Settings, and About. Cache the Folder Names ViewModel. Its manifest warning
  belongs at the bottom of its scrollable content. About
  shows product/security/privacy information, runtime details, MIT licensing,
  copyable system information, and access to the log folder.
- Serilog is the only application logging pipeline. Write structured events to
  the daily rolling file sink and `UiLogSink`; technical log messages remain in
  English. The Logs page can filter/search, clear its in-memory display, export,
  auto-scroll, and open the log directory.
- Folder Names follows the Encrypt/Decrypt card layout. It always shows Encrypt
  and Decrypt, provides Open folder, uses icons on all action buttons, and locks
  conflicting controls while running. Decrypt requires a verified manifest.
- **View names** lists the manifest's original and protected names through
  `ReadManifestAsync`, without renaming anything. Clear the list when the folder
  or password changes and after each operation.
- Folder Names encryption skips excluded physical branches without creating new
  mappings and preserves every existing mapping below an excluded branch.
  Disable Folder Names decryption until all exclusions are cleared.
- After a Folder Names operation, refresh the scan and directly re-verify any
  remaining manifest with the current password. Do not route this automatic
  refresh through the guarded **Check manifest** command. Restore the session,
  mode, counts, and `IsManifestVerified` so Encrypt and Decrypt are enabled
  immediately when their normal conditions are satisfied.
  Its status bar shows the current folder above progress, full path in a
  tooltip, and Cancel aligned with the progress bar.

## Pipeline and safety

- `CryptoPipeline` is internal. Producer reads sequentially; consumers encrypt in parallel; writer reorders and writes sequentially.
- Use bounded channels and propagate cancellation/failures across all stages.
- Open source files with read sharing only and verify their size is unchanged before completing encryption.
- Keep binary integers explicitly little-endian.
- Reject unsafe lengths and KDF parameters before allocation or expensive work.
- Encryption may clean only output or staging paths created by that encryption
  operation. Decryption must not delete anything from the output folder when a
  vault fails or the batch is cancelled, except the partial output of that vault
  when the user turned on deleting incomplete output (off by default).
- A create-new collision must never delete or modify the pre-existing file.
- Do not use exceptions as the normal loop path for already-known PerFile
  collisions; large exception storms cause process-wide allocation and GC
  pauses that make Avalonia navigation lag. Run the PerFile batch continuation
  off the caller UI context so synchronous fast-fail paths cannot monopolize it.

## Tests

- Tests live in `SafeFile.Core.Tests`.
- Maintain happy-case round trips for `File`, `Zip`, and `PerFile`.
- Also retain regression coverage for empty files, truncation, Zip Slip, progress, and ordered multi-consumer output.
- Retain ZIP-decryption progress coverage proving that it starts at 0, reports
  intermediate values in both decrypt and extraction phases, and ends at 1.
- Retain file-decryption progress coverage proving that it starts at 0, reports
  monotonic intermediate chunk values, and reaches 1 only after successful
  completion.
- Retain regression tests proving that file/ZIP encryption and file decryption
  preserve existing destinations by default, overwrite only when explicitly
  enabled, and never delete a collision after `FileMode.CreateNew` fails.
- Retain coverage for `ReadVaultMetadataAsync`, including wrong-password
  rejection and full long-filename recovery.
- Retain folder-name tests for AES/SHA-256/MD5 round trips, incremental folders
  below protected parents, excluded-branch mapping preservation, root/file
  preservation, manifest lifecycle, post-operation action enablement, and
  resumable cancellation. Retain queue tests proving that decryption exclusions
  remove matching vaults and Clear all restores them.
- Run:

```powershell
dotnet.exe build SafeFile/SafeFile.csproj
```

Run desktop builds with Windows `dotnet.exe`. Do not run Core tests unless the
current task explicitly requires them.

## MCP Integration

- This project uses **Avalonia Build MCP** to enhance GitHub Copilot with real-time access to Avalonia documentation and expert development guidance.
- Configuration: See `.github/copilot-mcp.json`
- **Available MCP Tools:**
  - `search_avalonia_docs` – Search Avalonia documentation, tutorials, API references, migration guides
  - `lookup_avalonia_api` – Look up specific Avalonia classes, properties, methods
  - `get_avalonia_expert_rules` – Load comprehensive Avalonia development rules and best practices
  - `migrate_diagnostics` – Guidance for upgrading Avalonia Developer Tools
  - `analyze_wpf_project`, `migrate_to_xpf`, `migrate_to_avalonia` – WPF-to-Avalonia migration support
- When working on Avalonia UI code (in `SafeFile` project), request Copilot to use these tools for:
  - AXAML syntax validation and optimization
  - Data binding and MVVM pattern guidance
  - Styling, theming, and layout best practices
  - Control and component recommendations
