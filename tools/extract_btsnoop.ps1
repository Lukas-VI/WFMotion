<#
.SYNOPSIS
    从 Android 的「错误报告 / bugreport」压缩包里取出蓝牙抓包 (btsnoop_hci.log)。

.DESCRIPTION
    手机开发者选项里的「打开蓝牙数据包日志」只负责把 HCI 流量写到
    /data/misc/bluetooth/logs/btsnoop_hci.log，这个目录普通用户读不到，
    唯一免 root 的导出方式就是让系统打一个 bugreport（错误报告），
    抓包文件会作为其中一个条目被打进 zip 里。本脚本把它挑出来。

.EXAMPLE
    .\extract_btsnoop.ps1 -BugreportZip .\bugreport-LUYH-TB16-2026-12-08.zip

.EXAMPLE
    .\extract_btsnoop.ps1 -BugreportZip .\bugreport.zip -OutFile .\btsnoop_hci.log
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)][string]$BugreportZip,
    [string]$OutFile
)

$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.IO.Compression.FileSystem

if (-not (Test-Path -LiteralPath $BugreportZip)) { throw "找不到文件: $BugreportZip" }
$zipPath = (Resolve-Path -LiteralPath $BugreportZip).Path

if (-not $OutFile) {
    $OutFile = Join-Path (Split-Path -Parent $zipPath) 'btsnoop_hci.log'
} elseif (-not [System.IO.Path]::IsPathRooted($OutFile)) {
    $OutFile = Join-Path (Get-Location).Path $OutFile
}

Write-Host "打开: $zipPath" -ForegroundColor Cyan
$zip = [System.IO.Compression.ZipFile]::OpenRead($zipPath)
try {
    $hits = $zip.Entries | Where-Object { $_.FullName -match 'btsnoop.*\.log$' -or $_.Name -match '^btsnoop' }
    if (-not $hits) {
        Write-Host "`n没有在 zip 里找到 btsnoop 抓包。可能原因：" -ForegroundColor Yellow
        Write-Host '  * 抓包开关在打报告前被关掉了（必须保持开启直到报告生成完毕）'
        Write-Host '  * 报告刚生成就重启过手机（蓝牙日志目录会被清理）'
        Write-Host "  * 该机型把抓包放在别的路径，下面是 zip 里所有含 'bluetooth' 的条目："
        $zip.Entries | Where-Object { $_.FullName -match 'bluetooth' } |
            Select-Object -First 40 FullName, Length | Format-Table -AutoSize
        exit 2
    }

    Write-Host "`n找到 $($hits.Count) 个候选：" -ForegroundColor Green
    $hits | Select-Object FullName, @{n = 'MB'; e = { [math]::Round($_.Length / 1MB, 2) } } | Format-Table -AutoSize

    # 取最大的那个：bugreport 有时会带一个空的早期日志
    $entry = $hits | Sort-Object Length -Descending | Select-Object -First 1
    Write-Host "提取: $($entry.FullName) -> $OutFile"
    [System.IO.Compression.ZipFileExtensions]::ExtractToFile($entry, $OutFile, $true)

    $info = Get-Item -LiteralPath $OutFile
    Write-Host ("完成: {0} ({1:N2} MB)" -f $info.FullName, ($info.Length / 1MB)) -ForegroundColor Green
    Write-Host "`n下一步：" -ForegroundColor Cyan
    Write-Host "  python tools\analyze_btsnoop.py `"$OutFile`" --min-rate 5"
}
finally {
    $zip.Dispose()
}
