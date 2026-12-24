$ErrorActionPreference = 'Stop'
$dir = Split-Path -Parent $MyInvocation.MyCommand.Path
$csc = 'C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe'

$src = @(
  (Join-Path $dir 'TaskbarIconHelper.cs'),
  (Join-Path $dir 'DeckWebViewHost.cs'),
  (Join-Path $dir 'Pulse.cs'),
  (Join-Path $dir 'Controls.cs'),
  (Join-Path $dir 'FunAndPerf.cs'),
  (Join-Path $dir 'Ultra.cs'),
  (Join-Path $dir 'Portable.cs'),
  (Join-Path $dir 'Sensors.cs'),
  (Join-Path $dir 'HardwareBridge.cs'),
  (Join-Path $dir 'CpuControl.cs'),
  (Join-Path $dir 'PowerLab.cs'),
  (Join-Path $dir 'SpeedTest.cs'),
  (Join-Path $dir 'DriverHub.cs'),
  (Join-Path $dir 'DriverResearch.cs'),
  (Join-Path $dir 'AiAssistant.cs')
)
$out = Join-Path $dir 'SysDeck.exe'
$ico = Join-Path $dir 'sysdeck.ico'
$png = Join-Path $dir 'sysdeck-256.png'
$svg = Join-Path $dir 'sysdeck.svg'
$uiHtml = Join-Path $dir 'ui\index.html'
$manifest = Join-Path $dir 'pulse.manifest'
$libDir = Join-Path $dir 'lib'
$wvDir = Join-Path $libDir 'webview2'
$wvCore = Join-Path $wvDir 'Microsoft.Web.WebView2.Core.dll'
$wvForms = Join-Path $wvDir 'Microsoft.Web.WebView2.WinForms.dll'
$wvLoaderX64 = Join-Path $wvDir 'x64\WebView2Loader.dll'
$wvLoaderX86 = Join-Path $wvDir 'x86\WebView2Loader.dll'

if (!(Test-Path $wvCore) -or !(Test-Path $wvForms) -or !(Test-Path $wvLoaderX64)) {
  throw "WebView2 SDK files missing in $wvDir"
}

$extraArgs = @(
  "/resource:$wvCore,DeckWV2.Microsoft.Web.WebView2.Core.dll",
  "/resource:$wvForms,DeckWV2.Microsoft.Web.WebView2.WinForms.dll",
  "/resource:$wvLoaderX64,DeckWV2.x64.WebView2Loader.dll",
  "/resource:$wvLoaderX86,DeckWV2.x86.WebView2Loader.dll"
)
if (Test-Path $manifest) {
  $extraArgs += "/win32manifest:$manifest"
}
if (Test-Path $ico) {
  $extraArgs += "/win32icon:$ico"
  $extraArgs += "/resource:$ico,Pulse.pulse.ico"
}
if (Test-Path $png) {
  $extraArgs += "/resource:$png,Pulse.pulse-256.png"
}
if (Test-Path $svg) {
  $extraArgs += "/resource:$svg,Pulse.sysdeck.svg"
}
if (Test-Path $uiHtml) {
  $extraArgs += "/resource:$uiHtml,Pulse.index.html"
}
if (Test-Path $libDir) {
  Get-ChildItem $libDir -Filter '*.dll' | ForEach-Object {
    $extraArgs += "/resource:$($_.FullName),Pulse.lib.$($_.Name)"
  }
}

$speechDll = Get-ChildItem 'C:\Windows\Microsoft.NET\assembly\GAC_MSIL\System.Speech' -Recurse -Filter 'System.Speech.dll' | Select-Object -First 1 -ExpandProperty FullName
if (!$speechDll) { throw 'System.Speech.dll not found in GAC' }

& $csc /target:winexe /optimize+ /debug- /platform:anycpu /out:$out @extraArgs `
  /r:System.dll `
  /r:System.Core.dll `
  /r:System.Drawing.dll `
  /r:System.Windows.Forms.dll `
  /r:System.Web.Extensions.dll `
  /r:System.ServiceProcess.dll `
  /r:System.Management.dll `
  /r:System.Xml.dll `
  "/r:$speechDll" `
  "/r:$wvCore" `
  "/r:$wvForms" `
  /r:Microsoft.VisualBasic.dll `
  /r:Microsoft.CSharp.dll `
  $src

if ($LASTEXITCODE -ne 0) { throw "Compilation failed ($LASTEXITCODE)" }
Write-Host "Built single-file portable $out successfully! ($((Get-Item $out).Length) bytes)" -ForegroundColor Green
