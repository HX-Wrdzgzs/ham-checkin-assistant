; HAM 点名助手 · Inno Setup 6
; 每用户安装（无需管理员），保留 %LOCALAPPDATA%\HAM点名助手 数据；
; 自更新仍由应用下载 HAM.exe；本 setup 只负责首次安装/修复。

#define AppName "HAM 点名助手"
#define AppVersion "1.0.22"
#define AppPublisher "木东科技"
#define AppExeName "HAM点名助手.exe"
#define SourceExe "..\release\native-publish\HAM点名助手.exe"

[Setup]
AppId={{9F3C2B7A-4E1D-4A8B-9C2E-7D5A1B3C6E8F}
AppName={#AppName}
AppVersion={#AppVersion}
AppVerName={#AppName} {#AppVersion}
AppPublisher={#AppPublisher}
VersionInfoVersion=1.0.22.0
DefaultDirName={localappdata}\Programs\HAM点名助手
DefaultGroupName=HAM点名助手
DisableProgramGroupPage=yes
PrivilegesRequired=lowest
OutputDir=..\release
OutputBaseFilename=HAM-Setup
Compression=lzma2/fast
SolidCompression=yes
WizardStyle=modern
UninstallDisplayIcon={app}\{#AppExeName}
SetupIconFile=..\native\src\HamCheckin.Native.App\Assets\logo-icon.ico
ArchitecturesInstallIn64BitMode=x64compatible
ArchitecturesAllowed=x64compatible

[Languages]
Name: "chinesesimplified"; MessagesFile: "ChineseSimplified.isl"

[Tasks]
Name: "desktopicon"; Description: "创建桌面快捷方式"; GroupDescription: "附加任务："; Flags: unchecked

[Files]
Source: "{#SourceExe}"; DestDir: "{app}"; Flags: ignoreversion
Source: "tips.zh-CN.txt"; DestDir: "{tmp}"; Flags: dontcopy
Source: "..\legal\LICENSE.txt"; DestDir: "{app}\legal"; Flags: ignoreversion
Source: "..\legal\README.md"; DestDir: "{app}\legal"; Flags: ignoreversion
Source: "..\legal\THIRD-PARTY-NOTICES.md"; DestDir: "{app}\legal"; Flags: ignoreversion
; 许可签名与验签公钥：签名完成后文件才存在，缺失时自动跳过，不阻塞编译。
Source: "..\legal\LICENSE.txt.asc"; DestDir: "{app}\legal"; Flags: ignoreversion skipifsourcedoesntexist
Source: "..\legal\LICENSE-signing-pubkey.asc"; DestDir: "{app}\legal"; Flags: ignoreversion skipifsourcedoesntexist

[Icons]
Name: "{userprograms}\HAM点名助手"; Filename: "{app}\{#AppExeName}"
Name: "{userdesktop}\HAM点名助手"; Filename: "{app}\{#AppExeName}"; Tasks: desktopicon

[Run]
Filename: "{app}\{#AppExeName}"; Description: "启动 HAM 点名助手"; Flags: nowait postinstall skipifsilent

[Code]
function SetTimer(hWnd: HWND; nIDEvent: UINT_PTR; uElapse: UINT; lpTimerFunc: LongWord): UINT_PTR;
  external 'SetTimer@user32.dll stdcall';
function KillTimer(hWnd: HWND; uIDEvent: UINT_PTR): Boolean;
  external 'KillTimer@user32.dll stdcall';

var
  TipsPage: TWizardPage;
  TipLabel: TNewStaticText;
  TipProgress: TNewProgressBar;
  TipTimerId: UINT_PTR;
  Tips: TArrayOfString;
  TipIndex: Integer;
  TipTicks: Integer;

procedure LoadTips;
var
  Lines: TArrayOfString;
  I: Integer;
begin
  SetArrayLength(Tips, 0);
  ExtractTemporaryFile('tips.zh-CN.txt');
  if LoadStringsFromFile(ExpandConstant('{tmp}\tips.zh-CN.txt'), Lines) then
  begin
    for I := 0 to GetArrayLength(Lines) - 1 do
    begin
      if Copy(Lines[I], 1, 2) = '- ' then
      begin
        SetArrayLength(Tips, GetArrayLength(Tips) + 1);
        Tips[GetArrayLength(Tips) - 1] := Copy(Lines[I], 3, Length(Lines[I]) - 2);
      end;
    end;
  end;
  if GetArrayLength(Tips) = 0 then
  begin
    SetArrayLength(Tips, 1);
    Tips[0] := '安装程序正在尝试理解开发者留下的代码。';
  end;
  TipIndex := 0;
  TipTicks := 0;
end;

procedure UpdateTip;
begin
  TipLabel.Caption := Tips[TipIndex];
  TipIndex := (TipIndex + 1) mod GetArrayLength(Tips);
  TipTicks := TipTicks + 1;
  if TipTicks <= 30 then
    TipProgress.Position := TipTicks * 3
  else
    TipProgress.Position := 90 + (TipTicks mod 10);
end;

procedure KillTipTimer;
begin
  if TipTimerId <> 0 then
  begin
    KillTimer(0, TipTimerId);
    TipTimerId := 0;
  end;
end;

procedure TipsTimerProc(hwnd: HWND; uMsg: UINT; idEvent: UINT_PTR; dwTime: DWORD);
begin
  UpdateTip;
end;

procedure CurPageChanged(CurPageID: Integer);
begin
  if CurPageID = TipsPage.ID then
  begin
    WizardForm.BackButton.Visible := False;
    WizardForm.NextButton.Caption := '开始安装';
    if TipTimerId = 0 then
      TipTimerId := SetTimer(0, 0, 2800, CreateCallback(@TipsTimerProc));
  end
  else
    KillTipTimer;
end;

function ShouldSkipPage(PageID: Integer): Boolean;
begin
  Result := PageID = wpReady;
end;

function NextButtonClick(CurPageID: Integer): Boolean;
begin
  if CurPageID = TipsPage.ID then
    KillTipTimer;
  Result := True;
end;

procedure CancelButtonClick(CurPageID: Integer; var Cancel, Confirm: Boolean);
begin
  KillTipTimer;
end;

procedure InitializeWizard;
begin
  TipsPage := CreateCustomPage(wpSelectDir,
    '安装加载 · 木东科技 震撼人心',
    '请勿催促进度条，它已经尽力了。');
  TipLabel := TNewStaticText.Create(TipsPage);
  TipLabel.Parent := TipsPage.Surface;
  TipLabel.Left := 0;
  TipLabel.Top := ScaleY(24);
  TipLabel.Width := TipsPage.SurfaceWidth;
  TipLabel.Height := ScaleY(110);
  TipLabel.AutoSize := False;
  TipLabel.WordWrap := True;
  TipLabel.Font.Name := 'Microsoft YaHei UI';
  TipLabel.Font.Size := 12;
  TipLabel.Font.Style := [fsBold];

  TipProgress := TNewProgressBar.Create(TipsPage);
  TipProgress.Parent := TipsPage.Surface;
  TipProgress.Left := 0;
  TipProgress.Top := TipLabel.Top + TipLabel.Height + ScaleY(12);
  TipProgress.Width := TipsPage.SurfaceWidth;
  TipProgress.Height := ScaleY(14);
  TipProgress.Min := 0;
  TipProgress.Max := 100;
  TipProgress.Position := 0;

  LoadTips;
  UpdateTip;
end;

procedure DeinitializeSetup;
begin
  KillTipTimer;
end;
