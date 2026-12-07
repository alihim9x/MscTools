---
name: dwg-etransmit-addin-spec
description: "Agreed requirements for the Revit \"export DWG + eTransmit per sheet\" feature (in spike phase, not yet approved for MscTools code)"
metadata:
  node_type: memory
  type: project
  originSessionId: 0188a109-616e-4a4e-8803-4359686f6672
  modified: 2026-12-05T10:57:37.481Z
---

Feature requested 2026-12-05: Revit 2025+ exports sheets to DWG (user picks an existing DWG export setup), then runs a real AutoCAD eTransmit per sheet. Supported AutoCAD: **2025 and later only** (user narrowed scope 2026-12-05) → one .NET 8 DLL for the AutoCAD side.

- eTransmit options the addin sets itself: Send e-mail OFF, plotter 'none' OFF, Bind xrefs ON (type Bind, not Insert), Purge ON, include fonts / material textures / data links / photometric web ON, unloaded refs OFF.
- Output: one .zip per sheet, all files flat in one folder (dwg, transmittal report .txt, ttf/shx/acad.fmp, images).
- Zip file name: user-customisable from sheet + project parameters, like DiRoots ProSheets. Decided 2026-12-05: ProSheets-style **Profiles saved per project** (profile = Custom File Name parts with prefix/suffix/separator + Output Folder; NOT export setup / AutoCAD choice). 💾 Save ≠ ⬆ Export (export/import only for sharing). "Custom File Name" column header is a button opening the editor (live search over all sheet+project params). All UI text in English.
- Chosen direction: own AutoCAD .NET DLL using the Transmittal COM API (Transmittal.TransmittalOperation.19 / AcETransmit20.tlb), run headless in accoreconsole; zip made by us (API has no zip).

Spike results (2026-12-05, scratchpad only, AutoCAD 2027 accoreconsole):
- Works; output on real sheet BL4676-...-2097 matched the user's own eTransmit zip (same fonts, 9 images, report).
- BindType alone does NOT bind; pre-bind with Database.BindXrefs. User exports with "Export views on sheets and links as external references" unchecked → normally no xrefs; keep bind as safety net (only save if xrefs found).
- AutoCAD-side DLL must sit in a Trusted Location (SECURELOAD); do not disable SECURELOAD.
- User opened the DWG from the spike zip in AutoCAD 2026-12-05: images display OK → spike accepted.
- net8 build: NuGet AutoCAD.NET.Core **25.0.0** (25.0.2 is mislabelled net10). net8 DLL runs fine on AutoCAD 2027 (.NET 10).

Implementation (approved 2026-12-05, option C storage = per-project JSON in %APPDATA%\MscTools\EtransmitExport\Projects + export/import file):
- Files: AcadEtransmit\ (worker, command MSCTOOLS_ETRANSMIT, job via env MSCTOOLS_ETX_JOB), Models\EtransmitJob.cs (shared), Models\EtransmitExportSettings.cs, Models\EtransmitSheetRow.cs, Services\EtransmitExportService.cs, Views\EtransmitExportWindow.xaml(.cs), EtransmitExportCommand.cs, App.cs "Export" panel, .iss entry. WPF installer (Installer\MainWindow) NOT yet updated for the worker DLL.
- Worker deployed to %APPDATA%\MscTools\AutoCAD\Etransmit (must be in AutoCAD Trusted Locations). %APPDATA%\Autodesk\ApplicationPlugins is NOT implicitly trusted for NETLOAD in accoreconsole (tested).
- accoreconsole (AutoCAD 2027) uses profile ACAD-A101 <<Unnamed Profile>>; a trusted path added in Civil 3D's profile won't apply. accoreconsole always runs with FILEDIA=0 (not persisted).

Trust option A tested OK 2026-12-05 (user approved test only, not yet implemented): copy user's current profile (reg copy) to a dedicated profile "MscTools_Etransmit" under HKCU\...\R26.0\<CurVer product>\Profiles, set its Variables\TRUSTEDPATHS to the worker folder, run `accoreconsole /p MscTools_Etransmit`. Works (control without /p blocked). SIDE EFFECT: /p sets Profiles\(default) (AutoCAD's current profile) to the dedicated profile → must save and restore it after each run. Only other change: LastRunTime.

**Why:** user needs a true eTransmit package (fonts, images), not just xref-free DWG.
**How to apply:** follow [[no-unapproved-code-or-build]]; spike lives in the scratchpad only until user approves implementation in MscTools.
