# VSScope Project Conventions & Release Guidelines

This file documents mandatory engineering, UI, and release conventions for the VSScope repository.

## 1. Build & Quality Gates

Every code change must pass with **zero warnings and zero errors**:

- **Rust**:
  ```powershell
  cargo clippy --workspace --all-targets -- -D warnings
  cargo test --release --workspace
  ```
- **.NET 10 (Avalonia)**:
  - `src/Directory.Build.props` enforces `<TreatWarningsAsErrors>true</TreatWarningsAsErrors>`.
  ```powershell
  dotnet test src\VSScope.slnx -c Release
  dotnet build src\VSScope.App\VSScope.App.csproj -c Release
  ```
- **Line endings**: Keep source files LF (`\n`); verify with `git diff --check`.

## 2. Release & Release Notes Workflow (Mandatory)

VSScope follows the same disciplined release-notes convention as FlowEncode:

1. **Synchronize version numbers** across all 6 locations:
   - `Cargo.toml` (`[workspace.package].version`)
   - `Cargo.lock` (refreshed via `cargo check` / `cargo test`)
   - `python/pyproject.toml` (`[project].version`)
   - `python/src/vsscope/__init__.py` (`__version__`)
   - `src/Directory.Build.props` (`<Version>`)
   - `src/VSScope.Core/UpdateChecker.cs` (assembly fallback version)
2. **Author `.github/release-notes/v<version>.md` BEFORE creating or pushing the tag**:
   - `.github/workflows/release-pypi.yml` enforces that `.github/release-notes/<tag>.md` exists and publishes it directly via `body_path`.
   - **Strict two-part bilingual layout (never mix Chinese and English inside the same section, and do not use decorative emojis in headings)**:
     1. First half — pure Simplified Chinese:
        - `## 更新内容`
        - `### 新增`
        - `### 改善`
        - `### 修复`
        - `### 升级提示`
     2. Second half — pure English (1:1 parity with the Chinese section):
        - `## Update Notes`
        - `### New features`
        - `### Improvements`
        - `### Fixes`
        - `### Upgrade notes`
   - Keep copy concise, factual, and professional (describe real behavior and limitations; avoid marketing hype or colloquial filler).
3. **Commit, tag, and push**:
   - Run the full Rust + .NET quality gates before committing.
   - Commit the version bump and `.github/release-notes/v<version>.md` as `chore(release): bump version to v<version>`.
   - Create an annotated tag `git tag -a v<version> -m "Release v<version>"` and push `git push origin main v<version>`.
   - Confirm the `Release Wheels & PyPI` GitHub Actions workflow starts and publishes cleanly.

## 3. Core Engineering & UI Conventions

- **System.Text.Json source-gen defaults**: Any persisted settings DTO serialized with `JsonSerializerContext` that defines non-default property initializers (e.g., `bool` defaulting to `true` in `src/VSScope.Core/AppSettings.cs`) must use `{ get; set; }` rather than `{ get; init; }`, so loading legacy JSON files missing new keys preserves the default values.
- **Unified media format catalog**: All video, raw elementary stream, transport stream, dedicated index, and image file extensions and source-loader routing rules live in `src/VSScope.Core/MediaFormatCatalog.cs`. Never scatter duplicate extension lists across UI or script-generator files.
- **Smart snippet insertion cleanliness**:
  - Menu-inserted snippets must emit only clean executable code and necessary imports: never inject dummy `BlankClip`, never overwrite `from vstools import core` / `from vapoursynth import core`, and keep parameter guidance in hover tooltips rather than dumping `# ...` comment blocks into user scripts.
  - Built-in snippet hover tooltips (`UserLibraryStore.cs`) must use concise, technical reference phrasing in both Chinese and English.
- **UI polish**:
  - Keep all user-facing strings bilingual via `L.T(zh, en)` with professional, concise terminology.
  - Preserve global `CheckBox` vertical centering in `src/VSScope.App/Styles/Controls.axaml` and avoid `TextWrapping="NoWrap"` on multiline code editors.
