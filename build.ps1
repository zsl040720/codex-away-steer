[CmdletBinding()]
param()

$ErrorActionPreference = 'Stop'
$fx = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319'
$csc = Join-Path $fx 'csc.exe'
$src = Join-Path $PSScriptRoot 'src'
$bin = Join-Path $PSScriptRoot 'bin'
if (!(Test-Path -LiteralPath $csc)) { throw "未找到系统编译器：$csc" }
[void][IO.Directory]::CreateDirectory($bin)
$out = Join-Path $bin 'CodexAwaySteer.exe'
$options = @('/nologo', '/target:winexe', '/platform:x64', '/langversion:5', '/codepage:65001',
    '/optimize+', '/warn:4', '/nowarn:0108', "/out:$out")
foreach ($ref in 'System.Windows.Forms','System.Drawing','System.Web.Extensions','System.Runtime.Serialization',
                 'WPF\UIAutomationClient','WPF\UIAutomationTypes','WPF\WindowsBase') {
    $options += '/reference:' + (Join-Path $fx "$ref.dll")
}
$sources = (Get-ChildItem -LiteralPath $src -Filter '*.cs' -File).FullName
& $csc @options @sources
if ($LASTEXITCODE -ne 0) { throw "编译失败：$LASTEXITCODE" }
Write-Host "编译成功（x64 WinExe）：$out"
