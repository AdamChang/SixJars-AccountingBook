<#
.SYNOPSIS
    把 GCS 上的資料庫備份下載到這台電腦（預設是 OneDrive 資料夾），作為 GCP 以外的那一份（ADR 0017）。

.DESCRIPTION
    由 scripts/install-backup-sync.ps1 安裝成每天執行的排程，也可以手動執行。以 Windows PowerShell 5.1 執行。

    - 只下載本機沒有的檔案；GCS 上的檔案被刪除時，本機的不會跟著刪。
    - 本機自己清理：recent 超過 30 天、monthly 超過約半年的刪除，但 recent 一定保留最新 5 份。
    - 下載失敗，或最新的備份超過 MaxAgeDays 天，會跳出 Windows 通知並以 exit code 1 結束。
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)] [string] $Bucket,
    [string] $Destination = (Join-Path $env:OneDrive 'Backups\SixJars'),
    # 與 scripts/setup-backup.ps1 的告警相同：週二到週六最長間隔 4 天，超過 5 天代表漏了一次。
    [int] $MaxAgeDays = 5,
    [string] $LogFile = (Join-Path $PSScriptRoot 'sync-backups.log')
)

$ErrorActionPreference = 'Stop'

$RecentDays = 30
$MonthlyDays = 184
$KeepAtLeast = 5
$Culture = [System.Globalization.CultureInfo]::InvariantCulture

function Write-Log([string] $Message) {
    $line = "$(Get-Date -Format 'yyyy-MM-dd HH:mm:ss') $Message"
    Write-Host $line
    Add-Content -Path $LogFile -Value $line -Encoding UTF8
}

function Show-Toast([string] $Message) {
    # 通知本身失敗（例如沒有互動式桌面）不可以蓋掉原本的錯誤。
    try {
        [void][Windows.UI.Notifications.ToastNotificationManager, Windows.UI.Notifications, ContentType = WindowsRuntime]
        [void][Windows.Data.Xml.Dom.XmlDocument, Windows.Data.Xml.Dom.XmlDocument, ContentType = WindowsRuntime]
        $text = [System.Security.SecurityElement]::Escape($Message)
        $xml = New-Object Windows.Data.Xml.Dom.XmlDocument
        $xml.LoadXml("<toast scenario='reminder'><visual><binding template='ToastGeneric'><text>SixJars 備份</text><text>$text</text></binding></visual><actions><action content='知道了' arguments='dismiss' activationType='system'/></actions></toast>")
        $appId = '{1AC14E77-02E7-4E5D-B744-2EB1AE5198B7}\WindowsPowerShell\v1.0\powershell.exe'
        [Windows.UI.Notifications.ToastNotificationManager]::CreateToastNotifier($appId).Show((New-Object Windows.UI.Notifications.ToastNotification $xml))
    }
    catch { Write-Log "無法顯示通知：$($_.Exception.Message)" }
}

# 從相對路徑取得備份時間；不是備份檔時回傳 $null，這樣的檔案不下載也不刪除。
function Get-BackupDate([string] $RelativePath) {
    if ($RelativePath -match '^recent/sixjars-(\d{8}-\d{6})\.dump$') {
        return [datetime]::ParseExact($Matches[1], 'yyyyMMdd-HHmmss', $Culture)
    }
    if ($RelativePath -match '^monthly/sixjars-(\d{4}-\d{2})\.dump$') {
        return [datetime]::ParseExact($Matches[1], 'yyyy-MM', $Culture)
    }
    return $null
}

function Test-Expired([string] $RelativePath) {
    $days = if ($RelativePath.StartsWith('monthly/')) { $MonthlyDays } else { $RecentDays }
    return (Get-BackupDate $RelativePath) -lt (Get-Date).AddDays(-$days)
}

function Get-LocalBackup([string] $Folder) {
    Get-ChildItem -Path (Join-Path $Destination $Folder) -Filter 'sixjars-*.dump' -File |
        Where-Object { Get-BackupDate "$Folder/$($_.Name)" } | Sort-Object Name -Descending
}

try {
    foreach ($folder in 'recent', 'monthly') {
        New-Item -ItemType Directory -Force -Path (Join-Path $Destination $folder) | Out-Null
    }

    # 指定 .cmd：gcloud.ps1 可能被 execution policy 擋下。
    $json = & gcloud.cmd storage objects list "gs://$Bucket/**" '--format=json(name,size)'
    if ($LASTEXITCODE -ne 0) { throw "無法列出 gs://$Bucket（gcloud exit code $LASTEXITCODE）。登入過期時請執行 gcloud auth login。" }
    # PowerShell 5.1 的 ConvertFrom-Json 把整個陣列當成一個物件輸出，先存進變數再列舉。
    $objects = ($json -join "`n") | ConvertFrom-Json

    $downloaded = 0
    foreach ($object in $objects) {
        $name = $object.name
        if (-not (Get-BackupDate $name) -or (Test-Expired $name)) { continue }
        $target = Join-Path $Destination $name.Replace('/', '\')
        if ((Test-Path $target) -and (Get-Item $target).Length -eq [long]$object.size) { continue }

        # 先下載成暫存檔再改名，中斷時不會留下看起來完整的檔案。gcloud 會自行比對 checksum。
        $partial = "$target.partial"
        & gcloud.cmd storage cp "gs://$Bucket/$name" $partial --quiet
        if ($LASTEXITCODE -ne 0) { throw "下載 $name 失敗（gcloud exit code $LASTEXITCODE）。" }
        Move-Item -Path $partial -Destination $target -Force
        $downloaded++
        Write-Log "已下載 $name"
    }

    $recent = @(Get-LocalBackup 'recent')
    $expired = @($recent | Select-Object -Skip $KeepAtLeast | Where-Object { Test-Expired "recent/$($_.Name)" }) +
        @(Get-LocalBackup 'monthly' | Where-Object { Test-Expired "monthly/$($_.Name)" })
    foreach ($file in $expired) {
        Remove-Item -Path $file.FullName
        Write-Log "已刪除過期的 $($file.Name)"
    }

    if (-not $recent) { throw '本機沒有任何備份。' }
    $age = (Get-Date) - (Get-BackupDate "recent/$($recent[0].Name)")
    if ($age.TotalDays -gt $MaxAgeDays) {
        throw "最新的備份是 $([int][math]::Floor($age.TotalDays)) 天前（$($recent[0].Name)），備份可能已經停止。"
    }
    Write-Log "完成：新下載 $downloaded 份，最新是 $($recent[0].Name)"
}
catch {
    Write-Log "失敗：$($_.Exception.Message)"
    Show-Toast "$($_.Exception.Message) 處理方式見 docs/deploy.md §11.5。"
    exit 1
}
