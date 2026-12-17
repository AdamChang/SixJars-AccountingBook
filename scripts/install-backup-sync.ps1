<#
.SYNOPSIS
    安裝每天把資料庫備份下載到 OneDrive 的工作排程（ADR 0017、docs/deploy.md §11.3）。

.DESCRIPTION
    把 sync-backups.ps1 複製到 %LOCALAPPDATA%\SixJars\backup-sync（repo 搬動或切換 branch 都不影響排程），
    註冊工作排程「SixJars Backup Sync」：每天 12:00 執行，錯過時開機後補跑，並立即執行一次。
    以目前的 Windows 使用者與已登入的 gcloud 帳號執行，不另外產生金鑰。可以重複執行；sync-backups.ps1 有改動時重跑一次。

    請在自己的 PowerShell 視窗執行。

.EXAMPLE
    ./scripts/install-backup-sync.ps1 -Bucket my-sixjars-sixjars-backup

.EXAMPLE
    ./scripts/install-backup-sync.ps1 -Uninstall
#>
[CmdletBinding(DefaultParameterSetName = 'Install')]
param(
    [Parameter(Mandatory, ParameterSetName = 'Install')] [string] $Bucket,
    [Parameter(ParameterSetName = 'Install')] [string] $Destination = (Join-Path $env:OneDrive 'Backups\SixJars'),
    [Parameter(Mandatory, ParameterSetName = 'Uninstall')] [switch] $Uninstall
)

$ErrorActionPreference = 'Stop'

$TaskName = 'SixJars Backup Sync'
$InstallDir = Join-Path $env:LOCALAPPDATA 'SixJars\backup-sync'

if ($Uninstall) {
    Unregister-ScheduledTask -TaskName $TaskName -Confirm:$false
    Remove-Item -Recurse -Force $InstallDir
    Write-Host '已移除排程；已下載的備份保留不動。'
    return
}

if (-not (Get-Command gcloud.cmd -ErrorAction SilentlyContinue)) {
    throw '找不到 gcloud，請先安裝 Google Cloud SDK 並 gcloud auth login。'
}

New-Item -ItemType Directory -Force -Path $InstallDir | Out-Null
$script = Join-Path $InstallDir 'sync-backups.ps1'
Copy-Item -Path (Join-Path $PSScriptRoot 'sync-backups.ps1') -Destination $script -Force

$action = New-ScheduledTaskAction -Execute 'powershell.exe' -Argument (
    "-NoProfile -NonInteractive -WindowStyle Hidden -ExecutionPolicy Bypass -File `"$script`" -Bucket `"$Bucket`" -Destination `"$Destination`"")
$trigger = New-ScheduledTaskTrigger -Daily -At '12:00'
$settings = New-ScheduledTaskSettingsSet -StartWhenAvailable -RunOnlyIfNetworkAvailable `
    -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries -ExecutionTimeLimit (New-TimeSpan -Minutes 30)
# Interactive：通知要顯示在使用者的桌面上，也才讀得到該使用者的 gcloud 登入。
$principal = New-ScheduledTaskPrincipal -UserId "$env:USERDOMAIN\$env:USERNAME" -LogonType Interactive
Register-ScheduledTask -TaskName $TaskName -Action $action -Trigger $trigger -Settings $settings -Principal $principal `
    -Description '把 SixJars 資料庫備份從 GCS 下載到本機' -Force | Out-Null
Write-Host "已安裝排程「$TaskName」，備份存放在 $Destination"

# 用同樣的方式先跑一次，設定錯誤當場就看得到。
& powershell.exe -NoProfile -NonInteractive -ExecutionPolicy Bypass -File $script -Bucket $Bucket -Destination $Destination
if ($LASTEXITCODE -ne 0) { throw '第一次同步失敗，請依上方訊息排除後重跑。' }
