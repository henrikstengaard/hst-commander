; Inno Setup script for a published Hst Commander app, e.g.:
; iscc /DApp=tui /DVersion=0.1.29 /DArch=x64 /DSourceDir=publish /DOutputDir=dist /DOutputName=hst-commander.tui.win-x64.setup setup.iss
; App is tui or gui, Arch is x64, x86 or arm64.

#if App == "gui"
  #define AppName "Hst Commander"
  #define AppExeName "hst.commander.gui.exe"
  #define AppGuid "{{EBDEF06C-5D7E-4070-B906-9CD81B5A7156}"
#elif App == "tui"
  #define AppName "Hst Commander TUI"
  #define AppExeName "hst.commander.exe"
  #define AppGuid "{{0F6C836F-E74A-46FA-AF37-6521C23845D9}"
#else
  #error App must be tui or gui
#endif

[Setup]
AppId={#AppGuid}
AppName={#AppName}
AppVersion={#Version}
AppVerName={#AppName} v{#Version}
AppPublisher=Henrik Nørfjand Stengaard
AppPublisherURL=https://github.com/henrikstengaard/hst-commander
VersionInfoVersion={#Version}
DefaultDirName={autopf}\{#AppName}
DefaultGroupName={#AppName}
DisableProgramGroupPage=yes
PrivilegesRequiredOverridesAllowed=dialog
OutputDir={#OutputDir}
OutputBaseFilename={#OutputName}
SetupIconFile=..\..\icon\hst-commander.ico
UninstallDisplayIcon={app}\{#AppExeName}
Compression=lzma2
SolidCompression=yes
WizardStyle=modern
#if Arch == "x64"
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
#elif Arch == "arm64"
ArchitecturesAllowed=arm64
ArchitecturesInstallIn64BitMode=arm64
#endif
#if App == "tui"
; the TUI's [Code] and shortcuts only use {localappdata} in a per-user install (see below)
UsedUserAreasWarning=no
#endif

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"; Flags: unchecked

[Files]
Source: "{#SourceDir}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs

#if App == "tui"
; The TUI shows true color in Windows Terminal but only 16 colors in the classic console, so it gets a Windows
; Terminal profile (a fragment, written in [Code]) and, in a per-user install with Windows Terminal installed, shortcuts
; opening it there. Windows Terminal's wt.exe is an app execution alias of the user, not valid for other users, so an
; install for all users keeps the shortcuts to the exe (Windows Terminal as the default terminal still shows it).
; The shortcuts pass the exe instead of the profile, which a running Windows Terminal doesn't know until it's restarted.
; The profile's guid is also in src\install\install.ps1.
#define TerminalProfileId "218ceaaa-0020-45c9-ac22-fcd32ba69a35"
#define WtExe "{localappdata}\Microsoft\WindowsApps\wt.exe"

[Icons]
Name: "{autoprograms}\{#AppName}"; Filename: "{#WtExe}"; Parameters: "new-tab --title ""Hst Commander"" --suppressApplicationTitle -d ""{%USERPROFILE}"" ""{app}\{#AppExeName}"""; WorkingDir: "{%USERPROFILE}"; IconFilename: "{app}\{#AppExeName}"; Check: UseWindowsTerminal
Name: "{autodesktop}\{#AppName}"; Filename: "{#WtExe}"; Parameters: "new-tab --title ""Hst Commander"" --suppressApplicationTitle -d ""{%USERPROFILE}"" ""{app}\{#AppExeName}"""; WorkingDir: "{%USERPROFILE}"; IconFilename: "{app}\{#AppExeName}"; Tasks: desktopicon; Check: UseWindowsTerminal
Name: "{autoprograms}\{#AppName}"; Filename: "{app}\{#AppExeName}"; Check: not UseWindowsTerminal
Name: "{autodesktop}\{#AppName}"; Filename: "{app}\{#AppExeName}"; Tasks: desktopicon; Check: not UseWindowsTerminal

[Run]
Filename: "{#WtExe}"; Parameters: "new-tab --title ""Hst Commander"" --suppressApplicationTitle -d ""{%USERPROFILE}"" ""{app}\{#AppExeName}"""; Description: "{cm:LaunchProgram,{#AppName}}"; Flags: nowait postinstall skipifsilent; Check: UseWindowsTerminal
Filename: "{app}\{#AppExeName}"; Description: "{cm:LaunchProgram,{#AppName}}"; Flags: nowait postinstall skipifsilent; Check: not UseWindowsTerminal

[Code]
function UseWindowsTerminal: Boolean;
begin
  Result := (not IsAdminInstallMode) and FileExists(ExpandConstant('{#WtExe}'));
end;

function TerminalFragmentDir: String;
begin
  if IsAdminInstallMode then
    Result := ExpandConstant('{commonappdata}')
  else
    Result := ExpandConstant('{localappdata}');
  Result := Result + '\Microsoft\Windows Terminal\Fragments\Hst Commander';
end;

function JsonString(Value: String): String;
begin
  StringChangeEx(Value, '\', '\\', True);
  StringChangeEx(Value, '"', '\"', True);
  Result := '"' + Value + '"';
end;

procedure CurStepChanged(CurStep: TSetupStep);
var
  Exe, Json: String;
begin
  if CurStep = ssPostInstall then
  begin
    Exe := ExpandConstant('{app}\{#AppExeName}');
    Json := '{' + #13#10 +
      '  "profiles": [' + #13#10 +
      '    {' + #13#10 +
      '      "guid": "{{#TerminalProfileId}}",' + #13#10 +
      '      "name": "Hst Commander",' + #13#10 +
      '      "commandline": ' + JsonString('"' + Exe + '"') + ',' + #13#10 +
      '      "icon": ' + JsonString(Exe) + ',' + #13#10 +
      '      "startingDirectory": "%USERPROFILE%",' + #13#10 +
      '      "tabTitle": "Hst Commander",' + #13#10 +
      '      "suppressApplicationTitle": true' + #13#10 +
      '    }' + #13#10 +
      '  ]' + #13#10 +
      '}' + #13#10;
    if not ForceDirectories(TerminalFragmentDir) or
      not SaveStringToFile(TerminalFragmentDir + '\hst-commander.json', Json, False) then
      Log('The Windows Terminal profile couldn''t be written');
  end;
end;

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
begin
  if CurUninstallStep = usPostUninstall then
    DelTree(TerminalFragmentDir, True, True, True);
end;
#else
[Icons]
Name: "{autoprograms}\{#AppName}"; Filename: "{app}\{#AppExeName}"
Name: "{autodesktop}\{#AppName}"; Filename: "{app}\{#AppExeName}"; Tasks: desktopicon

[Run]
Filename: "{app}\{#AppExeName}"; Description: "{cm:LaunchProgram,{#AppName}}"; Flags: nowait postinstall skipifsilent
#endif
