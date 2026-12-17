#!/bin/sh
# 把整個資料庫以 pg_dump 匯出，檢查後上傳到 GCS（ADR 0017）。
#
#   recent/sixjars-<yyyyMMdd-HHmmss>.dump   每次執行一份，bucket 的 lifecycle 在 30 天後刪除
#   monthly/sixjars-<yyyy-MM>.dump          當月第一份成功的備份，約半年後刪除
#
# 憑證不放進任何 process 參數，也不輸出到 log。
set -eu

: "${BACKUP_BUCKET:?必須設定 BACKUP_BUCKET}"
# 內容是 app 用的 Npgsql 連線字串（Secret Manager 的 sixjars-db），不另外增加 secret。
: "${DB_CONNECTION_FILE:=/secrets/sixjars-db/value}"
# 只有測試會覆寫這兩個位址。
: "${GCS_ENDPOINT:=https://storage.googleapis.com}"
: "${METADATA_ENDPOINT:=http://metadata.google.internal}"

export LC_ALL=C
umask 077
work_dir="$(mktemp -d)"
step='初始化'

log() { printf '{"severity":"%s","event":"%s","message":"%s"}\n' "$1" "$2" "$3"; }

# 結構化的 ERROR log 是失敗告警的依據（scripts/setup-backup.ps1）。
on_exit() {
  status="$?"
  rm -rf "$work_dir"
  if [ "$status" -ne 0 ]; then log ERROR db_backup_failed "備份失敗：$step" >&2; fi
  exit "$status"
}
trap on_exit EXIT
trap 'exit 130' HUP INT TERM

fail() { step="$1"; exit 1; }

# 從 Npgsql 連線字串取值；參數是同義的鍵（小寫、去空白）。由 awk 直接讀檔，值不會出現在 argv。
conn_value() {
  awk -v keys=" $* " 'BEGIN { RS = ";" }
    {
      eq = index($0, "=")
      if (eq == 0) next
      key = tolower(substr($0, 1, eq - 1)); gsub(/[[:space:]]/, "", key)
      if (index(keys, " " key " ") == 0) next
      value = substr($0, eq + 1)
      gsub(/^[[:space:]]+|[[:space:]]+$/, "", value)
      # 帶引號的值可能含分號，這裡不解析；寧可失敗，也不要用錯的密碼去連。
      if (value ~ /^["\047]/) exit 3
      print value
      exit
    }' "$DB_CONNECTION_FILE"
}

step='讀取連線字串（不支援帶引號的值）'
[ -s "$DB_CONNECTION_FILE" ] || fail '連線字串是空的或讀不到'
PGHOST="$(conn_value host server)"
PGPORT="$(conn_value port)"
PGDATABASE="$(conn_value database)"
PGUSER="$(conn_value username userid user)"
PGPASSWORD="$(conn_value password)"
PGSSLMODE="$(conn_value sslmode | tr '[:upper:]' '[:lower:]')"
case "$PGSSLMODE" in
  '') PGSSLMODE=require ;;
  # libpq 的系統憑證只能搭配 verify-full
  verifyca | verifyfull) PGSSLMODE=verify-full PGSSLROOTCERT=system ;;
esac
: "${PGPORT:=5432}"
[ -n "$PGHOST" ] && [ -n "$PGDATABASE" ] && [ -n "$PGUSER" ] && [ -n "$PGPASSWORD" ] \
  || fail '連線字串缺少 Host、Database、Username 或 Password'
# Neon 可能正在暫停，第一次連線要等它喚醒。
PGCONNECT_TIMEOUT=60
export PGHOST PGPORT PGDATABASE PGUSER PGPASSWORD PGSSLMODE PGCONNECT_TIMEOUT
if [ -n "${PGSSLROOTCERT:-}" ]; then export PGSSLROOTCERT; fi

step='讀取資料表清單'
psql --no-psqlrc --tuples-only --no-align --set=ON_ERROR_STOP=1 \
  --command="SELECT tablename FROM pg_tables WHERE schemaname = 'public'" > "$work_dir/tables"
sort "$work_dir/tables" > "$work_dir/expected"
[ -s "$work_dir/expected" ] || fail '資料庫沒有任何資料表，不可能是正式資料庫'

