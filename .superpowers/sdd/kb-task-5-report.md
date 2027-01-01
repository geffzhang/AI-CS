# Task 5: Pinned Differential Corpus and C14

## Status

Implemented and verified Task 5. Task 6/final acceptance was not performed.

## Changes

- Registered the canonical `knowledge-bases` suite, its `auth` dependency, required route manifest, aliases, timestamp ownership, and write tracking in `porting/Invoke-IdentityDiff.ps1`.
- Locked the 36 ordered KB cases, including `kb-patch-rag-null`, in `porting/reference-lock.json`.
- Added the 36-case scenario corpus and recorded 72 pinned Go responses (root and `/api`) under `porting/corpus/knowledge-bases/`.
- Added narrowly scoped validation for C14's empty masked API key and the empty non-JSON 404; all other responses continue through strict JSON parsing and credential checks.
- Registered C14 as a visible raw difference in `porting/differences.jsonl`; no ignore rule was added.
- Seeded the fixture's singleton embedding config so the pinned Go first update does not trigger GORM's `default:true` behavior and undo C14's false setting.
- Added tests for suite dependency, lock/route coverage, aliases and timestamps, C14 marker restrictions, strict empty-404 handling, and preflight rejection of corruption in an unselected suite.

## Verification

- `python -B -m unittest -v porting.test_identity_diff.IdentityDiffTests` — **passed**, 30 tests.
- `pwsh -NoProfile -File .\porting\Invoke-IdentityDiff.ps1 -Mode Record` — **passed**: `Record: 312 scenarios, 76 method/path combinations, zero differences.`
- Corpus audit — **36 unique KB scenario cases**, **72 expected Go rows**. The only masked-empty markers are the two C14 Go responses; no raw credential values or credential fields were found in the JSONL files.
- `git diff --check` — passed.

## Concerns and scope

C14 remains an intentional, visible Go/.NET difference for the unsupported .NET embedding-config route and the resulting knowledge-agent access state. The restore case sets `customer_can_use_kb=true` before the `/api` replay. No Task 6 acceptance checks were run.
