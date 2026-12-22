---
name: pr-review
description: Review a change to waste-submit-reg-packaging-api against this repo's conventions — correctness, module boundaries, the API contract, Liquibase changesets and tests. Use when asked to review a branch, commits or local changes before raising a PR, or when run via `npm run review`. Accepts an optional git range and `--verdict` for a machine-readable result line.
argument-hint: '[git-range] [--verdict]'
---

Arguments: `$ARGUMENTS`

Read `.agents/skills/pr-review/SKILL.md` (from the repository root) and follow
it with the arguments above. The `checklist.md` it refers to is beside that file.

This is a real file, not a symlink, because Git on Windows checks symlinks out
as plain text by default. Keep the review instructions in `.agents`, and the
frontmatter here the same as there.
