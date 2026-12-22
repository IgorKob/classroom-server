#define AppName "Classroom Server"
#define AppVersion "1.0.0"
#define AppPublisher "IgorKob"

[Setup]
AppId={{B5A94645-4C74-4D84-8F9D-7B4E7D87C742}
AppName={#AppName}
AppVersion={#AppVersion}
AppVerName={#AppName} {#AppVersion}
AppPublisher={#AppPublisher}
DefaultDirName={localappdata}\Programs\Classroom Server
DefaultGroupName=Classroom Server
DisableProgramGroupPage=yes
PrivilegesRequired=lowest
OutputDir=..\..\dist
OutputBaseFilename=ClassroomServerSetup-{#AppVersion}
Compression=lzma2/max
SolidCompression=yes
WizardStyle=modern
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
MinVersion=10.0.17763
UninstallDisplayIcon={app}\Classroom.Host.exe
VersionInfoVersion=1.0.0.0
VersionInfoProductName={#AppName}
VersionInfoCompany={#AppPublisher}
VersionInfoDescription=Classroom Server installer

[Languages]
Name: "russian"; MessagesFile: "compiler:Languages\Russian.isl"
Name: "english"; MessagesFile: "compiler:Default.isl"

[Tasks]
Name: "desktopicon"; Description: "Создать ярлык на рабочем столе"; GroupDescription: "Дополнительно:"; Flags: unchecked

[Files]
Source: "..\..\artifacts\windows-payload\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
Name: "{group}\Classroom Server"; Filename: "{app}\run.cmd"; WorkingDir: "{app}"; IconFilename: "{app}\Classroom.Host.exe"
Name: "{group}\Макет интерфейса"; Filename: "{app}\docs\ui-preview.html"
Name: "{group}\README"; Filename: "{app}\README.md"
Name: "{autodesktop}\Classroom Server"; Filename: "{app}\run.cmd"; WorkingDir: "{app}"; IconFilename: "{app}\Classroom.Host.exe"; Tasks: desktopicon

[Run]
Filename: "{app}\run.cmd"; Description: "Запустить Classroom Server"; Flags: postinstall nowait skipifsilent shellexec
