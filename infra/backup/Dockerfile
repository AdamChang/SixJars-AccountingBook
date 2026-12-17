# 資料庫備份 Job 的 image（ADR 0017）。由 scripts/setup-backup.ps1 建置，不在 deploy.yml 裡。
# pg_dump 的主版本不可低於資料庫（正式環境是 PostgreSQL 18），否則會拒絕匯出；資料庫升主版本時這裡要先升。
FROM alpine:3.23

RUN apk add --no-cache curl postgresql18-client \
    && adduser -S -D -H -s /sbin/nologin backup

# 不用 COPY --chmod：Testcontainers 以傳統 builder 建置測試用的 image，不支援 BuildKit 語法。
COPY backup.sh /usr/local/bin/backup
RUN chmod 0555 /usr/local/bin/backup

USER backup

ENTRYPOINT ["/usr/local/bin/backup"]
