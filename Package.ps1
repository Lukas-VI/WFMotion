<#
.SYNOPSIS
    打包 WFMotion（与 PodMotion 的 Package-PodMotion.ps1 对位）。

.DESCRIPTION
    1. dotnet publish 自包含单文件 GUI
    2. 拷贝 packaging/ 里的说明、示例配置、安装脚本
    3. 压缩成 dist\WFMotion-win64.zip

.EXAMPLE
    pwsh -File .\Package.ps1
#>
[CmdletBinding()]
param(
    [string]$Configuration = 'Release',
    [string]$Runtime = 'win-x64'
)

$ErrorActionPreference = 'Stop'
$root = $PSScriptRoot
$out = Join-Path $root 'dist\WFMotion'
$zip = Join-Path $root 'dist\WFMotion-win64.zip'

if (Test-Path $out) { Remove-Item $out -Recurse -Force }
New-Item -ItemType Directory -Force $out | Out-Null

Write-Host '>> publish' -ForegroundColor Cyan
dotnet publish (Join-Path $root 'src\WFMotion.UI') `
    -c $Configuration -r $Runtime --self-contained true `
    -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:DebugType=none `
    -o $out
if ($LASTEXITCODE -ne 0) { throw 'dotnet publish failed' }

Write-Host '>> stage' -ForegroundColor Cyan
Copy-Item (Join-Path $root 'LICENSE') $out -Force
Get-ChildItem (Join-Path $root 'packaging') -File | Copy-Item -Destination $out -Force

if (Test-Path $zip) { Remove-Item $zip -Force }
Write-Host '>> zip' -ForegroundColor Cyan
Compress-Archive -Path (Join-Path $out '*') -DestinationPath $zip -CompressionLevel Optimal

$info = Get-Item $zip
Write-Host ("完成: {0} ({1:N1} MB)" -f $info.FullName, ($info.Length / 1MB)) -ForegroundColor Green
