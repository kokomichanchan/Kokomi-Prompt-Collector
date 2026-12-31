$ErrorActionPreference = 'Stop'

$root = Split-Path -Parent $MyInvocation.MyCommand.Path
$srcDir = Join-Path $root 'src'
$assetsDir = Join-Path $root 'assets'
$outExe = Join-Path $root '扣扣米提示词收集器.exe'

$csc = 'C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe'
$wpfDir = 'C:\Windows\Microsoft.NET\Framework64\v4.0.30319\WPF'

if (-not (Test-Path $csc)) {
    throw "未找到 .NET Framework 4.8 编译器: $csc"
}

foreach ($asset in @('index.html', 'icon.ico', 'icon.png', 'lexicon.json.gz')) {
    $p = Join-Path $assetsDir $asset
    if (-not (Test-Path $p)) {
        throw "缺少内嵌资源文件: $p"
    }
}

$sources = Get-ChildItem -LiteralPath $srcDir -Filter '*.cs' | Sort-Object Name | ForEach-Object { $_.FullName }
if ($sources.Count -eq 0) {
    throw "未在 $srcDir 找到 C# 源码"
}

$argsList = @(
    '/nologo',
    '/codepage:65001',
    '/optimize+',
    '/platform:x64',
    '/target:winexe',
    ("/out:$outExe"),
    ("/win32icon:" + (Join-Path $assetsDir 'icon.ico')),
    ("/resource:" + (Join-Path $assetsDir 'index.html') + ',index.html'),
    ("/resource:" + (Join-Path $assetsDir 'icon.ico') + ',icon.ico'),
    ("/resource:" + (Join-Path $assetsDir 'icon.png') + ',icon.png'),
    ("/resource:" + (Join-Path $assetsDir 'lexicon.json.gz') + ',lexicon.json.gz'),
    '/r:System.dll',
    '/r:System.Core.dll',
    '/r:System.Drawing.dll',
    '/r:System.Windows.Forms.dll',
    '/r:System.Web.Extensions.dll',
    '/r:System.IO.Compression.dll',
    '/r:System.IO.Compression.FileSystem.dll',
    '/r:System.Xaml.dll',
    ("/r:" + (Join-Path $wpfDir 'WindowsBase.dll')),
    ("/r:" + (Join-Path $wpfDir 'PresentationCore.dll')),
    ("/r:" + (Join-Path $wpfDir 'UIAutomationClient.dll')),
    ("/r:" + (Join-Path $wpfDir 'UIAutomationTypes.dll'))
) + $sources

$sw = [System.Diagnostics.Stopwatch]::StartNew()
& $csc @argsList
$code = $LASTEXITCODE
$sw.Stop()

if ($code -ne 0) {
    throw "编译失败（退出码 $code）"
}

$fi = Get-Item -LiteralPath $outExe
Write-Host ("编译成功！耗时：{0} ms" -f $sw.ElapsedMilliseconds)
Write-Host ("输出产物：{0}" -f $fi.FullName)
Write-Host ("单文件体积：{0:N0} 字节 ({1:F2} MB)" -f $fi.Length, ($fi.Length / 1MB))