# 不含擁有者與授權：還原的目標可能是另一家廠商，角色名稱不同。授權依 docs/deploy.md §3.3 重建。
# 不含 extension：Neon 的 pg_stat_statements 與帳本無關，別家不一定能建立。
step='pg_dump'
dump="$work_dir/sixjars.dump"
pg_dump --format=custom --no-owner --no-privileges --exclude-extension='*' \
  --lock-wait-timeout=60000 --file="$dump"

# 完整讀一遍並解壓縮；檔案截斷或損毀時會失敗。
step='檢查備份檔可讀'
pg_restore --file=/dev/null "$dump"

step='檢查備份檔包含所有資料表'
pg_restore --list "$dump" > "$work_dir/toc"
sed -n 's/^[0-9]*; [0-9]* [0-9]* TABLE DATA public \([^ ]*\) .*$/\1/p' "$work_dir/toc" | sort > "$work_dir/actual"
missing="$(comm -23 "$work_dir/expected" "$work_dir/actual" | tr '\n' ' ')"
[ -z "$missing" ] || fail "備份檔缺少資料表：$missing"

# token 只經過 pipe 寫進 curl 的設定檔。
step='向 metadata server 取得 access token'
curl --silent --show-error --fail --max-time 30 --header 'Metadata-Flavor: Google' \
  --output "$work_dir/token" "$METADATA_ENDPOINT/computeMetadata/v1/instance/service-accounts/default/token"
sed -n 's/.*"access_token"[[:space:]]*:[[:space:]]*"\([^"]*\)".*/header = "Authorization: Bearer \1"/p' \
  "$work_dir/token" > "$work_dir/curl.conf"
[ -s "$work_dir/curl.conf" ] || fail 'metadata server 的回應沒有 access token'

# 印出 HTTP 狀態碼。ifGenerationMatch=0：只能新增，物件已存在時回 412，不會蓋掉既有的備份。
# 物件名稱只有 recent/ 或 monthly/ 加上英數與 -.，唯一要編碼的是斜線。
upload() {
  curl --silent --show-error --max-time 600 --config "$work_dir/curl.conf" \
    --output /dev/null --write-out '%{http_code}' \
    --header 'Content-Type: application/octet-stream' --data-binary "@$dump" \
    "$GCS_ENDPOINT/upload/storage/v1/b/$BACKUP_BUCKET/o?uploadType=media&ifGenerationMatch=0&name=$(printf '%s' "$1" | sed 's|/|%2F|g')"
}

# Asia/Taipei 沒有日光節約時間，用 POSIX 寫法就不必安裝 tzdata。
now="$(TZ=CST-8 date +%Y%m%d-%H%M%S)"
month="$(printf '%s' "$now" | sed 's/^\(....\)\(..\).*/\1-\2/')"
recent_name="recent/sixjars-$now.dump"
monthly_name="monthly/sixjars-$month.dump"

step="上傳 $recent_name"
code="$(upload "$recent_name")"
[ "$code" = 200 ] || fail "上傳 $recent_name 得到 HTTP $code"

# 每次都補當月的那一份：月初第一次失敗時，下一次會補上。
# 先查清單再上傳：Job 沒有刪除權限，對已存在的物件上傳可能得到 403 而不是 412，會和真的沒有權限混在一起。
step="查詢 $monthly_name"
curl --silent --show-error --fail --max-time 60 --config "$work_dir/curl.conf" --output "$work_dir/list" \
  "$GCS_ENDPOINT/storage/v1/b/$BACKUP_BUCKET/o?fields=items(name)&prefix=$(printf '%s' "$monthly_name" | sed 's|/|%2F|g')"
monthly_result='已存在'
if ! grep -q '"name"' "$work_dir/list"; then
  step="上傳 $monthly_name"
  code="$(upload "$monthly_name")"
  case "$code" in
    200) monthly_result='已新增' ;;
    412) ;; # 另一次執行剛好先寫入
    *) fail "上傳 $monthly_name 得到 HTTP $code" ;;
  esac
fi

log INFO db_backup_completed "$recent_name（$(wc -c < "$dump" | tr -d ' ') bytes，$(wc -l < "$work_dir/expected" | tr -d ' ') 張表）；$monthly_name $monthly_result"
