---
name: no-unapproved-code-or-build
description: Never edit code or build DLL without explicit approval for THAT specific change — even bug fixes within an approved feature
metadata:
  node_type: memory
  type: feedback
  originSessionId: 29b1e4fa-a2bb-47e9-9f8a-63d281c9e301
  modified: 2026-12-03T03:04:59.269Z
---

Every code edit and every DLL build needs the user's explicit go-ahead for that specific change. An earlier approval ("tiến hành xử lý code và build dll") does NOT cover follow-up bug fixes: when a test fails, diagnose → explain cause + proposed fix → wait for approval → only then edit/build.

**Why:** On 2026-12-03 I fixed the rebar-tag reference bug and rebuilt without asking; user objected strongly ("KO TỰ Ý SỬA CODE VÀ BUILD DLL NHÉ, PHẢI THẢO LUẬN TRƯỚC"). Matches AGENTS.md core rule.

**How to apply:** After any reported error, stop at analysis + proposal in Vietnamese and ask. Applies to [[plank-drawing-tag-rules]] work and everything else.
