# 每週兩次以 pg_dump 備份到 GCS，再由使用者的電腦複製一份到 OneDrive

取代 ADR 0004 與 ADR 0007 中「備份由使用者手動執行」的決定；兩者的其他決定不變。使用者於 2026-12-17 確認。

正式資料庫在 Neon 免費方案上，時間點還原只有 6 小時，而且和資料放在同一家廠商：方案取消、帳號被停用或廠商出事時救不回來。手動下載 JSON 的前提是有人記得做。

做法：Cloud Scheduler 在每週二、週六 04:00（台北時間）觸發 Cloud Run Job（`infra/backup`），以 `pg_dump` 匯出整個資料庫，確認檔案讀得回來、所有資料表都在，再上傳到私有的 GCS bucket。`recent/` 保留 30 天，每月第一份成功的備份另存到 `monthly/`，保留約半年。使用者電腦上的工作排程每天把新檔案下載到 OneDrive，GCP 帳號出事時還有這一份。

接受的條件：最壞遺失 3 到 4 天的記帳；復原是人工照手冊進行，目標半天到一天；費用每月 US$1 以內。

## Considered Options

- **只放 GCS**：少維護一條路徑，但 app、登入與備份都在同一個 Google 帳號，單點風險只是從 Neon 換成 GCP。
- **以 GitHub Actions 排程執行**：設定較少。但 public repo 連續 60 天沒有活動時排程會自動停用，正是備份最怕的無聲停止；另外要讓 GitHub 拿到資料庫憑證。
- **只在使用者的電腦執行**：沒開機就沒有備份。電腦只負責第二份，錯過時下次開機會補上。
- **異地那份直接上傳到另一家儲存服務（例如 Cloudflare R2）**：全自動，但多一個帳號與一組長期憑證，而且 Secret Manager 的免費額度只剩一個 version。如果這台電腦變成很少開機，應該改用這個做法。
- **排程匯出現有的 JSON 備份**：可讀，還原時會經 Domain 重新驗證。但只含單一帳本，不含建立者名單與 MCP 授權；每加一張表都要改備份程式，還原也依賴當時的程式碼。`pg_dump` 的檔案任何 PostgreSQL 都能接手。JSON 保留為手動的第二手段。
- **以公鑰加密備份**：OneDrive 帳號外洩時帳目不會跟著外洩，但私鑰遺失等於所有備份作廢。使用者選擇不加密，靠 GCS 的 IAM、OneDrive 帳號的兩步驟驗證與不分享資料夾。DataProtection 金鑰在資料庫裡已經由 KMS 包住（ADR 0016），拿到備份也偽造不了登入。
- **每次備份後自動還原驗證**：最嚴謹，但 image 與 Job 都變複雜。改為每次完整讀一遍備份檔並核對資料表，加上 CI 的匯出再還原測試與每季一次的人工演練（`scripts/restore-drill.ps1`）。
- **Terraform**：repo 沒有其他 Terraform，維持與 `setup-gcp.ps1` 相同、可重複執行的腳本。

## Consequences

- 沒有新增資料庫角色或 secret：Job 沿用 `sixjars-db`（`sixjars_app`，DML）。代價是備份身分拿到的連線字串也能寫入；它是專用的 service account，只執行這個 image。
- Job 在 bucket 只能新增檔案與列出檔名，不能讀取內容、覆寫或刪除既有備份。列出檔名是為了判斷當月那份是否已存在。
- 備份不含角色、授權與 extension。還原到新資料庫後要重做 `docs/deploy.md` §3.3 的角色與授權。
- 日後新增的資料表會自動備份，但 `sixjars_app` 必須有 SELECT 權限，否則整個 Job 失敗並寄出告警。
- `pg_dump` 的主版本不可低於資料庫。Neon 升 PostgreSQL 主版本之前，要先升 `infra/backup/Dockerfile`。
- 兩個告警：Job 或排程有 ERROR log；超過 5 天沒有成功的執行（涵蓋「根本沒執行」）。OneDrive 那一端由同步腳本自己檢查並跳出 Windows 通知；電腦或該工作排程整個停掉時不會有通知。
- OneDrive 端不跟著 GCS 刪除檔案，保留期限由同步腳本自己執行，並且至少保留最新 5 份。
- Cloud Scheduler 每個帳單帳戶有 3 個免費 job，超過的每個每月 US$0.10；Google 公告 Cloud Monitoring 的告警最快 2027-09 起收費。兩者都在預算內。
- ADR 0010 否決「刪除帳本時由伺服器端自動備份」的理由之一是沒有 object storage。現在有了，但刪除前仍以使用者下載 JSON 為準：排程備份最多晚 4 天，不保證含有刪除前的最後狀態。
