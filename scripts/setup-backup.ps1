#Requires -Version 7.0
<#
.SYNOPSIS
    資料庫定期備份的 GCP 設定（ADR 0017、docs/deploy.md §11）。

.DESCRIPTION
    建立私有的備份 bucket、備份用與排程用的 service account、Cloud Run Job、Cloud Scheduler 排程
    （每週二、週六 04:00 台北時間）與兩個 email 告警，最後執行一次備份確認可用。

    前提：已執行過 scripts/setup-gcp.ps1（Artifact Registry 與 sixjars-db secret 已存在），且 Docker Desktop 執行中。

    可以重複執行：已存在的資源會更新成腳本的設定。infra/backup 有改動時，重跑一次就會建置並換上新的 image。
    腳本不讀、不寫任何 secret 的值。

.PARAMETER ProjectId
    GCP 專案 ID（不是專案編號）。

.PARAMETER AlertEmail
    備份失敗或太久沒有備份時通知的 email。只寫進 Cloud Monitoring，不進 repo。

.PARAMETER Bucket
    備份 bucket 名稱，預設 <ProjectId>-sixjars-backup。

.PARAMETER SkipRun
    只做設定，最後不執行備份。

.EXAMPLE
    ./scripts/setup-backup.ps1 -ProjectId my-sixjars -AlertEmail me@example.com
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)] [string] $ProjectId,
    [Parameter(Mandatory)] [string] $AlertEmail,
    [string] $Bucket = "$ProjectId-sixjars-backup",
    [string] $Region = 'asia-east1',
    [switch] $SkipRun
)

$ErrorActionPreference = 'Stop'

$JobName = 'sixjars-backup'
$RunnerSa = "sixjars-backup@$ProjectId.iam.gserviceaccount.com"
$SchedulerSa = "sixjars-backup-scheduler@$ProjectId.iam.gserviceaccount.com"
$Schedule = '0 4 * * 2,6'
# 最長的間隔是週二到週六的 4 天；超過 5 天代表至少漏了一次。scripts/sync-backups.ps1 用同一個數字。
$MaxAgeDays = 5
$Image = "$Region-docker.pkg.dev/$ProjectId/sixjars/$JobName`:$(Get-Date -Format 'yyyyMMdd-HHmmss')"

function Step([string] $Message) { Write-Host "`n==> $Message" -ForegroundColor Cyan }

function Invoke-Native([string] $Command, [string[]] $Arguments) {
    & $Command @Arguments
    if ($LASTEXITCODE -ne 0) { throw "$Command $($Arguments -join ' ') 失敗（exit code $LASTEXITCODE）" }
}

function Invoke-Gcloud { Invoke-Native gcloud ($args + "--project=$ProjectId") }

# 只判斷 gcloud 指令成不成功（用來檢查資源是否已存在），輸出一律丟掉。
function Test-Gcloud {
    & gcloud @args "--project=$ProjectId" *> $null
    return $LASTEXITCODE -eq 0
}

# 通知管道沒有 GA 的 gcloud 指令，Cloud Monitoring 一律走 REST API。
function Invoke-Monitoring([string] $Method, [string] $Path, $Body) {
    $token = (& gcloud auth print-access-token) | ConvertTo-SecureString -AsPlainText -Force
    $request = @{
        Method         = $Method
        Uri            = "https://monitoring.googleapis.com/v3/$Path"
        Authentication = 'Bearer'
        Token          = $token
    }
    if ($Body) {
        $request.Body = ConvertTo-Json $Body -Depth 10
        $request.ContentType = 'application/json; charset=utf-8'
    }
    Invoke-RestMethod @request
}

# 以 displayName 找既有的 policy：有就覆寫，沒有才新增。
function Set-AlertPolicy([hashtable] $Policy) {
    $existing = (Invoke-Monitoring GET "projects/$ProjectId/alertPolicies?pageSize=500").alertPolicies |
        Where-Object displayName -eq $Policy.displayName | Select-Object -First 1
    if ($existing) { Invoke-Monitoring PATCH $existing.name $Policy | Out-Null }
    else { Invoke-Monitoring POST "projects/$ProjectId/alertPolicies" $Policy | Out-Null }
    Write-Host "  $($Policy.displayName)"
}

