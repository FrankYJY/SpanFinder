---
name: spanfinder-remote-workflow-handoff
description: "Remote workflow implementation status, handoff docs, tests, and known gaps"
metadata:
  node_type: memory
  type: project
  originSessionId: c045727d-3828-4034-9c3d-42dc215e435e
  modified: 2026-11-28T03:32:27.562Z
---

A major remote workflow implementation is now **committed and pushed to the fork's `origin/main` (commit `79cc75a`, 2026-11-28)**. On another machine, use `git fetch origin && git checkout main && git pull`; do not start from the upstream LumiBearStudio baseline.

Key areas: resumable transfer queue with crash recovery, server-to-server transfer, Direct Edit atomic upload + conflict dialog, remote preview/Quick Look, saved-session auto-reconnect, per-file remote conflicts, two-way/mirror sync with selectable preview, FTPS Explicit/Implicit modes, SSH host-key/TLS certificate trust prompts, and column auto-fit behavior.

Read `HANDOFF.md` at the repo root first; it has the file inventory, test commands, gotchas, and next steps. `REMOTE_WORKFLOW_ROADMAP.md` is the tracked roadmap; `docs/remote-workflow-roadmap.md` is the older local-only copy.

Last verified: app build 0 errors; 971 tests passed, 12 skipped; local SFTP, FTP, and FTPS Explicit provider integration tests passed. FTPS Implicit full data path and real external server matrix remain unverified. Pure local copy/move still uses a single conflict prompt rather than per-file prompts.

**Why:** Another agent/computer will continue this work.

**How to apply:** Pull the fork's main branch, read `HANDOFF.md`, then verify with the build/test commands in [[spanfinder-test-harness]].
