#ifndef ProductVersion
  #error Run build.ps1 to prepare the versioned manifest
#endif
[Setup]
AppId={{76EE37C6-E99C-4D23-B902-936B46B44B53}
AppName=RevitGAD for Revit 2026
AppVersion={#ProductVersion}
VersionInfoVersion={#ProductVersion}.0
VersionInfoTextVersion={#ProductVersion}
AppPublisher=Dmitriy Dobrovolskiy
PrivilegesRequired=lowest
ArchitecturesAllowed=x64compatible
DefaultDirName={localappdata}\Programs\RevitGAD
DisableDirPage=yes
DisableProgramGroupPage=yes
OutputDir=dist
OutputBaseFilename=RevitGADSetup
Compression=lzma2
SolidCompression=yes
CloseApplications=no
RestartApplications=no
[Files]
Source: "bin\Release\net8.0-windows\RevitGAD.dll"; DestDir: "{userappdata}\Autodesk\Revit\Addins\2026\RevitGAD\{#BuildFolder}"; Flags: ignoreversion
Source: "obj\installer\RevitGAD.addin"; DestDir: "{userappdata}\Autodesk\Revit\Addins\2026"; Flags: ignoreversion
Source: "README.md"; DestDir: "{app}"; Flags: ignoreversion
Source: "LICENSE"; DestDir: "{app}"; Flags: ignoreversion

