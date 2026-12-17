#Requires -Version 7.0
<#
.SYNOPSIS
    還原演練：把一份備份還原到本機的暫時 PostgreSQL，確認它真的能用（ADR 0017、docs/deploy.md §11.4）。

.DESCRIPTION
    建議每季一次，以及每次更動 infra/backup 之後。需要 Docker。全程在拋棄式的 container 裡，結束就刪除，不會寫入任何既有的資料庫。

    設定了環境變數 ConnectionStrings__SixJars 時，會以唯讀 transaction 查詢該資料庫的筆數並排比較；
    備份之後又記了帳，筆數有差是正常的。

.PARAMETER File
    備份檔。預設是 OneDrive\Backups\SixJars\recent 裡最新的一份。

.EXAMPLE
    ./scripts/restore-drill.ps1
#>
[CmdletBinding()]
param([string] $File)

$ErrorActionPreference = 'Stop'

$Image = 'postgres:18-alpine'
$Container = "sixjars-restore-drill-$PID"

function Invoke-Docker {
    & docker @args
    if ($LASTEXITCODE -ne 0) { throw "docker $($args[0]) 失敗（exit code $LASTEXITCODE）" }
}

if (-not $File) {
    $folder = Join-Path $env:OneDrive 'Backups\SixJars\recent'
    $File = Get-ChildItem -Path $folder -Filter 'sixjars-*.dump' -File | Sort-Object Name -Descending |
        Select-Object -First 1 -ExpandProperty FullName
    if (-not $File) { throw "$folder 裡沒有備份檔，請用 -File 指定。" }
}
$File = (Resolve-Path $File).Path
Write-Host "備份檔：$File（$((Get-Item $File).Length) bytes）"

# 每張表一列「表名|筆數」。
$countSql = @'
SELECT tablename || '|' || (xpath('/row/c/text()', query_to_xml(format('SELECT count(*) AS c FROM %I.%I', schemaname, tablename), false, true, '')))[1]::text
  FROM pg_tables WHERE schemaname = 'public' ORDER BY tablename
'@

function ConvertTo-CountTable([string[]] $Lines) {
    $table = [ordered]@{}
    foreach ($line in $Lines) {
        if ($line -match '^(.+)\|(\d+)$') { $table[$Matches[1]] = [long]$Matches[2] }
    }
    return $table
}

# 連線字串的值只經由環境變數交給 container，不出現在命令列。
function Get-SourceCount([string] $ConnectionString) {
    $builder = [System.Data.Common.DbConnectionStringBuilder]::new()
    $builder.set_ConnectionString($ConnectionString)
    $names = 'PGHOST', 'PGPORT', 'PGDATABASE', 'PGUSER', 'PGPASSWORD', 'PGSSLMODE', 'PGOPTIONS'
    $env:PGHOST = $builder['Host']
    $env:PGPORT = $builder.ContainsKey('Port') ? $builder['Port'] : '5432'
    $env:PGDATABASE = $builder['Database']
    $env:PGUSER = $builder['Username']
    $env:PGPASSWORD = $builder['Password']
    $env:PGSSLMODE = $builder.ContainsKey('SSL Mode') ? "$($builder['SSL Mode'])".ToLowerInvariant() : 'prefer'
    $env:PGOPTIONS = '-c default_transaction_read_only=on'
    try {
        $environment = $names | ForEach-Object { '-e', $_ }
        $lines = & docker run --rm @environment $Image psql -XAt -v ON_ERROR_STOP=1 -c $countSql
        if ($LASTEXITCODE -ne 0) { throw '無法查詢 ConnectionStrings__SixJars 指向的資料庫。' }
        return ConvertTo-CountTable $lines
    }
    finally {
        $names | ForEach-Object { Remove-Item "Env:$_" -ErrorAction SilentlyContinue }
    }
}

try {
    # 不開任何 port；密碼只在這個 container 內使用。
    Invoke-Docker run --detach --name $Container --network none -e POSTGRES_HOST_AUTH_METHOD=trust $Image | Out-Null
    $ready = $false
    foreach ($attempt in 1..60) {
        # 走 TCP 才不會連到初始化期間的暫時 server。
        & docker exec $Container pg_isready -h 127.0.0.1 -U postgres *> $null
        if ($LASTEXITCODE -eq 0) { $ready = $true; break }
        Start-Sleep -Seconds 1
    }
    if (-not $ready) { throw 'PostgreSQL container 沒有在 60 秒內就緒。' }

    Invoke-Docker cp $File "$Container`:/tmp/backup.dump" | Out-Null
    Invoke-Docker exec $Container createdb -U postgres sixjars
    Invoke-Docker exec $Container pg_restore -U postgres --exit-on-error --no-owner --no-privileges --dbname sixjars /tmp/backup.dump
    Write-Host '還原成功。' -ForegroundColor Green

    $query = { param($sql) Invoke-Docker exec $Container psql -U postgres -d sixjars -XAt -v ON_ERROR_STOP=1 -c $sql }
    $restored = ConvertTo-CountTable (& $query $countSql)
    $source = $env:ConnectionStrings__SixJars ? (Get-SourceCount $env:ConnectionStrings__SixJars) : $null

    $rows = foreach ($name in @($restored.Keys) + @($source.Keys | Where-Object { $_ -and -not $restored.Contains($_) })) {
        $row = [ordered]@{ 資料表 = $name; 備份 = $restored[$name] }
        if ($source) { $row['目前資料庫'] = $source[$name]; $row['差異'] = [long]$source[$name] - [long]$restored[$name] }
        [pscustomobject]$row
    }
    $rows | Format-Table -AutoSize | Out-Host

    Write-Host "最新的 migration：$(& $query 'SELECT max("MigrationId") FROM "__EFMigrationsHistory"')"
    Write-Host "最新的交易日期：  $(& $query 'SELECT max("Date") FROM "Transactions"')"
    if ($source) {
        $missing = @($source.Keys | Where-Object { -not $restored.Contains($_) })
        if ($missing) { throw "備份缺少資料表：$($missing -join '、')" }
    }
    foreach ($name in 'Books', 'Accounts', 'Transactions', 'Postings', 'BookMembers') {
        if (-not $restored[$name]) { throw "備份裡的 $name 是空的。" }
    }
    Write-Host '演練通過。' -ForegroundColor Green
}
finally {
    & docker rm --force --volumes $Container *> $null
}
