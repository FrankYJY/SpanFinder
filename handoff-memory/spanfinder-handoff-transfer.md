---
name: spanfinder-handoff-transfer
description: The remote-workflow work is committed/pushed to the fork; use GitHub on the target machine
metadata:
  node_type: memory
  type: project
  originSessionId: c045727d-3828-4034-9c3d-42dc215e435e
  modified: 2026-11-28T03:32:28.676Z
---

The remote-workflow work is **committed and pushed to `origin/main` (commit `79cc75a`)** of `https://github.com/FrankYJY/SpanFinder.git` (2026-11-28). On another machine the normal path is:

```powershell
git clone https://github.com/FrankYJY/SpanFinder.git
cd SpanFinder
git status
Get-Content HANDOFF.md
```

If the target directory already exists, `git fetch origin` and fast-forward `main`. The portable `HANDOFF.md`, `handoff-memory/`, `REMOTE_WORKFLOW_ROADMAP.md`, and `tools/remote-test-servers/` are tracked.

**Why:** The user cannot copy local files between machines; GitHub must be the source of truth. Earlier local archives are optional only.

**How to apply:** Verify the latest `main` commit contains `HANDOFF.md` and the new remote services before coding.
