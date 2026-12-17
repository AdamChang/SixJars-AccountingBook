# 部署：Cloud Run 與 Neon

本文件列出把 SixJars API 部署到 Google Cloud Run（asia-east1）與 Neon PostgreSQL 的完整步驟（spec §8.4、ADR 0004、ADR 0007、ADR 0012）。
一次性設定與 migration **由使用者自己執行**；之後的部署由 GitHub Actions 在 push 版本 tag 時進行（第 7 節）。repo 與 image 裡沒有任何真實的連線字串、client secret 或 license key。

指令以 Windows PowerShell 撰寫（行尾的 `` ` `` 是換行接續）。在 bash 中，環境變數改寫成 `export 名稱=值`，行尾接續改用 `\`。

## 目錄

1. [前置準備](#1-前置準備)
2. [本機驗證 Docker image](#2-本機驗證-docker-image)
3. [Neon 資料庫](#3-neon-資料庫)
4. [Migration bundle](#4-migration-bundle)
5. [Google OAuth client](#5-google-oauth-client)
   - [前端本機開發（`ng serve`）](#前端本機開發ng-serve)
   - [本機驗證 production build 的登入與 service worker](#本機驗證-production-build-的登入與-service-worker)
6. [Secret Manager](#6-secret-manager)
7. [Cloud Run 部署](#7-cloud-run-部署)
   - [7.1 一次性 GCP 設定](#71-一次性-gcp-設定)
   - [7.2 GitHub 設定](#72-github-設定)
   - [7.3 發版](#73-發版)
   - [7.4 第一次部署之後](#74-第一次部署之後)
   - [7.5 回滾](#75-回滾)
   - [7.6 DataProtection 金鑰改用 Cloud KMS 加密（既有部署升級）](#76-dataprotection-金鑰改用-cloud-kms-加密既有部署升級)
8. [閒置與喚醒：預設不設定 Cloud Scheduler](#8-閒置與喚醒預設不設定-cloud-scheduler)
9. [首次搬家：匯入舊 Excel](#9-首次搬家匯入舊-excel)
   - [補匯前一年的 Excel](#補匯前一年的-excel)
10. [新增成員](#10-新增成員)
11. [備份與還原](#11-備份與還原)
   - [11.1 設定排程備份](#111-設定排程備份)
   - [11.2 手動備份一次](#112-手動備份一次)
   - [11.3 複製到 OneDrive](#113-複製到-onedrive)
   - [11.4 還原演練](#114-還原演練上線當天一次之後每季一次)
   - [11.5 收到備份失敗的通知時](#115-收到備份失敗的通知時)
   - [11.6 災難復原](#116-災難復原搬到另一個-postgresql)
   - [11.7 單一帳本的 JSON 備份](#117-單一帳本的-json-備份手動)
12. [安全注意事項](#12-安全注意事項)
13. [連接 Claude（遠端 MCP）](#13-連接-claude遠端-mcp)
   - [13.1 首次上線檢查清單（v1.1.0）](#131-首次上線檢查清單v110)
   - [13.2 在 Claude 加入 connector](#132-在-claude-加入-connector)
   - [13.3 使用](#133-使用)
   - [13.4 可信任的 client（CIMD host 白名單）](#134-可信任的-clientcimd-host-白名單)
   - [13.5 撤銷](#135-撤銷)
   - [13.6 疑難排解](#136-疑難排解)

---

## 1. 前置準備

| 工具 | 用途 |
|---|---|
| .NET SDK 10.0.401 以上（`global.json`） | 產生 migration bundle、執行 CLI |
| `dotnet-ef` 10.0.12 | `dotnet tool install --global dotnet-ef --version 10.0.12` |
| Docker Desktop | 本機驗證 image（第 2 節）、建置備份 image 與還原演練（第 11 節） |
| Google Cloud SDK（`gcloud`） | Secret Manager、Cloud Run、第 7.1 節的一次性設定 |
| PowerShell 7 | 執行 `scripts/` 裡的腳本 |
| `gh` CLI（選用） | 由腳本設定 GitHub variables 與 environment |
| `psql`，或 Neon console 的 SQL Editor | 建立資料庫角色 |

```powershell
gcloud auth login
gcloud config set project <gcp-project-id>
gcloud config set run/region asia-east1
# 第 7.1 節的腳本也會啟用這些 API，以及 WIF 需要的 iam、iamcredentials、sts
gcloud services enable run.googleapis.com secretmanager.googleapis.com artifactregistry.googleapis.com
```

環境變數一覽（範本見 repo 根目錄的 `.env.example`；正式環境由 `deploy.yml` 設定）：

| 變數 | 內容 |
|---|---|
| `ConnectionStrings__SixJars` | Neon 直連 endpoint 的連線字串，帶 `SSL Mode=Require`，使用 app 角色 |
| `Authentication__Google__ClientId`、`Authentication__Google__ClientSecret` | Google OAuth client |
| `MediatR__LicenseKey` | MediatR 授權金鑰（沒有設定時只記一筆 warning）；正式環境來自 GitHub secret `MEDIATR_LICENSE_KEY`，以一般環境變數提供 |
| `ASPNETCORE_ENVIRONMENT` | 正式環境為 `Production`（未設定時的預設值）。Development 以外缺少 Google 設定時，app 會在啟動時失敗（T36） |

---

## 2. 本機驗證 Docker image

Deploy workflow 每次都會在 runner 上 build image，並自動檢查 2.2（時區）與 2.3（個資）；2.5 的 `/health` 則由部署後的 smoke test 涵蓋。本節是在本機排查 image 問題用的手動步驟。2026-10-26 已在雲端 container 以注入 proxy CA 的方式 build 成功，`/health` 與 `/health/ready`（套用 migration 前 503、後 200）都實測通過。

### 2.1 建置

```powershell
docker build -t sixjars-api .
docker image ls sixjars-api
```

預期：build 成功，`docker image ls` 列出 `sixjars-api`。image 大小由 ASP.NET Core runtime image 加上發佈成果與前端 build 輸出組成，尚未實測。

image 內含前端：Dockerfile 的 `web` stage（`node:24-alpine`）在 `web/` 執行 `npm ci` 與 `npx ng build`，runtime stage 把 `/web/dist/web/browser` 複製到 `/app/wwwroot`，由後端的 `UseSpaHosting` 提供。Node 只存在於 build 階段，執行階段 image 沒有 Node；`dotnet build`／`dotnet test` 也不依賴 Node。

### 2.2 時區 `Asia/Taipei`

`/summary` 的「今天」與匯出檔名的日期都用台北時間（`TaipeiTime`），在 image 裡找不到時區資料時，這兩個功能會回 500。

```powershell
docker run --rm --entrypoint ls sixjars-api -l /usr/share/zoneinfo/Asia/Taipei
```

預期：列出該檔案。若出現 `No such file or directory`，在 `Dockerfile` 的執行階段、`USER $APP_UID` 之前加入下列內容後重新 build：

```dockerfile
RUN apt-get update \
    && apt-get install -y --no-install-recommends tzdata \
    && rm -rf /var/lib/apt/lists/*
```

### 2.3 image 內沒有個資

`reference/`（舊 Excel 帳本）已由 `.dockerignore` 排除，而且 Dockerfile 只複製 `src/` 與 `web/`。用以下指令再確認一次：

```powershell
docker run --rm --user 0 --entrypoint sh sixjars-api -c "ls /app; find / -xdev \( -name reference -o -name '*.xlsm' \) 2>/dev/null"
```

預期：`ls /app` 只有 `SixJars.*.dll` 等發佈成果與 `wwwroot`（前端），`find` 沒有任何輸出。

若 image 裡沒有 `sh`，改把檔案系統匯出後檢查：

```powershell
docker create --name sixjars-check sixjars-api
docker export sixjars-check | tar -t | Select-String -Pattern 'reference/|\.xlsm$'
docker rm sixjars-check
```

預期：`Select-String` 沒有任何輸出（在 bash 中把 `Select-String -Pattern` 換成 `grep -E`）。

### 2.4 前端與快取標頭

先依 2.5 的步驟啟動 API（容器名稱 `sixjars-api-check`，埠 8080），再檢查：

> 這個容器只用來以 `curl.exe` 檢查伺服器行為，**不能在瀏覽器裡登入**：它沒有 Google 設定（Development 下不註冊 Google scheme，`/auth/login` 會回 500）、資料庫沒跑 migration，而且只走 http，`SecurePolicy=Always` 的登入與 antiforgery cookie 不會成立。用瀏覽器開 `http://localhost:8080/` 會看到前端呼叫 `/api/me` 得到 401、整頁導向 `/auth/login` 後出現 500，這是預期行為。登入與 service worker 的驗證改用第 5 節的[方式 C](#本機驗證-production-build-的登入與-service-worker)。

```powershell
# 1. 根路徑與 deep link 都回 index.html（200、text/html）
curl.exe -i http://localhost:8080/
curl.exe -i http://localhost:8080/books/x/transactions

# 2. 從 index.html 找出雜湊檔名（main-XXXX.js、styles-XXXX.css），檢查快取標頭
curl.exe -s http://localhost:8080/ | Select-String -Pattern '(main|styles)-[A-Za-z0-9]+\.(js|css)'
curl.exe -I http://localhost:8080/main-<hash>.js

# 2b. 壓縮檢查：看回應有沒有 Content-Encoding
curl.exe -sI -H "Accept-Encoding: gzip, br" http://localhost:8080/main-<hash>.js

# 3. 入口與 service worker 檔必須 no-cache
curl.exe -I http://localhost:8080/ngsw.json
curl.exe -I http://localhost:8080/index.html
```

預期：
- `/` 與 `/books/x/transactions` 都是 `200 OK` 且內容是 `index.html`（deep link 由 `UseSpaHosting` 改寫路徑）。
- 雜湊檔（`main-*.js`、`styles-*.css`，以及 lazy chunk `chunk-*.js`）：`Cache-Control: public, max-age=31536000, immutable`。
- `index.html`、`ngsw.json`（其他非雜湊檔如 `ngsw-worker.js` 同理）：`Cache-Control: no-cache`。
- 打錯的 API 路徑（例如 `/api/nope`）維持 404，不會回 `index.html`。
- 安全標頭（第 12 節）：每個回應都有 `Content-Security-Policy`、`X-Content-Type-Options: nosniff`、`X-Frame-Options: DENY`、`Referrer-Policy`、`Permissions-Policy`、`Cross-Origin-Opener-Policy`。這個容器是 Development，**沒有** `Strict-Transport-Security`，正式環境才有。
- 壓縮：ASP.NET Core 的 static files 本身不會壓縮，本機容器預期沒有 `Content-Encoding`。部署到 Cloud Run 後用同一條指令對 `<url>/<main-hash>.js` 再檢查一次；若 Cloud Run 也沒有補上壓縮，首次載入約 590 kB 原始大小（之後由 service worker 快取提供）。請把實測結果記在這裡；目前不實作壓縮。

### 2.5 `/health`

用一個暫時的 PostgreSQL 啟動 API。沒有 Google 設定時只有 Development 能啟動，所以這裡設 `ASPNETCORE_ENVIRONMENT=Development`。
`/health` 只檢查資料庫連得上（`CanConnectAsync`），不需要 schema，所以這一步不必先跑 migration。若要用這個資料庫測試其他 API，必須先依第 4 節執行 migration bundle。

```powershell
docker network create sixjars-check
docker run -d --name sixjars-pg --network sixjars-check -e POSTGRES_PASSWORD=localonly postgres:17-alpine
docker run -d --name sixjars-api-check --network sixjars-check -p 8080:8080 `
  -e ASPNETCORE_ENVIRONMENT=Development `
  -e "ConnectionStrings__SixJars=Host=sixjars-pg;Port=5432;Database=postgres;Username=postgres;Password=localonly" `
  sixjars-api
curl.exe -i http://localhost:8080/health
docker logs sixjars-api-check
```

預期：`HTTP/1.1 200 OK`。PostgreSQL 剛啟動的幾秒內可能回 503，稍等後再試一次。

`docker logs` 裡可能看到的訊息（2026-10-04 本機實測）：
- `fail: ... relation "DataProtectionKeys" does not exist`：這一步刻意不跑 migration，app 啟動時讀不到 Data Protection 的 key 表。跑過 migration 的資料庫不會出現。
- `warn: ... XmlKeyManager[35] No XML encryptor configured`：Data Protection 的 key 以未加密的形式存在資料庫，只在產生新 key 時出現。

清除：

```powershell
docker rm -f sixjars-api-check sixjars-pg
docker network rm sixjars-check
```

---

## 3. Neon 資料庫

ADR 0007：Neon 只當成純 PostgreSQL 使用（EF Core 連線），**不使用 Neon 的 Data API、Auth 或其他附加功能**。

### 3.1 建立專案

1. 在 <https://console.neon.tech> 建立專案，Region 選離台灣最近的區域（例如 AWS Asia Pacific (Singapore)，實際可選的區域以 console 顯示為準）。PostgreSQL 版本選 17。
2. 建立資料庫 `sixjars`（或使用預設的 `neondb`，以下指令中的資料庫名稱要跟著改）。
3. **不要啟用 Data API**（專案設定裡的 Data API／REST API）。理由見第 12 節。

### 3.2 取得直連 endpoint

在 Connect 對話框中**關閉 Connection pooling**，取得直連 host（`ep-xxx.<region>.aws.neon.tech`，**不含** `-pooler`）。
app 與 migration 都使用直連 endpoint：Cloud Run 的 instance 很少，Npgsql 自己的連線池就夠用；PgBouncer 的 transaction mode 則有 session 狀態與 prepared statement 的限制（ADR 0007）。

Npgsql 格式的連線字串：

```text
Host=<ep-xxx.region.aws.neon.tech>;Port=5432;Database=sixjars;Username=<角色>;Password=<密碼>;SSL Mode=Require
```

### 3.3 建立角色：migration 用 DDL、app 只用 DML

以 Neon 預設的擁有者角色（`neondb_owner`），在 SQL Editor 或 `psql` 中執行。密碼請自行產生（例如 `openssl rand -base64 32`），不要寫進任何檔案。

```sql
-- 執行 migration 的角色：擁有 schema 物件，可以 DDL。只在部署前於本機使用，不放進 Cloud Run。
CREATE ROLE sixjars_migrator WITH LOGIN PASSWORD '<migrator 密碼>';
-- app（Cloud Run 與 CLI）使用的角色：只能讀寫資料，不能改 schema。
CREATE ROLE sixjars_app WITH LOGIN PASSWORD '<app 密碼>';

GRANT CONNECT ON DATABASE sixjars TO sixjars_migrator, sixjars_app;
-- PostgreSQL 15 起，public schema 預設不給 CREATE：只有 migrator 可以建表。
GRANT USAGE, CREATE ON SCHEMA public TO sixjars_migrator;
GRANT USAGE ON SCHEMA public TO sixjars_app;
REVOKE CREATE ON SCHEMA public FROM PUBLIC;
```

接著執行第 4 節的 migration（以 `sixjars_migrator` 連線），表才會存在。**migration 完成後**，再以 `sixjars_migrator` 連線執行下列授權：

```sql
-- 既有的表：Books、Accounts、PlanningFunds、Categories、Transactions、Postings、PlannedExpenses、
-- AuditEntries、BookMembers、DataProtectionKeys、__EFMigrationsHistory。
GRANT SELECT, INSERT, UPDATE, DELETE ON ALL TABLES IN SCHEMA public TO sixjars_app;
-- identity 欄位（例如 DataProtectionKeys.Id）的 sequence。
GRANT USAGE, SELECT ON ALL SEQUENCES IN SCHEMA public TO sixjars_app;

-- 稽核記錄是 append-only（ADR 0006）：app 只需要新增與讀取。刪除帳本也不刪稽核記錄（ADR 0010 修訂），不需要 DELETE。
REVOKE UPDATE, DELETE ON "AuditEntries" FROM sixjars_app;
-- migration 歷史只給 app 讀。
REVOKE INSERT, UPDATE, DELETE ON "__EFMigrationsHistory" FROM sixjars_app;

-- 日後 migration 新建的表與 sequence，自動給 app 同樣的 DML 權限。
ALTER DEFAULT PRIVILEGES FOR ROLE sixjars_migrator IN SCHEMA public
    GRANT SELECT, INSERT, UPDATE, DELETE ON TABLES TO sixjars_app;
ALTER DEFAULT PRIVILEGES FOR ROLE sixjars_migrator IN SCHEMA public
    GRANT USAGE, SELECT ON SEQUENCES TO sixjars_app;
```

確認 app 角色不能改 schema（以 `sixjars_app` 連線執行，預期出現 `permission denied for schema public`）：

```sql
CREATE TABLE should_fail (id int);
```

---

## 4. Migration bundle

**不在 app 啟動時自動 migrate**（spec §8.4），**也不在 deploy workflow 裡 migrate**（ADR 0012）：Cloud Run 多個 instance 同時啟動會互相競爭，app 角色本來就沒有 DDL 權限，DDL 角色的憑證也不離開本機。每次發版含 schema 變更時，在 merge 到 `master` 之後、push tag 之前（第 7.3 節），先在本機執行 bundle。漏跑時，新版的 startup probe（`/health/ready`）會擋下部署。

```powershell
# 產生自含執行檔（Windows；在 Linux／macOS 上把 -r 改成 linux-x64／osx-arm64）
dotnet ef migrations bundle `
  --project src/SixJars.Infrastructure --startup-project src/SixJars.Infrastructure `
  --self-contained -r win-x64 -o efbundle.exe --force

# 以 migrator 角色套用到 Neon（連線字串只放在這個 PowerShell session 的變數中）
$migrator = "Host=<neon-host>;Port=5432;Database=sixjars;Username=sixjars_migrator;Password=<migrator 密碼>;SSL Mode=Require"
.\efbundle.exe --connection $migrator
```

預期：依序套用 `InitialLedger` 到 `AddDataProtectionKeys`；已套用的 migration 會略過，所以可以重複執行。
第一次執行完後，回到第 3.3 節執行「migration 完成後」的授權。

---

## 5. Google OAuth client

1. Google Cloud console → APIs & Services → OAuth consent screen：User type 選 External；Publishing status 維持 Testing，並把家庭成員的 Gmail 加進 Test users。
   - 能不能登入，最終由 app 的白名單（帳本成員表，ADR 0005）決定；Test users 只是 Google 那一層的限制。
2. Credentials → Create credentials → OAuth client ID → Application type 選 **Web application**。
3. Authorized redirect URIs 加入：

   ```text
   https://<cloud-run-host>/auth/callback
   ```

   `/auth/callback` 是 T36 設定的 `CallbackPath`。Cloud Run 的網址在第一次部署（第 7 節）後才會確定；格式通常是 `https://sixjars-<專案編號>.asia-east1.run.app`。可以先建立 client，部署後再回來補上 redirect URI。
   一定要是 `https`：app 依 `X-Forwarded-Proto` 判斷原始請求的 scheme（T44 的 ForwardedHeaders），組出的 `redirect_uri` 是 https。
4. 記下 Client ID 與 Client secret，放進第 6 節的 Secret Manager。

**本機開發的登入**：登入 cookie（`__Host-sixjars-auth`）與 antiforgery cookie（`__Host-sixjars-af`）都使用 `__Host-` 前綴，瀏覽器只接受 https 發出的這類 cookie，所以本機也必須用 https 執行。有兩種登入方式：

| 方式 | 網址 | 需要加入的 redirect URI | 適用情境 |
|---|---|---|---|
| A. 直接用後端 | `https://localhost:5001` | `https://localhost:5001/auth/callback` | 後端除錯、只測 API／`/auth`（本機沒有 `wwwroot`，不會提供前端畫面） |
| B. 經 `ng serve` | `https://localhost:4300` | `https://localhost:4300/auth/callback` | 前端開發（熱重載）；`/api`、`/auth` 由 proxy 轉給後端 |
| C. 後端直接提供 production build | `https://localhost:4300` | `https://localhost:4300/auth/callback`（與 B 共用） | 部署前驗證登入與 service worker，見[下方小節](#本機驗證-production-build-的登入與-service-worker) |

表中是「要用該方式就必須註冊」的 redirect URI，不代表已經註冊；用到哪個方式，先到 OAuth client 確認對應的 URI 在清單裡，否則 Google 會回 `400 redirect_uri_mismatch`（錯誤頁的「要求詳情」會列出後端送出的 `redirect_uri`）。後端依請求的 Host 與 port 組出 `redirect_uri`，所以只要讓後端聽在已註冊的 port 上即可，不必為了本機測試新增 URI。多個 redirect URI 可以加進同一個 OAuth client。啟動後端（每種方式都需要）：

```powershell
dotnet dev-certs https --trust
$env:ASPNETCORE_ENVIRONMENT = "Development"
$env:ASPNETCORE_URLS = "https://localhost:5001"
$env:ConnectionStrings__SixJars = "Host=localhost;Port=5432;Database=sixjars;Username=postgres;Password=<本機密碼>"
$env:Authentication__Google__ClientId = "<client-id>"
$env:Authentication__Google__ClientSecret = "<client-secret>"
dotnet run --project src/SixJars.Api
```

方式 B 再接著啟動前端，見下一節。

**為什麼是 4300 而不是 Angular 預設的 4200**：這台 Windows 機器把 4150–4249 保留給系統（動態排除埠範圍），4200 會以 `EACCES` 啟動失敗。檢查指令：

```powershell
netsh interface ipv4 show excludedportrange protocol=tcp
```

排除範圍會因機器與重開機而變，若 4300 也落在範圍內，改 `web/angular.json` 的 serve port，並同步更新 Google redirect URI。

### 前端本機開發（`ng serve`）

啟動順序：

1. 先啟動後端（上面的 `dotnet run`，監聽 `https://localhost:5001`）。
2. 再啟動前端：

   ```powershell
   cd web
   npx ng serve
   ```

   開啟 `https://localhost:4300`（`ng serve` 已設定 `--ssl`，使用 dev server 自簽的憑證，瀏覽器第一次需要接受）。

`web/proxy.conf.json` 把 `/api` 與 `/auth` 轉給 `https://localhost:5001`，並設 `secure: false`（後端用的是 dev-certs 自簽憑證）。注意：

- **proxy 不要設 `changeOrigin`**。後端依請求的 Host header 組出 OAuth 的 `redirect_uri`；不改 Host，後端看到的就是 `localhost:4300`，Google 登入完成後的 `/auth/callback` 會回到 4300，再經 proxy 轉給後端，登入 cookie 才會落在前端的 origin。若設了 `changeOrigin: true`，Host 會變成 `localhost:5001`，callback 直接回到 5001，cookie 落在另一個 origin，前端永遠是未登入。
- **改了 `proxy.conf.json` 必須重啟 `ng serve`**，dev server 不會熱載入 proxy 設定。

### 本機驗證 production build 的登入與 service worker

`ng serve` 是開發模式，不會註冊 service worker；第 2 節的容器又只走 http、無法登入。部署前要在本機確認「service worker 啟用後登入仍正常」，讓後端以 https 直接提供 `ng build` 的輸出（2026-10-06 本機實測通過）：

1. 停掉 `ng serve`（它也佔用 4300）。
2. 建置前端：

   ```powershell
   cd web
   npx ng build
   cd ..
   ```

3. 沿用上面的後端環境變數，只改監聽網址，並用 `ASPNETCORE_WEBROOT` 指向 build 輸出（不要把檔案複製進 `src/SixJars.Api/wwwroot`：後端測試依賴該目錄不存在）：

   ```powershell
   $env:ASPNETCORE_URLS = "https://localhost:4300"
   $env:ASPNETCORE_WEBROOT = "<repo 路徑>\web\dist\web\browser"
   dotnet run --project src/SixJars.Api
   ```

   聽在 4300 是為了讓 `redirect_uri` 成為已註冊的 `https://localhost:4300/auth/callback`。

4. 用 Chrome 開 `https://localhost:4300` 並確認：
   - 網址列出現「安裝應用程式」。
   - DevTools → Application → Service Workers 顯示已註冊。
   - service worker 註冊後重新整理、登出、再登入，都能回到 app（`/auth/callback` 沒有被快取的 `index.html` 攔下）。
   - 用白名單外的帳號登入，停在 `/denied` 並看到說明文字。

5. 測完回到 `ng serve` 開發前，在 DevTools → Application → Service Workers 按 **Unregister**（或 Storage → Clear site data）。service worker 的範圍是「網址＋port」，留著它可能讓 4300 繼續顯示舊的 production 畫面。也記得清掉 `ASPNETCORE_WEBROOT`，並把 `ASPNETCORE_URLS` 改回 `https://localhost:5001`。

---

## 6. Secret Manager

Secret Manager 只放兩個機密（ADR 0012）。用 PowerShell 時以暫存檔傳入，避免值出現在命令列歷史中，用完立即刪除暫存檔。

```powershell
# 每個 secret 各做一次：sixjars-db（app 角色的連線字串）、sixjars-google-client-secret
notepad secret.txt     # 貼上值後存檔，結尾不要有換行
gcloud secrets create sixjars-db --replication-policy=automatic --data-file=secret.txt
Remove-Item secret.txt
```

- `sixjars-db`：`Host=<neon-host>;Port=5432;Database=sixjars;Username=sixjars_app;Password=<app 密碼>;SSL Mode=Require`（**app 角色**，不是 migrator）。
- `sixjars-google-client-secret`：OAuth client secret。
- Google Client ID 不是機密，存在 GitHub repository variable `GOOGLE_CLIENT_ID`（第 7.2 節）。
- MediatR license key 不放 Secret Manager，存在 GitHub Actions secret `MEDIATR_LICENSE_KEY`，部署時以一般環境變數交給 Cloud Run（ADR 0012：不再增加 secret version；license key 不是存取憑證）。

更新值時加一個新版本：`gcloud secrets versions add sixjars-db --data-file=secret.txt`。Cloud Run 只在 instance 啟動時讀 secret，要讓新值生效，到 GitHub Actions 重跑最近一次的 Deploy（第 7.3 節）。

讀取權只授予 runtime SA `sixjars-run`，由第 7.1 節的腳本設定。舊版文件曾經把讀取權授予 Compute Engine default service account；腳本加上 `-RemoveComputeSecretAccess` 會一併移除。

---

## 7. Cloud Run 部署

由 GitHub Actions（`.github/workflows/deploy.yml`）在 push 版本 tag 時部署（ADR 0012）：

1. 檢查 tag 指向的 commit 已在 `master` 上。
2. 重跑 `ci.yml`（後端與前端的全部測試）。
3. 以 Workload Identity Federation 登入 GCP（GitHub 不存 service account key）。
4. 在 runner 上 build image，檢查有 `Asia/Taipei` 時區檔、沒有舊 Excel，推到 Artifact Registry（版本 tag 與 commit SHA 各一個 tag）。
5. `gcloud run deploy`：runtime SA `sixjars-run`，startup probe 為 `/health/ready`，`DataProtection__KmsKeyName` 指向 `sixjars/dataprotection` KMS key。
6. smoke test：`/health` 與 `/health/ready` 都要回 200，首頁要帶 HSTS、CSP 等安全標頭。

### 7.1 一次性 GCP 設定

前提：第 1–6 節已完成。在 repo 根目錄執行（可以重複執行，已存在的資源會略過）：

```powershell
gcloud auth login
./scripts/setup-gcp.ps1 -ProjectId <gcp-project-id> -RemoveComputeSecretAccess
```

腳本建立的資源：

| 資源 | 內容 |
|---|---|
| Artifact Registry `asia-east1/sixjars` | Docker repo；cleanup policy 只保留最近 3 個版本（GCP 每天背景執行，不是 push 當下） |
| `sixjars-run@<project>.iam.gserviceaccount.com` | Cloud Run 執行身分；只能讀 `sixjars-db`、`sixjars-google-client-secret`，以及用下面的 KMS key 加解密 |
| Cloud KMS key ring `asia-east1/sixjars`、key `dataprotection` | 包住 DataProtection 金鑰（第 12 節）。software key、不自動輪替；只有 `sixjars-run` 有 `roles/cloudkms.cryptoKeyEncrypterDecrypter`。**key ring 與 key 建立後不能刪除**（只能停用或銷毀 key version），名稱也因此寫死在腳本與 `deploy.yml` |
| `sixjars-deploy@<project>.iam.gserviceaccount.com` | GitHub Actions 的部署身分：`roles/run.admin`（專案）、`roles/artifactregistry.writer`（`sixjars` repo）、對 `sixjars-run` 的 `roles/iam.serviceAccountUser` |
| Workload Identity pool `github`、provider `github-actions` | 只接受 `AdamChang/SixJars-AccountingBook` 的 `production` environment、`refs/tags/v*` 發出的 token |

腳本最後印出第 7.2 節要填的值。KMS key 的資源名稱不必設定：`deploy.yml` 由 `GCP_PROJECT_ID` 組出 `DataProtection__KmsKeyName`。

**必須先跑過這支腳本、再部署含 KMS 的版本**：app 啟動時會用 KMS 加解密一次，key 不存在或 `sixjars-run` 沒有權限，新 revision 會起不來（流量留在舊版，workflow 失敗），log 會寫 `無法以 Cloud KMS key ... 加解密 DataProtection 金鑰`。

KMS 費用（2026-12 查詢時的 GCP 價目，請以官網為準）：每個 active key version 每月約 US$0.06，加解密每 1 萬次約 US$0.03。這個 app 只在冷啟動（兩次自檢、一次載入金鑰）與每 90 天產生新金鑰時呼叫 KMS，一個月通常不到 US$0.1。不開自動輪替是因為 DataProtection 本身每 90 天就換一把新金鑰，KMS 每多一個 key version 就多一份月費，輪替 KMS key 對這裡的威脅模型幫助不大。已裝 `gh` CLI 並 `gh auth login` 時，可以加上 `-SetGitHubVariables -GoogleClientId <client-id>.apps.googleusercontent.com`，由腳本一併設定 variables 與 environment；`MEDIATR_LICENSE_KEY` 仍要自己設定。

### 7.2 GitHub 設定

在 GitHub repo 頁面 → **Settings** → 左側 **Secrets and variables** → **Actions**：

1. **Variables** 分頁 → **New repository variable**，逐一新增：

   | Name | Value |
   |---|---|
   | `GCP_PROJECT_ID` | GCP 專案 ID |
   | `GCP_WIF_PROVIDER` | `projects/<專案編號>/locations/global/workloadIdentityPools/github/providers/github-actions`（腳本會印出） |
   | `GCP_DEPLOYER_SA` | `sixjars-deploy@<project>.iam.gserviceaccount.com` |
   | `GOOGLE_CLIENT_ID` | `<client-id>.apps.googleusercontent.com` |

2. **Secrets** 分頁 → **New repository secret**：Name 填 `MEDIATR_LICENSE_KEY`，Secret 貼上 MediatR Community license key。
   也可以用 CLI：`gh secret set MEDIATR_LICENSE_KEY`（會提示貼上，值不會留在命令列歷史）。

Variables 的值在 workflow log 中看得到，只放非機密；secret 在 log 中會被遮蔽。

接著建立 environment：**Settings** → **Environments** → **New environment**，名稱 `production`：

- **Deployment branches and tags** 選 **Selected branches and tags** → **Add deployment branch or tag rule** → Ref type 選 **Tag**，Name pattern 填 `v*`。
- 不需要在 environment 裡放 secret 或 variable（都放在 repository 層級）。

WIF provider 也只信任 `production` environment 的 tag，所以這兩道限制缺一不可：沒有 environment 時，GCP 會拒絕發憑證。

### 7.3 發版

```powershell
# 1. 改動已 merge 到 master；含 migration 時，先在本機對 Neon 套用（第 4 節）
.\efbundle.exe --connection $migrator

# 2. 對 master 上的 commit 打 tag 並 push
git switch master
git pull
git tag v1.0.0
git push origin v1.0.0
```

到 GitHub 的 **Actions** 分頁看 Deploy 的進度。第一版是 `v1.0.0`，之後依改動大小遞增（`v1.0.1`、`v1.1.0`）。

- **漏跑 migration**：新 revision 的 startup probe（`/health/ready`）一直回 503，Cloud Run 不會把流量切過去，舊版繼續服務，workflow 失敗。補跑第 4 節的 bundle 後，到 Actions 對這次的 Deploy 按 **Re-run all jobs**。
- **連線字串錯誤**：症狀和漏跑 migration 一樣，startup probe 一直回 503。實際案例：`v1.0.1` 第一次部署時，`sixjars-db` 裡 app 角色的密碼打錯，每次 probe 約 450ms 就回 503，log 裡也沒有任何 EF 的 SQL。要分辨這兩種情況，看 `SixJars.Api.Health` 的 warning（`v1.0.2` 起才有）：會寫明是連不上資料庫還是漏跑 migration，連不上時附上 Npgsql 的錯誤，密碼錯是 `28P01: password authentication failed`。修法是用 `gcloud secrets versions add` 加一個正確值的新版本（第 6 節），再按 **Re-run all jobs**。
- **同一個版本重新部署**（例如更新了 secret 的值）：同樣在 Actions 對最近一次的 Deploy 按 **Re-run all jobs**，不必另打 tag。
- **migration 必須向前相容**：先 migrate、再部署，中間仍是舊版在服務；要刪欄位或改名時，分成「先加、後刪」兩次發版（ADR 0012）。
- startup probe 最多等約 130 秒，涵蓋 Neon 從暫停中喚醒的時間。

### 7.4 第一次部署之後

```powershell
$url = gcloud run services describe sixjars --region asia-east1 --format="value(status.url)"
curl.exe -i "$url/health"
curl.exe -i "$url/health/ready"
```

預期都是 `200 OK`。安全標頭可以用 `curl.exe -sI "$url/"` 檢查（smoke test 也會檢查），應該看到 `strict-transport-security: max-age=31536000` 與第 12 節列的其他標頭；也可以貼到 securityheaders.com 看評分。`/health` 是 503 代表連不上資料庫：檢查連線字串（直連 host、app 角色的帳密、`SSL Mode=Require`）與 `sixjars-run` 的 secret 權限。`/health/ready` 是 503 而 `/health` 是 200，代表還有 migration 沒套用。revision 起不來時，用 `gcloud run services logs read sixjars --region asia-east1` 查看；缺少 Google 設定時，啟動訊息會指出缺少哪個環境變數。

接著回到第 5 節，把 `$url/auth/callback` 加進 OAuth client 的 redirect URI，再以瀏覽器開啟 `$url/auth/login` 驗證登入（真實的 Google 登入只能手動驗證）。

最後檢查 service worker 不會干擾登入：首次造訪後，service worker 應已註冊（DevTools → Application → Service Workers）。接著重新整理頁面、登出、再登入一次，`/auth/callback` 與 `/denied` 的轉址都必須正常運作，不可被快取的 `index.html` 直接回應。

部署參數（在 `deploy.yml`）：

- `--allow-unauthenticated`：讓瀏覽器連得到，登入與授權由 app 自己處理（Google 登入加上帳本成員白名單）。
- `--min-instances 0`：閒置時不計費，維持在免費方案內。代價是冷啟動，見第 8 節。
- container 監聽 8080（`ASPNETCORE_HTTP_PORTS`），與 Cloud Run 預設的 `PORT=8080` 一致；**不要**另外指定 `--port`。
- `--set-env-vars`、`--set-secrets` 每次都整組覆寫：在 console 手動加的環境變數，下次部署會消失，請改 `deploy.yml`。

### 7.5 回滾

新 revision 起不來時，Cloud Run 本來就不會切流量。上線後才發現問題，手動切回上一個 revision（migration 不回滾）：

```powershell
gcloud run revisions list --service sixjars --region asia-east1
gcloud run services update-traffic sixjars --region asia-east1 --to-revisions <舊 revision 名稱>=100
```

切回後，最新的 revision 不會自動拿回流量；修正後打新的 tag，`gcloud run deploy` 會把流量切到新 revision。Artifact Registry 只保留最近 3 個版本，太舊的 revision 會因為 image 已被刪除而無法再啟動。

切回 KMS 之前的版本時要注意：舊版不認得 KMS 加密的金鑰，讀不到就會自己產生一把**明文**新金鑰、所有人被登出。回滾後若再升回來，要重做 7.6 的第 4–6 步清掉明文金鑰。

### 7.6 DataProtection 金鑰改用 Cloud KMS 加密（既有部署升級）

全新安裝照 7.1 跑腳本即可，不需要這一節。已經在線上、DB 裡有明文金鑰的部署，依下列順序**做一次**。

背景：DataProtection 金鑰同時加密登入 cookie 與 MCP 的 authorization code／access token。以前它以明文存在 `DataProtectionKeys` 表，讀得到這張表的人（DB 備份、Neon branch、任何 DB 帳號）就能偽造任何人的登入。改用 KMS 後，表裡只剩密文，解開要有 `sixjars-run` 的 KMS 權限。但**部署本身只會加密之後產生的新金鑰**，舊的明文金鑰仍會繼續使用到過期（最長 90 天），所以要手動清掉它們。

1. **啟用 KMS 並授權**（在 repo 根目錄；可重複執行，已有的資源會略過）：

   ```powershell
   gcloud auth login
   ./scripts/setup-gcp.ps1 -ProjectId <gcp-project-id>
   ```

   確認 key 與授權：

   ```powershell
   gcloud kms keys describe dataprotection --keyring sixjars --location asia-east1
   gcloud kms keys get-iam-policy dataprotection --keyring sixjars --location asia-east1
   ```

   預期：key 的 `purpose: ENCRYPT_DECRYPT`、`primary.state: ENABLED`；IAM policy 有 `serviceAccount:sixjars-run@<project>.iam.gserviceaccount.com` 的 `roles/cloudkms.cryptoKeyEncrypterDecrypter`。

2. **發版**：照 7.3 把含 KMS 的版本 merge 到 master、打 tag。workflow 成功代表新 revision 的 KMS 自檢通過（`sixjars-run` 能用這把 key 加解密）。

3. **確認新 revision 在用 KMS**：

   ```powershell
   gcloud run services describe sixjars --region asia-east1 --format="yaml(spec.template.spec.containers[0].env)" | Select-String KmsKeyName
   ```

4. **刪除明文金鑰**：在 Neon SQL Editor（預設以擁有者角色執行）或以 `sixjars_app` 連線的 `psql` 中，先看有哪些：

   ```sql
   SELECT "Id", "FriendlyName", "Xml" LIKE '%encryptedSecret%' AS encrypted FROM "DataProtectionKeys" ORDER BY "Id";
   ```

   此時應該全部都是 `encrypted = false`（新版還沒有產生新金鑰）。刪掉它們：

   ```sql
   DELETE FROM "DataProtectionKeys" WHERE "Xml" NOT LIKE '%encryptedSecret%';
   ```

5. **重啟 instance**：正在跑的 instance 還把舊金鑰留在記憶體裡（每 24 小時才重新讀 DB），會繼續用它簽 cookie。以不改設定的方式產生一個新 revision，讓所有 instance 換新：

   ```powershell
   gcloud run services update sixjars --region asia-east1 --update-env-vars "DATAPROTECTION_ROTATED=$(Get-Date -Format yyyyMMddHHmm)"
   ```

   新 instance 啟動時發現表是空的，會產生一把由 KMS 包住的新金鑰。這個環境變數 app 不會讀，只是用來觸發新 revision；下次 `gcloud run deploy` 以 `--set-env-vars` 整組覆寫時會自動消失。

6. **驗證**：用瀏覽器開網站，會被要求重新登入（舊 cookie 都失效了，屬預期），登入後再執行第 4 步的 `SELECT`，預期只有一筆、`encrypted = true`，`Xml` 裡有 `<kmsKeyName>projects/.../cryptoKeys/dataprotection</kmsKeyName>`，看不到 `<masterKey>`。

影響：

- 所有人需要重新登入一次。
- Claude 的 MCP 連線**不需要**重新連：access token 會失效，但 refresh token 只存 hash、不受影響，Claude 會自動換新的 access token（第 12 節）。若 Claude 顯示連線錯誤，到 connector 設定按一次重新連線即可。
- 之後 DataProtection 每 90 天自動換的新金鑰都會由 KMS 包住，不需要再做這一節。

**不要做的事**：不要停用或銷毀 `dataprotection` 的 key version——DB 裡的金鑰全部會解不開，效果等同清空 `DataProtectionKeys` 表（所有人登出、MCP access token 失效），而且 app 會因為啟動自檢失敗而起不來，直到 key 恢復。銷毀有排程期（預設 30 天），在期限內可以在 console 取消。

---

## 8. 閒置與喚醒：預設不設定 Cloud Scheduler

ADR 0007：**不設定定時 ping**（使用者於 2026-10-04 確認）。

| | 不 ping（預設） | 定時 ping `/health` |
|---|---|---|
| Neon compute | 閒置數分鐘後自動暫停，下次連線時自動喚醒 | 一直醒著，持續消耗免費方案的 compute 額度，可能用完 |
| Cloud Run | 縮到 0 個 instance | 每次 ping 都會喚醒一個 instance（間隔太短時幾乎不縮到 0） |
| 閒置後的第一個請求 | 較慢：Cloud Run 冷啟動加上 Neon 喚醒，約數秒 | 快 |

個人記帳一天只用幾次，數秒的冷啟動可以接受，所以預設不 ping。Supabase 時代 ping 是為了避免專案被暫停，在 Neon 上這個理由已不成立（Neon 的暫停會自動恢復）。

如果日後仍想在固定時段（例如每天早上）預先喚醒，可以只在那個時段 ping，不要整天 ping：

```powershell
gcloud services enable cloudscheduler.googleapis.com
gcloud scheduler jobs create http sixjars-wake `
  --location asia-east1 `
  --schedule "50 7 * * *" --time-zone "Asia/Taipei" `
  --uri "$url/health" --http-method GET
```

刪除：`gcloud scheduler jobs delete sixjars-wake --location asia-east1`。

---

## 9. 首次搬家：匯入舊 Excel

在本機執行 CLI，直接寫入 Neon（使用 app 角色的連線字串即可，匯入只寫資料）。整個匯入在單一 DB transaction 中，失敗時不會留下任何資料。

```powershell
$env:ConnectionStrings__SixJars = "Host=<neon-host>;Port=5432;Database=sixjars;Username=sixjars_app;Password=<app 密碼>;SSL Mode=Require"

# 1. dry run：只轉換與檢查，印出錯誤、警告、修正與筆數，不寫入
dotnet run --project src/SixJars.Cli -- import-legacy `
  --file reference/2026帳本v3.xlsm --book-name 家庭帳本 --owner-email <你的 Gmail> --dry-run

# 2. 確認報告無誤後，拿掉 --dry-run 正式匯入
dotnet run --project src/SixJars.Cli -- import-legacy `
  --file reference/2026帳本v3.xlsm --book-name 家庭帳本 --owner-email <你的 Gmail>
```

- 報告有錯誤時 exit code 為 1，不寫入任何資料；修正 Excel 後重新執行。
- 已有同名帳本時拒絕匯入。
- 成功時印出 `已匯入帳本 <BookId>`，請記下 BookId（第 10 節會用到）。
- 擁有者第一次以 Google 登入時才綁定帳號。
- 匯入後以瀏覽器登入，確認 `/api/books/<BookId>/summary?budgetMonth=202601` 等月份的數字與 Excel 一致。

### 補匯前一年的 Excel

搬家可以分好幾次做：帳本建好以後，用 `--into <BookId>` 把前一年的 Excel 接到同一本帳本最前面。補匯後期初日會往前移，帳本原有的每一天餘額都不變。要補更早的年份就再跑一次，每次往前一年。連線字串同上（app 角色即可）。

```powershell
# 1. dry run：印出報告與銜接摘要（每個帳戶的舊年度期初｜變動｜推算期末｜帳本期初｜差額｜調整），不寫入
dotnet run --project src/SixJars.Cli -- import-legacy `
  --file reference/2025記帳.xlsm --into <BookId> --dry-run

# 2a. 沒有差額：拿掉 --dry-run 正式補匯
dotnet run --project src/SixJars.Cli -- import-legacy `
  --file reference/2025記帳.xlsm --into <BookId>

# 2b. 有差額，而且確認是 Excel 本身沒接上（例如當年漏記）：加 --adjust 以「餘額調整」補齊，一樣先 dry run 看調整清單
dotnet run --project src/SixJars.Cli -- import-legacy `
  --file reference/2025記帳.xlsm --into <BookId> --adjust --dry-run
dotnet run --project src/SixJars.Cli -- import-legacy `
  --file reference/2025記帳.xlsm --into <BookId> --adjust
```

- `--into` 不能和 `--book-name`／`--owner-email` 混用；`--adjust` 只能搭配 `--into`。
- Excel 必須是帳本開始年度的前一年，交易不能晚於帳本第一天，否則報錯。不加 `--adjust` 時，銜接差額也算錯誤。
- 報告有錯誤時 exit code 為 1，整批不寫入。`--adjust` 只會把銜接差額轉成餘額調整，其他錯誤仍要先修正 Excel。
- 餘額調整的日期是原本的期初日，不計入月可用餘額與收支報表。
- 補匯期間 Web 剛好改到帳本時會發生並行衝突，重跑即可。
- 補匯後以瀏覽器確認前一年各月（例如 `summary?budgetMonth=202512`）與 Excel 一致，且原有月份的數字沒變。
- 設計與完整檢查規則見 [補匯舊年度 spec](superpowers/specs/2026-11-11-prepend-legacy-year-design.md)，README 的「跨年度補匯舊帳本」也有摘要。

用完後清除變數：`Remove-Item Env:ConnectionStrings__SixJars`。

---

## 10. 新增成員

把另一個 Google 帳號加為同一本帳的擁有者（白名單即帳本成員表，ADR 0005）：

```powershell
dotnet run --project src/SixJars.Cli -- add-member --book <BookId> --email <對方的 Gmail>
```

對方第一次登入時綁定 Google 帳號；稽核記錄中的操作者為 `cli`。
若使用 OAuth consent screen 的 Testing 模式，也要把對方加進 Test users（第 5 節）。

### 新增建立者

建立者名單讓某個 Google 帳號「沒有任何帳本也能登入」，並在 Web 自行建立空白帳本（ADR 0011）。名單與成員表各自獨立：同一個 email 可以同時是成員與建立者。

**部署順序**：名單存放在 `BookCreators` 資料表（migration `AddBookCreators`），所以必須先套用 migration bundle（第 4 節），再執行 `add-creator`；順序顛倒會因資料表不存在而失敗。

```powershell
$env:ConnectionStrings__SixJars = "<app 連線字串>"

dotnet run --project src/SixJars.Cli -- add-creator --email <對方的 Gmail>
dotnet run --project src/SixJars.Cli -- remove-creator --email <對方的 Gmail>

Remove-Item Env:ConnectionStrings__SixJars
```

- 對方第一次登入時才綁定 Google 帳號；名單不屬於任何帳本，綁定不留稽核記錄。
- 建立者在 Web 建立帳本後自動成為該帳本擁有者；每人最多擁有 5 本（刪除帳本後名額空出），CLI 匯入不受此限。
- `remove-creator` 只移除建立資格：已建立的帳本、擁有者身分都不變，已發出的登入 cookie 也不會被撤銷（仍可登入既有帳本，只是不能再建立新帳本）。
- 若使用 OAuth consent screen 的 Testing 模式，同樣要把對方加進 Test users（第 5 節）。

---

## 11. 備份與還原

資料庫每週二、週六 04:00（台北時間）自動備份（ADR 0017）：

| 位置 | 內容 | 保留 | 由誰執行 |
|---|---|---|---|
| `gs://<bucket>/recent/` | 每次一份 `sixjars-<yyyyMMdd-HHmmss>.dump` | 30 天 | Cloud Run Job `sixjars-backup` |
| `gs://<bucket>/monthly/` | 當月第一份成功的 `sixjars-<yyyy-MM>.dump` | 約半年 | 同上 |
| `OneDrive\Backups\SixJars\` | 上面兩者的複本 | 相同，且 `recent` 至少留最新 5 份；GCS 刪除時不跟著刪 | 你的電腦，每天 12:00，錯過時開機後補跑 |

檔案是 `pg_dump` 的 custom format，含整個資料庫：所有帳本（包含已刪除的資料）、成員、建立者名單、稽核記錄、MCP 授權。**沒有加密**：OneDrive 帳號要開啟兩步驟驗證，這個資料夾不可分享給任何人。Neon 內建的時間點還原只有 6 小時，只適合救剛發生的誤刪。

### 11.1 設定排程備份

前提是已完成第 7.1 節，而且 Docker Desktop 執行中。以 PowerShell 7 執行，最後會實際備份一次：

```powershell
./scripts/setup-backup.ps1 -ProjectId <gcp-project-id> -AlertEmail <你的 email>
```

- 可以重複執行。`infra/backup` 有改動時重跑一次，就會建置並換上新的 image；`deploy.yml` 不處理備份。
- 第一次執行時，剛建立的 service account 可能還沒生效而讓授權或備份失敗，等一分鐘重跑即可。
- 「超過 5 天沒有成功備份」的告警可能在剛建立時寄出一次（指標要幾分鐘後才查得到），之後會自行解除。

### 11.2 手動備份一次

大量匯入、刪除帳本或執行 migration 之前，先跑一次：

```powershell
gcloud run jobs execute sixjars-backup --region asia-east1 --wait
```

### 11.3 複製到 OneDrive

在常開機的電腦上，用**自己的 PowerShell 視窗**執行，會安裝工作排程「SixJars Backup Sync」並立即同步一次：

```powershell
./scripts/install-backup-sync.ps1 -Bucket <gcp-project-id>-sixjars-backup
```

使用你已登入的 `gcloud` 帳號，不另外產生金鑰。記錄在 `%LOCALAPPDATA%\SixJars\backup-sync\sync-backups.log`。移除用 `-Uninstall`，已下載的備份會保留。

### 11.4 還原演練（上線當天一次，之後每季一次）

把最新的備份還原到本機的暫時 PostgreSQL container，檢查後刪除，不會碰到任何既有的資料庫：

```powershell
./scripts/restore-drill.ps1
```

先設定 `$env:ConnectionStrings__SixJars`（第 9 節）的話，會另外以唯讀方式列出目前資料庫的筆數比較；備份之後又記了帳，筆數有差是正常的。

### 11.5 收到備份失敗的通知時

1. 看最近幾次執行與錯誤。`備份失敗：` 後面是失敗的步驟：

   ```powershell
   gcloud run jobs executions list --job sixjars-backup --region asia-east1 --limit 5
   gcloud logging read 'resource.type="cloud_run_job" AND resource.labels.job_name="sixjars-backup"' --freshness 7d --limit 30 --format "value(timestamp,textPayload,jsonPayload.message)"
   ```

2. 常見原因：

   | 症狀 | 處理 |
   |---|---|
   | 讀取資料表清單失敗 | 資料庫連不上或密碼已更換：檢查 `sixjars-db`（第 6 節）。值不可加引號 |
   | `pg_dump` 出現 `permission denied for table` | 新的資料表沒有授權給 `sixjars_app`：補跑第 3.3 節的 `GRANT … ON ALL TABLES` |
   | `server version mismatch` | 資料庫升了主版本：先升 `infra/backup/Dockerfile` 的 `postgresql18-client`，重跑 `setup-backup.ps1` |
   | 完全沒有執行記錄 | 檢查排程：`gcloud scheduler jobs describe sixjars-backup --location asia-east1` |
   | Windows 通知說無法列出 bucket | `gcloud` 登入過期：執行 `gcloud auth login` |

3. 修好後手動備份一次（第 11.2 節）。

### 11.6 災難復原：搬到另一個 PostgreSQL

適用於 Neon 無法使用，或資料損毀且超過 6 小時才發現。目標 PostgreSQL 的主版本要在 18 以上。

1. **選一份備份**。優先用 `recent` 最新的；資料早就壞了就用 `monthly` 往前找。有疑慮時先對它跑一次 `./scripts/restore-drill.ps1 -File <檔案>`。
2. **如果舊資料庫還連得上，先讓大家停止記帳**，避免新記的帳留在舊資料庫。
3. **建立新的資料庫與角色**：第 3.3 節的第一段 SQL。角色名稱維持 `sixjars_app`；密碼要重新產生。
4. **還原**，以擁有資料表的角色（`sixjars_migrator`，或該服務的擁有者角色）連線。會提示輸入密碼，不留在命令列歷史；任何一步失敗就整個不寫入：

   ```powershell
   docker run --rm -it -v "$env:OneDrive\Backups\SixJars\recent:/backup:ro" postgres:18-alpine pg_restore --exit-on-error --single-transaction --no-owner --no-privileges --password --dbname "host=<host> port=5432 dbname=<資料庫> user=<擁有者角色> sslmode=require" /backup/<檔名>.dump
   ```

5. **授權**：以同一個角色執行第 3.3 節的第二段 SQL（備份不含授權）。`ALTER DEFAULT PRIVILEGES FOR ROLE` 後面填步驟 4 用的角色。
6. **補 migration**：備份之後若發過含 migration 的版本，執行第 4 節的 bundle。
7. **切換正式服務**：替 `sixjars-db` 加一個新版本（第 6 節），停用舊版本，再到 GitHub Actions 重跑最近一次的 Deploy。漏了授權或 migration 時，startup probe 會擋下新 revision。
8. **確認**：`/health/ready` 回 200、登入後帳戶餘額正確，再補記備份之後的帳。
9. **讓備份跟上**：手動備份一次（第 11.2 節）。Job 讀的是同一個 secret，不必另外改設定。

資料庫裡的 DataProtection 金鑰由 KMS 包住。GCP 專案不變時，登入與 Claude 的連線都照常。**連 GCP 帳號也失效時**，另外要：

- 用新的 GCP 專案重做第 5–7 節，並在新的 Cloud Run 網址更新 OAuth redirect URI。
- 部署前在新資料庫執行 `DELETE FROM "DataProtectionKeys";`：舊金鑰已經無法解開。所有人要重新登入。
- 在 Claude 重新加入 connector（網址變了）。
- 重做第 11.1 與 11.3 節。

### 11.7 單一帳本的 JSON 備份（手動）

刪除帳本之前，或想要一份可讀的備份時使用。登入後在瀏覽器開啟：

```text
https://<cloud-run-host>/api/books/<BookId>/export/backup.json
```

會下載 `sixjars-backup-<yyyyMMdd>.json`，內容是這一本帳，包含已刪除的資料、成員與稽核記錄，**不含**建立者名單與 MCP 授權。

交易明細（給 Excel 看，**不能還原**）：`/api/books/<BookId>/export/transactions.xlsx` 或 `transactions.csv`，可加上 `?fromMonth=202601&toMonth=202612`（歸屬月份範圍，含兩端，可只給一端）。設定頁的「鎖帳日與資料」分頁也能直接選範圍下載。

還原時會經 Domain 重新驗證，損毀的備份整個不寫入。只能還原到「沒有這本帳」的資料庫；如果是空的資料庫，先完成第 4 節與第 3.3 節。

```powershell
$env:ConnectionStrings__SixJars = "<目標資料庫的 app 連線字串>"
dotnet run --project src/SixJars.Cli -- restore-backup --file <備份檔路徑>.json
```

---

## 12. 安全注意事項

- **DataProtection 金鑰以 Cloud KMS 包住再存進 DB**（2026-12-12 安全檢查 M2，第 7.6 節）：`DataProtectionKeys` 表裡只有密文，只讀得到這張表（備份、Neon branch、Neon Data API、接給 Claude 的 Neon 連線）偽造不了登入 cookie 或 MCP token，還需要 `sixjars-run` 的 KMS 權限。這只防「讀」：能**寫**這張表的人可以塞入自己產生的明文金鑰（DataProtection 會接受），所以 DB 的寫入權限仍要只給 app 與 migrator。Neon Data API 仍然不需要、也不要啟用。
  - 本機與測試（Development）沒有設定 `DataProtection__KmsKeyName` 時不加密，log 會有 `No XML encryptor configured` 的警告，屬預期。其他環境沒設定時 app 啟動失敗。
  - 把正式 DB 複製到本機（Neon branch、還原備份）時，本機讀不到 KMS 加密的金鑰，會自己產生一把新的；正式環境的 cookie 在本機本來就不該能用。
- **DataProtection 金鑰存在 DB**（spec §8.4）：Cloud Run 更換 instance 時，使用者不會被登出。不要刪除 `DataProtectionKeys` 表的資料，否則所有人都會被登出。MCP 的 authorization code 與 access token 也用同一組金鑰加密（ADR 0013）：清空這張表時，Claude 的 access token 一併失效；refresh token 只存 hash，不受影響，Claude 會自動換新的 access token。
- **登入 cookie 無法從伺服器端撤銷**：cookie 有效 14 天，且會隨使用自動延長（sliding）。被偷的 cookie 只要對方仍是成員就有效。
  - 把成員從帳本移除後，該帳號立刻拿不到帳本資料：每個請求都會查成員表。
  - 懷疑 cookie 外洩時，最徹底的做法是清空 `DataProtectionKeys` 表，讓所有 cookie 失效（所有人都要重新登入）。清空後要照 7.6 第 5 步產生新 revision，否則 instance 記憶體裡的舊金鑰最長還會用 24 小時。
- **安全回應標頭**（2026-12-12 安全檢查 M1，`Api/Infrastructure/SecurityHeaders.cs`）：每個回應都帶 `Content-Security-Policy`、`X-Frame-Options: DENY`（與 CSP 的 `frame-ancestors 'none'` 一起防止被別的網站用 iframe 嵌入騙點擊）、`X-Content-Type-Options: nosniff`、`Referrer-Policy: strict-origin-when-cross-origin`、`Permissions-Policy`、`Cross-Origin-Opener-Policy: same-origin`；正式環境另有 HSTS（一年）。MCP 同意頁維持自己更嚴格的 CSP。
  - CSP 的 `script-src 'self'` 不允許任何 inline script。Angular 的 critical CSS inlining 會插入一段 inline script，所以 `web/angular.json` 的 production 設定關掉了 `inlineCritical`；**不要把它改回來**，否則 CSP 會擋掉那段 script、整個 app 沒有樣式。
  - 前端要新增外部資源（新的字型來源、圖片 CDN、第三方 API）時，要同時改 `SecurityHeaders.ContentSecurityPolicy`，否則瀏覽器會擋下，DevTools console 會出現 `Refused to ... because it violates the following Content Security Policy directive`。
  - HSTS 讓瀏覽器記住「這個網址只走 https」一年；Cloud Run 本來就只有 https，沒有副作用。
- **角色分離**：Cloud Run 只拿到 `sixjars_app`（DML）的連線字串；`sixjars_migrator`（DDL）只在本機執行 bundle 時使用，不放進 Secret Manager 或 GitHub。
- **備份**（第 11 節）：檔案沒有加密，存取靠 GCS 的 IAM 與 OneDrive 帳號。備份用的 `sixjars-backup` 只能讀 `sixjars-db`、在備份 bucket 新增檔案與列出檔名，不能讀取或刪除既有的備份。
- **部署身分**：GitHub Actions 以 WIF 取得短期憑證，不存 service account key；WIF 只信任本 repo `production` environment 的 `v*` tag。`sixjars-deploy` 不能讀任何 secret；app 以 `sixjars-run` 執行，只能讀兩個 secret。
- **MediatR license key 以明碼出現**在 Cloud Run revision 的設定裡（專案內有 Viewer 權限的人都看得到）；它不是存取憑證，外洩只有授權問題（ADR 0012）。
- **Forwarded headers**：app 信任任何來源的 `X-Forwarded-Proto`／`X-Forwarded-For`，因為 Cloud Run 的 container 只能經由 Google 前端連到。若改成其他可以直接連到 app 的部署方式，必須改回只信任該 proxy 的 IP（見 `ForwardedHeadersSetup`）。
- **機密不進 repo**：`.env` 已列入 `.gitignore`，repo 只放 `.env.example`；`reference/`（舊 Excel，個資）永遠不可 commit，也不會進 image。
- **個資**：舊 Excel 只在本機匯入時使用；匯入完成後不需要上傳到任何地方。

---

## 13. 連接 Claude（遠端 MCP）

Api 的 `/mcp` 是遠端 MCP server（ADR 0013），預設唯讀，可以讓 Claude 讀取帳本，例如比對信用卡帳單；授權時勾選「也允許新增交易」才會開放記帳 tool（ADR 0014）。授權伺服器內建在同一個服務：使用者以原本的 Google 帳號登入，並在同意頁按下「允許」。

**前提**

- `AddMcpGrants`、`McpGrantConcurrency` 與 `McpBookkeeping` 三個 migration 已套用（第 4 節）。`McpBookkeeping` 新增 `Transactions.ExternalRef`、`Transactions.CreatedVia`、`AuditEntries.Via` 三欄與一個帶 filter 的唯一索引，皆為可為 null 的新欄位，舊版不受影響。沒套用時 `/health/ready` 回 503，新版本不會上線。
- 要連的人能登入 Web，也就是帳本成員或建立者。Claude 只看得到他本來就看得到的帳本。

### 13.1 首次上線檢查清單（v1.1.0）

MCP 第一次上線（PR #21）時逐項執行。之後的版本只要有 MCP 相關改動，也可以挑其中的 smoke test 再跑一次。

**部署前**

- [ ] PR 的 CI（`backend`、`frontend`）全綠，合併到 `master` 後執行 `git switch master; git pull`。
- [ ] 確認 migration 向前相容（先 migrate、再部署，中間仍是舊版在服務，第 7.3 節）：
  - `AddMcpGrants` 只新增 `McpGrants` 表，舊版不會碰到。
  - `McpGrantConcurrency` 只改 model：xmin 是 PostgreSQL 的系統欄位，DB 實際上不會變更（寫法和 `AddConcurrencyTokens` 一樣）。
- [ ] 以 migrator 角色套用 bundle（第 4 節），預期最後兩行是 `AddMcpGrants` 與 `McpGrantConcurrency`。
- [ ] **確認 app 角色對新表有 DML 權限**。第 3.3 節的 `ALTER DEFAULT PRIVILEGES` 理論上已涵蓋，但上線後才新增的表值得驗一次。在 Neon SQL Editor 執行：

  ```sql
  SELECT has_table_privilege('sixjars_app', '"McpGrants"', 'SELECT,INSERT,UPDATE');
  ```

  預期是 `true`。如果是 `false`，第一次以 code 換 token 時會 500：補跑第 3.3 節的 `GRANT SELECT, INSERT, UPDATE, DELETE ON ALL TABLES IN SCHEMA public TO sixjars_app;`。
- [ ] Google OAuth client **不需要**新增 redirect URI：`/oauth/authorize` 的登入沿用既有的 `/auth/callback`。

**部署**

- [ ] 打 tag：`git tag v1.1.0; git push origin v1.1.0`，再到 Actions 看 Deploy。startup probe 最多等約 130 秒。
- [ ] Smoke test，確認 discovery 與保護正常：

  ```powershell
  $url = gcloud run services describe sixjars --region asia-east1 --format="value(status.url)"
  curl.exe -i "$url/health/ready"                                     # 200
  curl.exe -i -X POST "$url/mcp"                                      # 401，WWW-Authenticate 含 resource_metadata
  curl.exe -s "$url/.well-known/oauth-protected-resource/mcp"         # resource = $url/mcp、authorization_servers = [$url]
  curl.exe -s "$url/.well-known/oauth-authorization-server"           # client_id_metadata_document_supported: true，沒有 registration_endpoint
  curl.exe -i "$url/oauth/authorize?client_id=https://evil.example/x" # 400 錯誤頁，沒有 Location
  ```

- [ ] 既有功能沒被影響：瀏覽器開 `$url`，Web 登入、記帳頁、預算頁正常；`/books/...` 的 deep link 仍回 SPA（SPA fallback 的前綴清單有改過）。

**Claude 端到端**

- [ ] 先開一次 `$url/health/ready` 暖機。Claude 對 token 端點只等 10 秒，Cloud Run 冷啟動加上 Neon 喚醒可能超過。
- [ ] 依第 13.2 節加入 connector，按 **Connect**。同意頁應顯示 `claude.ai`、你的 email 與紅框的防釣魚提醒；按「允許」後 connector 顯示已連線。如果同意頁顯示「不受信任的應用程式」，見第 13.4 節。
- [ ] 附上信用卡 PDF 帳單請 Claude 比對。確認它依序呼叫 `list_books` → `list_accounts` → `list_account_transactions`，輸出有 A–G 分組與差異分解，結果和舊 Excel 的比對 sheet 大致一致。
- [ ] Claude 手機 app 開同一個 connector，問一個簡單的問題（例如「列出我的帳本」）。
- [ ] 撤銷驗證（第 13.5 節）：撤銷後 Claude 呼叫 tool 會要求重新 Connect，重新 Connect 後恢復正常。
- [ ] 記帳驗證（第 13.3 節）：重新 Connect 並勾選「也允許新增交易」，用一封真實信件請 Claude 試記一筆，再確認來源：交易 API 回傳的該筆 `createdVia` 為 `mcp:claude.ai`、`externalRef` 有值（網頁的「Claude」標記待前端計畫 `2026-11-01-mcp-bookkeeping-frontend` 完成後才有，在此之前看不到標記不代表部署失敗）。

**部署後**

- [ ] 觀察 15 分鐘 Cloud Run log：沒有 500、沒有 `DbUpdateException`。
- [ ] Neon 的 `McpGrants` 有剛才授權的資料列，撤銷過的那筆 `RevokedAt` 有值。
- [ ] 把實際的 CIMD host，以及比對結果和 Excel 的差異，記到 `docs/superpowers/plans/2026-10-30-mcp-server.md` 的「手動驗證」一節，作為之後調整 prompt 的依據。

**回滾**

| 觸發條件 | 處理 |
|---|---|
| 新 revision 的 `/health/ready` 一直回 503，Deploy 失敗 | Cloud Run 不會切流量，舊版繼續服務。依第 7.3 節分辨是漏跑 migration 還是連線問題，修好後按 **Re-run all jobs** |
| 上線後 **Web 既有功能**壞掉（登入、記帳、SPA deep link） | 依第 7.5 節切回上一個 revision |
| 只有 **MCP／Claude connector** 有問題，Web 正常 | **不要回滾**：MCP 是獨立的新路徑，不影響現有使用者。直接修，發 `v1.1.x` |
| 懷疑 token 外洩或授權被濫用 | 依第 13.5 節撤銷 |

回滾不會回退 migration。切回舊版時 `McpGrants` 表留著也不影響舊版；Claude 那邊會因為 `/mcp` 不存在而連線失敗，這是預期的。

### 13.2 在 Claude 加入 connector

1. claude.ai → **Customize → Connectors → Add custom connector**。
2. URL 填 `https://<cloud-run-網址>/mcp`。OAuth Client ID 與 Secret 留空：Claude 會以 CIMD 自動辨識自己。
3. 按 **Connect**。彈出視窗會轉到 Google 登入（已登入就略過），然後顯示同意頁，按「允許」。
4. 網頁版、Desktop、手機版共用同一個 connector。

Claude Code：

```powershell
claude mcp add --transport http sixjars https://<cloud-run-網址>/mcp
```

接著在 Claude Code 裡執行 `/mcp` 完成登入。Claude Code 使用 `localhost` 的 loopback redirect，伺服器比對時會忽略 port。

### 13.3 使用

附上信用卡 PDF 帳單，請 Claude「比對國泰 Combo 卡 8/14–9/15 的帳單」。Claude 會依 server 提供的比對規則（A–G 分組）列出差異。也可以直接選用 prompt `reconcile_credit_card_statement`。

**記帳（寫入）**

- 預設唯讀。在同意頁勾選「也允許新增交易」（預設不勾）的授權才有 `ledger:write`，Claude 才會看到 `add_transaction`。沒勾時請它記帳，它會說做不到。
- **既有連線**不會自動升級：在 claude.ai 移除舊的 connector，重新加入（第 13.2 節）並勾選該核取方塊。
- 貼上信件或明細，選用 prompt `record_transactions`：Claude 先列表格請你確認，確認後才新增。同一封信再處理一次，會因來源識別碼相同而回報重複、略過。
- 每日寫入上限由 `Mcp__MaxWritesPerDay` 控制，**可省略**，預設 15（每個使用者＋client host，以台北時間的日界線計算）。要調整時寫進 `deploy.yml` 的 `--set-env-vars`（理由同第 13.4 節）：

  ```text
  ##Mcp__MaxWritesPerDay=30
  ```

### 13.4 可信任的 client（CIMD host 白名單）

只接受 `client_id` host 在白名單裡的 client，預設只有 `claude.ai`。官方文件沒有寫明 Claude 網頁版的 CIMD 網址，所以第一次 Connect 時，同意頁可能顯示「不受信任的應用程式」。

**找出實際的 host**：host 不在白名單時，伺服器不會去抓文件，也不會寫 log。要從瀏覽器看：在 Connect 彈出的視窗裡，看網址列 `/oauth/authorize?...` 的 `client_id` 參數（URL 編碼過，`https%3A%2F%2F` 就是 `https://`），取出其中的 host。

**加入白名單**：一定要改 `.github/workflows/deploy.yml`。`--set-env-vars` 每次部署都會整組覆寫，在 Cloud Run console 手動加的值，下次部署就會消失（第 7.4 節）。在既有的 `--set-env-vars` 字串最後接上：

```text
##Mcp__AllowedClientIdHosts__0=claude.ai##Mcp__AllowedClientIdHosts__1=<實際 host>
```

有設定時會整個取代預設值，所以 `claude.ai` 要自己列出來。改完後發一個 patch 版本（例如 `v1.1.1`），再重新 Connect。

- 只加入你確認屬於 Anthropic 的 host：白名單決定了誰能拿到授權，也決定伺服器會對哪些 host 發出請求。
- 本機用 MCP Inspector 測試時，把它的 host 寫進 `.env`（`.env.example` 有範例），不要放進正式環境的 workflow。

### 13.5 撤銷

```powershell
$env:ConnectionStrings__SixJars = "<DML 角色的連線字串>"
dotnet run --project src/SixJars.Cli -- revoke-mcp-access --email someone@example.com
```

撤銷立即生效：access token 每次請求都會檢查授權，refresh token 也換不到新的。之後要再用，在 Claude 重新 Connect 即可。

要一次撤銷所有人的授權，在 Neon 執行：

```sql
UPDATE "McpGrants" SET "RevokedAt" = now() WHERE "RevokedAt" IS NULL;
```

### 13.6 疑難排解

- **Claude 顯示「Couldn't reach the MCP server」**：用 `curl -i -X POST https://<網址>/mcp` 確認回 401，而且 `WWW-Authenticate` 含 `resource_metadata`。再確認 `https://<網址>/.well-known/oauth-protected-resource/mcp` 回得出 JSON。
- **同意頁顯示「不受信任的應用程式」**：Claude 送來的 `client_id` host 不在白名單，見第 13.4 節。
- **同意頁顯示「無法確認應用程式的身分」**：host 在白名單，但抓不到 CIMD 文件，或文件中的 `client_id` 與網址不符。到 Cloud Run 的 log 找 `無法取得 CIMD 文件` 或 `CIMD 文件 ... 回應` 的 warning。
- **按「允許」後 Claude 顯示授權失敗，log 有 500**：通常是 app 角色沒有 `McpGrants` 的權限，見第 13.1 節的 `has_table_privilege` 檢查。
- **第一次 Connect 逾時**：冷啟動（`--min-instances 0`）加上 Neon 喚醒可能超過 Claude 對 token 端點的 10 秒限制。先開一次 `/health/ready` 暖機，再重新 Connect。
