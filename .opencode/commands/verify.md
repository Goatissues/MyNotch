---
description: Review git diff and verify MyNotch compiles cleanly
agent: reviewer
subagent: true
---

Inspect `git status` and `git diff` (if this is a git repo; otherwise inspect recently modified files).
Run `dotnet build MyNotch.csproj`; do NOT run `build-final.ps1`.
Check that `idea.md` has a concise dated entry if a feature/fix was completed.
Check for bugs, edge cases, unintended edits outside task scope, and UI/DPI issues if UI files changed.
Report findings in severity order with exact file paths and lines. Do not edit files.
