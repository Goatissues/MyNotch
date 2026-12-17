# MyNotch Rules

## Accuracy & Scope
- Read exact target files before editing; never guess C#/.NET APIs, namespaces, or signatures.
- Keep changes strictly scoped to the requested item—do not refactor or touch unrelated files.
- Never edit generated files (`bin/`, `obj/`, build outputs) directly.
- Always append a concise dated changelog entry to `idea.md` after every completed feature, fix, or update.
- Run `dotnet build MyNotch.csproj` to verify C# edits compile cleanly. Do NOT run `build-final.ps1` unless explicitly asked.

## UI & Design
- Reuse existing theme tokens, glass/overlay styles, typography, and spacing patterns before introducing new styles.
- Keep Windows 10/11 DPI scaling, crisp contrast, alignment, smooth animations, and clean hover/focus/pressed/error states.
- Load `@ui-design` only when creating or editing UI/styling.

## Token Discipline
- Be concise: report only what changed and the build/verification result.
- Read targeted files and line ranges rather than whole directories.
