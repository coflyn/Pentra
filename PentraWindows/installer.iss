; Inno Setup script for Pentra on Windows.
; Build steps:
;   1. dotnet publish -c Release -r win-x64 --self-contained -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -o publish
;   2. Open this file in Inno Setup 6 and press Compile. The installer is written to Output\.

; The version comes from the published exe, so the .csproj stays the only place it is set.
#define AppVersion GetVersionNumbersString("publish\Pentra.exe")

[Setup]
; Never change AppId: Windows uses it to recognise upgrades and uninstalls.
AppId={{098BE7ED-32E6-4162-AFCD-A3980EC1948B}
AppName=Pentra
AppVersion={#AppVersion}
AppPublisher=Coflyn
AppPublisherURL=https://github.com/coflyn/Pentra
DefaultDirName={autopf}\Pentra
DisableProgramGroupPage=yes
; Installs for the current user only, so no administrator prompt.
PrivilegesRequired=lowest
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
OutputBaseFilename=PentraSetup-{#AppVersion}
SetupIconFile=pentra.ico
UninstallDisplayIcon={app}\Pentra.exe
Compression=lzma2
SolidCompression=yes
WizardStyle=modern
; Closes a running copy before an upgrade replaces its files.
CloseApplications=force

[Tasks]
Name: desktopicon; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"; Flags: unchecked

[Files]
Source: "publish\Pentra.exe"; DestDir: "{app}"; Flags: ignoreversion

[Icons]
Name: "{autoprograms}\Pentra"; Filename: "{app}\Pentra.exe"
Name: "{autodesktop}\Pentra"; Filename: "{app}\Pentra.exe"; Tasks: desktopicon

[Run]
Filename: "{app}\Pentra.exe"; Description: "{cm:LaunchProgram,Pentra}"; Flags: nowait postinstall skipifsilent

[UninstallRun]
; Quit cleanly first, so the normal desktop wallpaper comes back.
Filename: "{app}\Pentra.exe"; Parameters: "--quit"; Flags: runhidden waituntilterminated; RunOnceId: "QuitPentra"
; Remove the "Start with Windows" entry the app may have written.
Filename: "{sys}\reg.exe"; Parameters: "delete HKCU\Software\Microsoft\Windows\CurrentVersion\Run /v Pentra /f"; Flags: runhidden; RunOnceId: "RemoveStartup"
