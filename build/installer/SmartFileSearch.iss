#ifndef AppVersion
  #error AppVersion must be supplied by publish.ps1
#endif
[Setup]
AppId={{243657D9-8D41-4DE8-9D8F-E8616EE7E957}
AppName=Smart File Search
AppVersion={#AppVersion}
DefaultDirName={autopf}\Smart File Search
PrivilegesRequired=lowest
PrivilegesRequiredOverridesAllowed=dialog commandline
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
UninstallDisplayIcon={app}\SmartFileSearch.Desktop.exe
OutputDir=..\..\artifacts\installer
OutputBaseFilename=SmartFileSearch-{#AppVersion}-win-x64
Compression=lzma2/fast
SolidCompression=yes
WizardStyle=modern
DisableProgramGroupPage=yes

[Languages]
Name: "en"; MessagesFile: "compiler:Default.isl"
Name: "ru"; MessagesFile: "compiler:Languages\Russian.isl"

[CustomMessages]
en.Models=Install models
ru.Models=Установка моделей
en.Download=Download models (≈ 3.7 GB)
ru.Download=Скачать модели (≈ 3,7 ГБ)
en.RemoveData=Delete the current user's downloaded models and search indexes? This cannot be undone.
ru.RemoveData=Удалить скачанные модели и поисковые индексы текущего пользователя? Это действие необратимо.

[Files]
Source: "..\..\artifacts\publish\win-x64\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
Name: "{autoprograms}\Smart File Search\Smart File Search"; Filename: "{app}\SmartFileSearch.Desktop.exe"
Name: "{autoprograms}\Smart File Search\{cm:Models}"; Filename: "{app}\SmartFileSearch.ModelSetup.exe"

[Run]
Filename: "{app}\SmartFileSearch.ModelSetup.exe"; Description: "{cm:Download}"; Flags: postinstall nowait skipifsilent runasoriginaluser

[Code]
procedure CurUninstallStepChanged(Step: TUninstallStep);
var
  Root: String;
begin
  if (Step = usPostUninstall) and not UninstallSilent then
  begin
    Root := ExpandConstant('{localappdata}\SmartFileSearch\');
    if MsgBox(ExpandConstant('{cm:RemoveData}'), mbConfirmation, MB_YESNO or MB_DEFBUTTON2) = IDYES then
    begin
      DelTree(Root + 'models', True, True, True);
      DelTree(Root + 'indexes', True, True, True);
    end;
  end;
end;