foreach ($tool in 'gcloud', 'docker') {
    if (-not (Get-Command $tool -ErrorAction SilentlyContinue)) { throw "找不到 $tool。" }
}
& docker info *> $null
if ($LASTEXITCODE -ne 0) { throw 'Docker 沒有在執行，請先啟動 Docker Desktop。' }
if (-not (Test-Gcloud secrets describe sixjars-db) -or
    -not (Test-Gcloud artifacts repositories describe sixjars "--location=$Region")) {
    throw '找不到 sixjars-db secret 或 sixjars Artifact Registry：請先完成 docs/deploy.md §6 與 §7.1。'
}

Step '啟用 API'
Invoke-Gcloud services enable run.googleapis.com cloudscheduler.googleapis.com storage.googleapis.com monitoring.googleapis.com logging.googleapis.com

Step "Bucket：gs://$Bucket（$Region，私有；recent/ 30 天、monthly/ 約半年後刪除，誤刪 7 天內可救回）"
if (-not (Test-Gcloud storage buckets describe "gs://$Bucket")) {
    Invoke-Gcloud storage buckets create "gs://$Bucket" "--location=$Region" --uniform-bucket-level-access --public-access-prevention
}
$lifecycleFile = Join-Path ([System.IO.Path]::GetTempPath()) 'sixjars-backup-lifecycle.json'
@{
    rule = @(
        @{ action = @{ type = 'Delete' }; condition = @{ age = 30; matchesPrefix = @('recent/') } }
        @{ action = @{ type = 'Delete' }; condition = @{ age = 184; matchesPrefix = @('monthly/') } }
    )
} | ConvertTo-Json -Depth 5 | Set-Content -Path $lifecycleFile -Encoding ascii
try {
    Invoke-Gcloud storage buckets update "gs://$Bucket" "--lifecycle-file=$lifecycleFile" `
        --uniform-bucket-level-access --public-access-prevention --soft-delete-duration=7d
}
finally {
    Remove-Item $lifecycleFile -ErrorAction SilentlyContinue
}

Step 'Service accounts'
if (-not (Test-Gcloud iam service-accounts describe $RunnerSa)) {
    Invoke-Gcloud iam service-accounts create sixjars-backup '--display-name=SixJars database backup'
}
if (-not (Test-Gcloud iam service-accounts describe $SchedulerSa)) {
    Invoke-Gcloud iam service-accounts create sixjars-backup-scheduler '--display-name=SixJars backup scheduler'
}

Step '備份 SA：讀 sixjars-db；在 bucket 只能新增檔案與列出檔名，不能讀取內容、覆寫或刪除'
Invoke-Gcloud secrets add-iam-policy-binding sixjars-db "--member=serviceAccount:$RunnerSa" `
    --role=roles/secretmanager.secretAccessor --condition=None --quiet | Out-Null
foreach ($role in 'roles/storage.objectCreator', 'roles/storage.legacyBucketReader') {
    Invoke-Gcloud storage buckets add-iam-policy-binding "gs://$Bucket" "--member=serviceAccount:$RunnerSa" "--role=$role" | Out-Null
}

Step "建置並推送 image：$Image"
Invoke-Native gcloud @('auth', 'configure-docker', "$Region-docker.pkg.dev", '--quiet')
Invoke-Native docker @('build', '--pull', '--platform', 'linux/amd64', '--provenance=false', '--tag', $Image, (Join-Path $PSScriptRoot '../infra/backup'))
Invoke-Native docker @('push', $Image)

Step "Cloud Run Job：$JobName"
Invoke-Gcloud run jobs deploy $JobName "--image=$Image" "--region=$Region" "--service-account=$RunnerSa" `
    "--set-env-vars=BACKUP_BUCKET=$Bucket" '--set-secrets=/secrets/sixjars-db/value=sixjars-db:latest' `
    --tasks=1 --max-retries=1 --task-timeout=15m --cpu=1 --memory=512Mi --quiet
Invoke-Gcloud run jobs add-iam-policy-binding $JobName "--region=$Region" "--member=serviceAccount:$SchedulerSa" `
    --role=roles/run.invoker --quiet | Out-Null

Step "Cloud Scheduler：$Schedule（台北時間）"
$verb = if (Test-Gcloud scheduler jobs describe $JobName "--location=$Region") { 'update' } else { 'create' }
Invoke-Gcloud scheduler jobs $verb http $JobName "--location=$Region" "--schedule=$Schedule" --time-zone=Asia/Taipei `
    "--uri=https://run.googleapis.com/v2/projects/$ProjectId/locations/$Region/jobs/$JobName`:run" --http-method=POST `
    "--oauth-service-account-email=$SchedulerSa" --quiet | Out-Null

# 先跑一次再建立告警：「太久沒有備份」的告警在第一次成功之前會一直成立。
if (-not $SkipRun) {
    Step '執行一次備份'
    Invoke-Gcloud run jobs execute $JobName "--region=$Region" --wait
    Invoke-Gcloud storage ls --long --recursive "gs://$Bucket/"
}

Step "告警：寄到 $AlertEmail"
$channel = (Invoke-Monitoring GET "projects/$ProjectId/notificationChannels?pageSize=500").notificationChannels |
    Where-Object { $_.type -eq 'email' -and $_.labels.email_address -eq $AlertEmail } | Select-Object -First 1
if (-not $channel) {
    $channel = Invoke-Monitoring POST "projects/$ProjectId/notificationChannels" @{
        type = 'email'; displayName = 'SixJars backup'; labels = @{ email_address = $AlertEmail }
    }
}
$documentation = @{ mimeType = 'text/markdown'; content = '處理方式見 repo 的 docs/deploy.md §11.5。' }
# 執行失敗，或排程觸發失敗。
Set-AlertPolicy @{
    displayName          = 'SixJars 備份失敗'
    combiner             = 'OR'
    enabled              = $true
    documentation        = $documentation
    notificationChannels = @($channel.name)
    alertStrategy        = @{ notificationRateLimit = @{ period = '3600s' } }
    conditions           = @(@{
            displayName         = '備份 Job 或排程有 ERROR log'
            conditionMatchedLog = @{
                filter = "severity>=ERROR AND ((resource.type=`"cloud_run_job`" AND resource.labels.job_name=`"$JobName`") OR " +
                "(resource.type=`"cloud_scheduler_job`" AND resource.labels.job_id=`"$JobName`"))"
            }
        })
}
# 根本沒有執行時不會有 ERROR log，所以另外看「多久沒有成功」。一般的 metric-absence 條件最長只能看約 1 天，PromQL 才看得到 5 天；
# 回看超過 25 小時的 PromQL 條件，duration 必須是 0，evaluationInterval 至少 5 分鐘。
Set-AlertPolicy @{
    displayName          = "SixJars 超過 $MaxAgeDays 天沒有成功備份"
    combiner             = 'OR'
    enabled              = $true
    documentation        = $documentation
    notificationChannels = @($channel.name)
    conditions           = @(@{
            displayName                      = "$MaxAgeDays 天內沒有成功的執行"
            conditionPrometheusQueryLanguage = @{
                query              = "absent_over_time(run_googleapis_com:job_completed_execution_count{monitored_resource=`"cloud_run_job`",job_name=`"$JobName`",result=`"succeeded`"}[${MaxAgeDays}d])"
                duration           = '0s'
                evaluationInterval = '300s'
            }
        })
}

Step '完成'
Write-Host @"
接著在常開機的電腦安裝異地複製（docs/deploy.md §11.3）：
  ./scripts/install-backup-sync.ps1 -Bucket $Bucket
"@
