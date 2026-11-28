---
name: spanfinder-autonomy-preference
description: "User wants autonomous, continuous development with periodic review rather than routine questions"
metadata:
  node_type: memory
  type: feedback
  originSessionId: c045727d-3828-4034-9c3d-42dc215e435e
  modified: 2026-11-28T03:28:00.136Z
---

The user explicitly said to "直接自动开干", "期间不需要询问我", and to keep iterating/reviewing until a polished version exists. Prefer autonomous execution for routine design, implementation, and testing decisions. Report progress and notable risks, but do not stop for approval on ordinary choices.

**Why:** The user wants the fork developed continuously rather than in approval-gated steps.

**How to apply:** Proceed with sensible defaults, verify with builds/tests, and surface only genuinely blocking or destructive decisions. The user also occasionally asks to launch and inspect the UI.
