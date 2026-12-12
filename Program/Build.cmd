@echo off
setlocal DisableDelayedExpansion
cd /d "%~dp0"

set "CSC=%WINDIR%\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
if not exist "%CSC%" set "CSC=%WINDIR%\Microsoft.NET\Framework\v4.0.30319\csc.exe"
if not exist "%CSC%" (
 echo .NET Framework C# compiler not found.
 exit /b 1
)

if /I "%~1"=="diagnostics" goto diagnostics
rem The updater and Sandbox call Build.cmd without arguments (forced build).
rem Only Start.cmd asks to reuse a verified executable. A build receipt binds
rem the exact compiler inputs and executable bytes; timestamps are not trusted.
set "DS_BUILD_MODE=force"
if /I "%~1"=="cached" set "DS_BUILD_MODE=cached"
"%SystemRoot%\System32\WindowsPowerShell\v1.0\powershell.exe" -NoLogo -NoProfile -NonInteractive -Command "$ErrorActionPreference='Stop'; [Environment]::CurrentDirectory=(Get-Location).Path; $inputs=@('Source\Host.cs','Source\DesktopPreferences.cs','Source\SystemServices.cs','Source\DesktopSurface.cs','Source\SnowOverlay.cs','Source\FrameTelemetry.cs','Source\TaskbarAutoHide.cs','Source\TaskbarGuard.cs','Source\WindowsActions.cs','Source\RunningTaskStrip.cs','Source\TaskbarWorkArea.cs','Source\TaskbarPreview.cs','Source\TaskbarHotkeys.cs'); $sha=[Security.Cryptography.SHA256]::Create(); function Digest([string]$p){ [Convert]::ToBase64String($sha.ComputeHash([IO.File]::ReadAllBytes($p))) }; function Fingerprint { ((@('Build.cmd')+$inputs) | ForEach-Object { Digest $_ }) -join ';' }; $before=Fingerprint; $exe='DesktopScenes.exe'; $receipt='DesktopScenes.build.txt'; if($env:DS_BUILD_MODE -eq 'cached' -and [IO.File]::Exists($exe) -and [IO.File]::Exists($receipt)){ try { if([IO.File]::ReadAllText($receipt) -ceq ($before+';'+(Digest $exe))){ Write-Output 'Using verified local build.'; exit 0 } } catch {} }; Write-Output 'Building DesktopScenes locally...'; $temp=Join-Path (Get-Location).Path ('.build-' + [Guid]::NewGuid().ToString('N')); [IO.Directory]::CreateDirectory($temp) | Out-Null; try { $target=Join-Path $temp 'DesktopScenes.exe'; & $env:CSC '/nologo' '/target:winexe' '/platform:anycpu' '/optimize+' '/codepage:65001' ('/out:'+$target) '/reference:System.dll' '/reference:System.Core.dll' '/reference:System.Windows.Forms.dll' '/reference:System.Drawing.dll' '/reference:System.Web.Extensions.dll' $inputs; if($LASTEXITCODE -ne 0){ exit 1 }; if((Fingerprint) -cne $before){ throw 'Build inputs changed during compilation; retry the build.' }; $stamp=Join-Path $temp 'receipt.txt'; [IO.File]::WriteAllText($stamp,$before+';'+(Digest $target)); if([IO.File]::Exists($exe)){ [IO.File]::Replace($target,$exe,(Join-Path $temp 'previous.exe')) }else{ [IO.File]::Move($target,$exe) }; if([IO.File]::Exists($receipt)){ [IO.File]::Replace($stamp,$receipt,(Join-Path $temp 'previous.txt')) }else{ [IO.File]::Move($stamp,$receipt) }; Write-Output 'Build finished.'; exit 0 }catch{ [Console]::Error.WriteLine($_.Exception.Message); exit 1 }finally{ Remove-Item -LiteralPath $temp -Recurse -Force -ErrorAction SilentlyContinue }"
exit /b %ERRORLEVEL%
:diagnostics
"%CSC%" /nologo /target:exe /platform:anycpu /optimize+ /codepage:65001 /out:"DesktopScenesDiagnostics.new.exe" /reference:System.dll /reference:System.Core.dll /reference:System.Windows.Forms.dll /reference:System.Drawing.dll /reference:System.Web.Extensions.dll "Source\Diagnostics.cs"
if errorlevel 1 exit /b 1
move /Y "DesktopScenesDiagnostics.new.exe" "DesktopScenesDiagnostics.exe" >nul
exit /b %ERRORLEVEL%
