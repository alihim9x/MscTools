; ==============================================================================
; Inno Setup 7 Script for MscTools (Autodesk Revit 2025, 2026, 2027)
; ==============================================================================

#define MyAppName "MscTools"
#define MyAppVersion "1.0.0"
#define MyAppPublisher "Royal HaskoningDHV"
#define MyAppURL "https://www.royalhaskoningdhv.com"

[Setup]
AppId={{9E819543-A79F-4418-8A33-911855CD9691}
AppName={#MyAppName}
AppVersion={#MyAppVersion}
AppPublisher={#MyAppPublisher}
AppPublisherURL={#MyAppURL}
AppSupportURL={#MyAppURL}
AppUpdatesURL={#MyAppURL}
DefaultDirName={userappdata}\MscTools\Addins
DisableDirPage=yes
DefaultGroupName={#MyAppName}
DisableProgramGroupPage=yes
PrivilegesRequired=lowest
OutputDir=..\release
OutputBaseFilename=MscTools_Setup
Compression=lzma2/max
SolidCompression=yes
WizardStyle=modern
UninstallDisplayName={#MyAppName} for Autodesk Revit
UninstallFilesDir={userappdata}\MscTools\Uninstall

[Languages]
Name: "english"; MessagesFile: "compiler:Default.isl"

[Components]
Name: "revit2025"; Description: "Autodesk Revit 2025 (.NET 10 Core)"; Types: full compact custom; Flags: checkablealone
Name: "revit2026"; Description: "Autodesk Revit 2026 (.NET 10 Core)"; Types: full compact custom; Flags: checkablealone
Name: "revit2027"; Description: "Autodesk Revit 2027 (.NET 10 Core)"; Types: full compact custom; Flags: checkablealone

[Files]
; --- Revit 2025 Payload ---
Source: "..\bin\2025\Release\MscTool.dll"; DestDir: "{userappdata}\MscTools\Addins\Revit2025"; Components: revit2025; Flags: ignoreversion
Source: "..\Resources\Icons\*.png"; DestDir: "{userappdata}\MscTools\Addins\Revit2025\Resources\Icons"; Components: revit2025; Flags: ignoreversion recursesubdirs createallsubdirs

; --- Revit 2026 Payload ---
Source: "..\bin\2025\Release\MscTool.dll"; DestDir: "{userappdata}\MscTools\Addins\Revit2026"; Components: revit2026; Flags: ignoreversion
Source: "..\Resources\Icons\*.png"; DestDir: "{userappdata}\MscTools\Addins\Revit2026\Resources\Icons"; Components: revit2026; Flags: ignoreversion recursesubdirs createallsubdirs

; --- Revit 2027 Payload ---
Source: "..\bin\2027\Release\MscTool.dll"; DestDir: "{userappdata}\MscTools\Addins\Revit2027"; Components: revit2027; Flags: ignoreversion
Source: "..\Resources\Icons\*.png"; DestDir: "{userappdata}\MscTools\Addins\Revit2027\Resources\Icons"; Components: revit2027; Flags: ignoreversion recursesubdirs createallsubdirs

; --- eTransmit DLL running inside AutoCAD 2025+ (Export DWG + eTransmit) ---
; No Trusted Location needed: the add-in trusts this folder in its own AutoCAD profile "MscTools_Etransmit".
Source: "..\bin\AcadEtransmit\Release\MscTools.AcadEtransmit.dll"; DestDir: "{userappdata}\MscTools\AutoCAD\Etransmit"; Flags: ignoreversion

[Code]
// Windows API to quickly check for Revit window
function FindWindow(lpClassName, lpWindowName: String): HWND;
  external 'FindWindowW@user32.dll stdcall';

procedure CreateManifest(const Year: string; const Guid: string);
var
  TargetDir, ManifestPath, DllPath, Content: string;
begin
  TargetDir := ExpandConstant('{userappdata}\Autodesk\Revit\Addins\' + Year);
  ForceDirectories(TargetDir);
  ManifestPath := TargetDir + '\MscTool.addin';
  DllPath := ExpandConstant('{userappdata}\MscTools\Addins\Revit' + Year + '\MscTool.dll');

  // Clean old obsolete manifest if exists
  DeleteFile(TargetDir + '\ElementCoordinateExtractor.addin');

  Content := '<?xml version="1.0" encoding="utf-8"?>' + #13#10 +
             '<RevitAddIns>' + #13#10 +
             '  <AddIn Type="Application">' + #13#10 +
             '    <Name>MscTool</Name>' + #13#10 +
             '    <Assembly>' + DllPath + '</Assembly>' + #13#10 +
             '    <FullClassName>ElementCoordinateExtractor.App</FullClassName>' + #13#10 +
             '    <ClientId>' + Guid + '</ClientId>' + #13#10 +
             '    <VendorId>HASKONING</VendorId>' + #13#10 +
             '    <VendorDescription>Royal HaskoningDHV MscTool</VendorDescription>' + #13#10 +
             '  </AddIn>' + #13#10 +
             '</RevitAddIns>';

  SaveStringToFile(ManifestPath, Content, False);
end;

procedure RemoveManifest(const Year: string);
var
  ManifestPath: string;
begin
  ManifestPath := ExpandConstant('{userappdata}\Autodesk\Revit\Addins\' + Year + '\MscTool.addin');
  if FileExists(ManifestPath) then
    DeleteFile(ManifestPath);
end;

// Quick check if Revit process is running
function IsRevitProcessRunning(): Boolean;
var
  ResultCode: Integer;
begin
  // Fast query using tasklist without popup
  Result := Exec('cmd.exe', '/c tasklist /FI "IMAGENAME eq Revit.exe" | findstr /I "Revit.exe"', '', SW_HIDE, ewWaitUntilTerminated, ResultCode) and (ResultCode = 0);
end;

// Pre-check before install step
function PrepareToInstall(var NeedsRestart: Boolean): String;
var
  Waited: Integer;
begin
  Result := '';
  
  if IsRevitProcessRunning() then
  begin
    // Auto-wait up to 3 seconds in case Revit was just closed
    Waited := 0;
    while (Waited < 3000) and IsRevitProcessRunning() do
    begin
      Sleep(300);
      Waited := Waited + 300;
    end;

    if IsRevitProcessRunning() then
    begin
      MsgBox('Phát hiện Revit đang mở trên máy tính.' + #13#10#13#10 +
             'Vui lòng lưu công việc và đóng Revit trước khi tiếp tục cài đặt.',
             mbInformation, MB_OK);
      Result := 'Revit đang chạy. Vui lòng thử lại sau khi đã đóng Revit.';
    end;
  end;
end;

// Write manifests after files are extracted
procedure CurStepChanged(CurStep: TSetupStep);
begin
  if CurStep = ssPostInstall then
  begin
    if WizardIsComponentSelected('revit2025') then
      CreateManifest('2025', '9E819543-A79F-4418-8A33-911855CD9691');

    if WizardIsComponentSelected('revit2026') then
      CreateManifest('2026', '7B2284C1-3D5F-4E90-B812-421735BC9722');

    if WizardIsComponentSelected('revit2027') then
      CreateManifest('2027', '6D4C8299-FB76-476E-8041-A8165F329433');
  end;
end;

// Remove manifests on uninstall
procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
begin
  if CurUninstallStep = usPostUninstall then
  begin
    RemoveManifest('2025');
    RemoveManifest('2026');
    RemoveManifest('2027');
  end;
end;
