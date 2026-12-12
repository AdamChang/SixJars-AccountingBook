# DataProtection 金鑰以 Cloud KMS 包住再存進 DB，encryptor 自己寫

DataProtection 金鑰同時加密登入 cookie 與 MCP 的 authorization code／access token（ADR 0005、ADR 0013）。原本它以明文存在 `DataProtectionKeys` 表，讀得到這張表的人（DB 備份、Neon branch、任何 DB 帳號、Neon Data API）就能偽造任何人的登入（2026-12-12 安全檢查 M2）。改成以 Google Cloud KMS 的對稱 key（`asia-east1/sixjars/dataprotection`）包住後才寫入：表裡只剩密文，解開要有 runtime service account `sixjars-run` 的 `roles/cloudkms.cryptoKeyEncrypterDecrypter`。encryptor／decryptor 自己寫（`Api/Infrastructure/KmsDataProtection.cs`），直接呼叫 GA 的 `Google.Cloud.Kms.V1`。金鑰仍存在 DB（ADR 0005 的理由不變），只多一層包裝。

## Considered Options

- **`Google.Cloud.AspNetCore.DataProtection.Kms` 套件（`ProtectKeysWithGoogleKms`）**：正是這個用途，但停在 2022 年的 `1.0.0-alpha04`，依賴 DataProtection 6.0 與很舊的 `Kms.V1`。登入的根金鑰不該押在沒人維護的 alpha 套件上；自己寫的部分只有「XML 轉 bytes → KMS Encrypt → base64」，密碼學本身仍由 KMS 負責，約 100 行且可以用假 cipher 完整測試。
- **憑證放 Secret Manager，用 `ProtectKeysWithCertificate`**：不多一個 GCP 服務，但等於把另一把私鑰放進 Secret Manager 再交給 app；私鑰會出現在 app 記憶體與 secret version 裡，輪替時要自己管理新舊憑證並存的期間。KMS 的 key 永遠不離開 Google，權限可以只給單一 service account。
- **金鑰改存 GCS 或 Secret Manager，不放 DB**：解決的是「誰讀得到儲存位置」，但 DB 備份外流的問題沒變成更好，反而多一個要授權的儲存位置；KMS 包住之後放哪裡都一樣安全。
- **不做，只靠 DB 權限控管**：已有 DDL/DML 角色分離，但 Neon branch、備份與接給 Claude 的唯讀 DB 連線都讀得到這張表，攻擊面比 app 本身大。

## Consequences

- 只防「讀」：DataProtection 仍會接受明文金鑰，能**寫** `DataProtectionKeys` 的人可以塞自己的金鑰。能寫 DB 的人本來就能直接改帳本，不另外防。
- 非 Development 環境沒有設定 `DataProtection__KmsKeyName` 時 app 啟動失敗；設定了但 KMS 不可用（key 不存在、沒權限）時，啟動自檢（`KmsStartupCheck`）讓 app 起不來。沒有自檢的話，DB 裡還是明文金鑰時要到約 90 天後產生新金鑰才會用到 KMS，錯誤會被藏好幾個月。代價是每次冷啟動多兩次 KMS 呼叫。
- `IXmlEncryptor`／`IXmlDecryptor` 只有同步介面，KMS 呼叫因此是同步的；只發生在啟動、載入金鑰環（每 24 小時）與產生新金鑰時，不在一般請求的路徑上。
- 解密一律用目前設定的 KMS key（金鑰 XML 裡的 `kmsKeyName` 只供排查）：換成另一把 KMS key 時舊金鑰解不開，效果是所有人重新登入一次，不會遺失帳本資料。
- KMS key 不自動輪替：DataProtection 自己每 90 天換金鑰，KMS 每多一個 key version 就多一份月費。KMS 的 key ring 與 key 建立後不能刪除；銷毀 key version 等於所有人登出且 app 起不來，直到 key 恢復。
- 本機與測試（Development）不設定 KMS，維持明文、不需要 Google 憑證。
- 既有部署升級要手動刪除舊的明文金鑰並重啟 instance（`docs/deploy.md` §7.6），否則舊金鑰會繼續用到過期。
