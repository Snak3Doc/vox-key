; VoxKey installer (spec §10 step 27).
;
; Per-user install, so no admin rights and no UAC prompt. The GPU is checked before
; anything is copied, because the app refuses to run without an NVIDIA card anyway.
;
; Build the payload first:
;   dotnet publish src/VoxKey.App -c Release -r win-x64 --self-contained false -o publish
;   dotnet publish tools/VoxKey.GpuCheck -c Release -r win-x64 --self-contained false -o publish/gpucheck
; then compile this script with Inno Setup 6.

#define AppName "VoxKey"
#define AppVersion "1.0.1"
#define AppPublisher "VoxKey"
#define AppExeName "VoxKey.exe"

[Setup]
AppId={{9B2F4C5E-7A61-4D3B-9E88-2C1A6F0D5B47}
AppName={#AppName}
AppVersion={#AppVersion}
AppPublisher={#AppPublisher}
DefaultDirName={localappdata}\Programs\{#AppName}
DefaultGroupName={#AppName}
DisableProgramGroupPage=yes
DisableDirPage=yes
PrivilegesRequired=lowest
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
OutputBaseFilename=VoxKey-{#AppVersion}-setup
Compression=lzma2/max
SolidCompression=yes
WizardStyle=modern
UninstallDisplayIcon={app}\{#AppExeName}
; Unsigned: friends will see SmartScreen's "More info -> Run anyway" once.

[Languages]
Name: "english"; MessagesFile: "compiler:Default.isl"

[Files]
Source: "..\publish\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs; Excludes: "gpucheck\*,*\cublas64_13.dll,*\cublasLt64_13.dll"
Source: "..\THIRD-PARTY-NOTICES.txt"; DestDir: "{app}"; Flags: ignoreversion
; Run from a temp copy so the check can happen before anything is installed.
Source: "..\publish\gpucheck\GpuCheck.exe"; DestDir: "{tmp}"; Flags: dontcopy
; cuBLAS is NOT bundled: it is 523 MB that NVIDIA redistributes separately, and VoxKey
; downloads it on first run alongside the speech models, verified and resumable. That keeps
; this installer small enough to share, and a machine that cannot use the GPU never fetches
; it. See docs\MODELS.md.
; Drop the sherpa-onnx CUDA natives in here to use the GPU for speech-to-text.
; See docs\MODELS.md. The app falls back to the CPU build when this folder is empty.
; Source: "..\native-cuda\*"; DestDir: "{app}\native-cuda"; Flags: ignoreversion

[Icons]
Name: "{group}\{#AppName}"; Filename: "{app}\{#AppExeName}"
Name: "{group}\Uninstall {#AppName}"; Filename: "{uninstallexe}"

[Run]
Filename: "{app}\{#AppExeName}"; Description: "Launch {#AppName}"; Flags: nowait postinstall skipifsilent

[UninstallDelete]
; Settings, logs and the downloaded CUDA runtime go with the app. The speech models are
; large and the user is asked about them separately, in CurUninstallStepChanged.
Type: filesandordirs; Name: "{userappdata}\{#AppName}"
Type: filesandordirs; Name: "{localappdata}\{#AppName}\logs"
Type: filesandordirs; Name: "{localappdata}\{#AppName}\runtime"

[Code]
var
  GpuCheckPassed: Boolean;

{ Runs the bundled NVML probe before installing. Exit codes: 0 = ready,
  1 = no usable NVIDIA GPU, 2 = usable but under the 6 GB bar for AI cleanup. }
function CheckGpu(): Boolean;
var
  ResultCode: Integer;
begin
  ExtractTemporaryFile('GpuCheck.exe');

  if not Exec(ExpandConstant('{tmp}\GpuCheck.exe'), '', '', SW_HIDE, ewWaitUntilTerminated, ResultCode) then
  begin
    MsgBox('The graphics card check could not be run. VoxKey needs an NVIDIA GPU with a CUDA 12 driver.',
           mbError, MB_OK);
    Result := False;
    exit;
  end;

  if ResultCode = 1 then
  begin
    MsgBox('VoxKey needs an NVIDIA GPU with a CUDA 12 driver, and none was found on this PC.' + #13#10#13#10 +
           'If you do have an NVIDIA card, updating to the latest driver from nvidia.com usually fixes this.',
           mbCriticalError, MB_OK);
    Result := False;
    exit;
  end;

  if ResultCode = 2 then
  begin
    Result := MsgBox('This GPU has less than 6 GB of VRAM, so the AI cleanup pass will be turned off. ' +
                     'Dictation and filler-word removal will still work.' + #13#10#13#10 +
                     'Install anyway?', mbConfirmation, MB_YESNO) = IDYES;
    exit;
  end;

  Result := True;
end;

function InitializeSetup(): Boolean;
begin
  GpuCheckPassed := CheckGpu();
  Result := GpuCheckPassed;
end;

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
var
  ModelsPath: String;
begin
  if CurUninstallStep <> usPostUninstall then
    exit;

  ModelsPath := ExpandConstant('{localappdata}\{#AppName}\models');
  if not DirExists(ModelsPath) then
    exit;

  if MsgBox('Also delete the downloaded speech models (about 3.4 GB)?' + #13#10#13#10 +
            'Keep them if you plan to reinstall VoxKey.', mbConfirmation, MB_YESNO) = IDYES then
    DelTree(ModelsPath, True, True, True);
end;
