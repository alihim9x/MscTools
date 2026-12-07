---
name: test-via-addin-manager
description: "User tests new builds themselves via Revit Add-In Manager; Claude only builds the DLL, never deploys/copies into Revit or AutoCAD folders"
metadata:
  node_type: memory
  type: feedback
  originSessionId: 0188a109-616e-4a4e-8803-4359686f6672
  modified: 2026-12-05T10:41:42.054Z
---

Workflow for testing: Claude builds the DLL and tells the user where it is; the user loads it in Revit with Add-In Manager and tests it. Claude must not copy/deploy DLLs into Revit addin folders, %APPDATA%\MscTools, AutoCAD folders, or add auto-deploy post-build steps.

**Why:** user raised it 2026-12-05 after the eTransmit worker csproj auto-copied its DLL to %APPDATA%\MscTools\AutoCAD\Etransmit.
**How to apply:** build output stays in bin\; report the path. Build configuration is **Release** (user request 2026-12-05): `dotnet build -c Release` → `bin\<version>\Release\MscTool.dll` (e.g. bin\2025\Release, bin\2027\Release) and `bin\AcadEtransmit\Release\`. Not Debug. This is only the bin\ output, not the installer/`release\` packaging (that still needs explicit approval). Related: [[no-unapproved-code-or-build]], [[dwg-etransmit-addin-spec]].
