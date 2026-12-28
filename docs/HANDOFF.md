# FastPdf 交接

**接力棒：** 進行中，Codex（2026-12-28 23:56 UTC+8 核對）。1.8.2 在 `claude/project-thread-mg5att` 整合（核對至 `34b40b4`）。並行的主線文件維護為進行中（送審凍結）。以含[維護首筆提交](https://github.com/cct08311github/fast-pdf/commit/7fd28b763c82c6f9a1a6e7a6172391ad957339be)的 `codex/workflow-cleanup` → `main` PR 核實合併與完工紀錄。之後由 1.8.2 原負責人同步到整合分支。頁碼修正已由 [PR #34](https://github.com/cct08311github/fast-pdf/pull/34) 併入 `main`。接手前先核對該任務最新的交接文件，1.8.2 合併後從 `main` 接續。

接手與交棒見 [AGENTS.md](../AGENTS.md)，合併與分支清理依[工作方式](workflow.md)辦理。

## 現況

- [#33](https://github.com/cct08311github/fast-pdf/issues/33) 頁碼清單只接受一般或全形數字、原有分隔符號與符號周圍的空白。數字間有空白、隱形記號、上標或圈號時停止解析，不把兩個數字接成另一頁。舊版 9 個案例與初修後 2 個額外案例重現誤選，現有 39 項頁碼測試通過。macOS 共 365 項，236 通過、3 項既有失敗、126 項略過。Windows 驗收與審查見該票。

- [#25](https://github.com/cct08311github/fast-pdf/issues/25) 的修正以同一位置判定表格與儲存格的上下界。表外的標題和附註交回段落處理，欄位左右的標籤維持原有的高度重疊判斷。首輪 9 項新測試在舊程式有 5 項失敗，補足單格、偏位標籤、空表、合併儲存格與推斷欄位後，新增 19 項及全部 32 項 Word 測試通過。合成 PDF 的內容未變，已核對輸出 DOCX 的段落及表格，未在 Microsoft Word 實機開啟。[首輪 Windows 驗收](https://github.com/cct08311github/fast-pdf/actions/runs/52059926004) 337 項全過，32 位元預覽截圖受遮擋。整合 [#27](https://github.com/cct08311github/fast-pdf/pull/27) 並加入 3 項推斷欄列邊界測試後，macOS 單次跑完 340 項，211 通過、3 項既有字型與文字選取差異、126 略過。原有 321 項逐項結果與 1.8.1 一致。最新 Windows 結果見 [PR #28](https://github.com/cct08311github/fast-pdf/pull/28)。

- 1.8.1 從 [1.8.0](https://github.com/cct08311github/fast-pdf/releases/tag/v1.8.0)（`aff9db9`）接續。1.8.0 的工具互開及固定的共用庫提交維持不變。發佈與正式下載核對結果見 [#20](https://github.com/cct08311github/fast-pdf/issues/20)。
- 遇到錯誤時，使用「⋯」→「時間與錯誤紀錄」查看說明。請只取出 `%LOCALAPPDATA%\FastPdf\errors.log` 及需要時的 `errors.previous.log`，每份上限 256 KiB。一般取消和密碼提示不算錯誤。使用者資料夾還有開檔歷史，不能整個傳送。
- `ProblemLog` 只記錄 UTC 時間、版本、階段、例外類型或數值代碼和可取得的堆疊位置。致命例外同步寫入，程式無法執行處理常式時，下次開啟可能只有 `Interrupted` 和前次啟動時間。不能據此判斷是斷電、強制關閉或哪個元件故障。經 UAC 提權時不寫入這份日誌。無寫入權限、磁碟已滿、寫入鎖逾時或啟動過早中止時可能沒有紀錄。
- [Windows Server 2025 驗收](https://github.com/cct08311github/fast-pdf/actions/runs/51975846524) 的 `70dccdc` 使用 .NET SDK 10.0.116，321 項全過。另以實際檢視器驗證開檔失敗、同窗恢復、強制結束、重啟及正常關閉。獨立 Native AOT 探針驗證背景致命例外、兩程序同時輪替與連結目錄拒寫，探針不放入下載檔。
- 同機交替開啟 300 頁檔案，1.8.0 與候選版各模式各 21 次，首頁中位數為一般繪製 98 → 97 毫秒、顯示卡繪製 169 → 173 毫秒，候選版採用首頁預讀 42/42 次。macOS 逐項比對，原有 305 項與 1.8.0 同樣有 3 項失敗、126 項略過，新增 16 項日誌測試全過。
- 1.8.0 的比較基準是 1.7.1（2026-12-24，`fcb9a16`）。Fable 與 Gemini 對 1.7.1 的完整審查、安全審查與複查都已完成。
- 原訂的十項新功能在 1.7.0 全部完成。各版內容見 `tools/release-notes.md`。
- 已用 Git 子模組固定 `fast-common` 的 [`721c7cd`](https://github.com/cct08311github/fast-common/commit/721c7cd3b522998f06b1bd09e222fada591d35af)。先執行 `git submodule update --init --checkout fast-common`，再依 README 還原。Windows 建置檢查子模組自己的建置設定，並將授權文字放入下載檔。
- 開發 1.8.0 時，1.7.1 的 Windows 記錄是 274 項通過。非 Windows 環境曾遇到原生程式中斷。改用同版 PDFium、固定順序循序測試，基準版的 274 項和工作分支的對應結果一致，包含 3 項字型與文字選取差異和 124 項略過。新增 29 項通過、2 項需要 qpdf。正式結果以 Windows 完整測試為準。

- [#26](https://github.com/cct08311github/fast-pdf/issues/26) 的 [PR #27](https://github.com/cct08311github/fast-pdf/pull/27) 只調整繪製佇列測試。由同一工作執行緒排入背景工作並發出取消要求後才開始繪製。每個背景工作結束前都保留像素陣列，並等候取消、完成與可見頁繪製後才關閉文件。macOS arm64 指定測試連跑 12 次通過。Debug、Release 各完整跑兩輪，均完成 321 項，每輪 192 通過、3 失敗、126 略過，與 1.8.1 基準逐項一致。

## 1.8.0 的 Windows 驗收紀錄

八輪的提交、測試數與首頁繪製量測見[原始驗收表](https://github.com/cct08311github/fast-pdf/blob/bf6739f7c67ed79aebcb047d22626df682e158db/docs/HANDOFF.md?plain=1#L25-L40)。第一輪後把相鄰頁預讀與背景工作延到首頁顯示後。後續增加兩份文件一起換檔、密碼取消後重試、連線重新確認、啟動只開一次、儲存期間收到請求及取消合併的檢查。1.8.0 的驗收見 [PR #19](https://github.com/cct08311github/fast-pdf/pull/19)。

## 1.8 已實作的行為

- 依 [共用協定](https://github.com/cct08311github/fast-common/blob/721c7cd3b522998f06b1bd09e222fada591d35af/protocol/SPEC.md) 在解析檔名前處理 `--capabilities` 和 `--request`。提供 `open`、`compare`、`merge`、`word`、`batch`、`find`、`show`，不提供 `search`。接收後先回覆，視窗再處理。提高權限時停用互開。
- 一般雙擊開檔時先建立管道。已有視窗時轉交，只有確定還沒送出才自行開窗。送出後沒有收到回覆時提示使用者，避免重送。保留本機檔案的首頁預讀。
- 在實際讀取前檢查伺服器與映射磁碟。延遲載入和重試時重新確認。暫存開啟不新增歷史或還原資料，遇到同一路徑的頁籤就沿用文件，保留已有的修改和先前的閱讀位置紀錄。
- 轉 Word 單檔用轉檔視窗，多檔用批次視窗。保留原視窗的輸入與結果。收到新請求時不執行搜尋、差異比對、合併、轉檔或儲存。使用者開始工作後，qpdf 由標準輸入讀取檔案清單。
- 收到帶檔案的請求時，先等進行中的修改、儲存與另存新檔結束，再依最新檔名找頁籤。單獨叫出視窗不必等。啟動時清理缺檔頁籤會保留使用者已選取或其他工具已要求開啟的頁籤。

## 發版審查

FastPdf 每次正式發版前，須依 `ai-review` 技能完成該版全部程式碼及安全審查，複查修正並通過。記錄審查方、提交範圍、結果、Windows 驗收及發版後核對。會自動發佈的合併須先取得使用者對該版本的同意。共用庫沿用自己的規則。

完整審查依模組分組，核對每個檔案及固定共用庫版本。複查涵蓋上次完成審查後的全部差異。

1.8.1 的獨立程式碼及安全審查由 Gemini 完成。首輪按 14 個模組檢視 `c1c94d5` 的 194 個專案檔案與固定的 15 個共用協定相關檔案，複查至 `bab4965`，再審查 `aff9db9..cb4e354` 的完整變更，之後複查 `cb4e354..70dccdc`。修正並驗證跨程序輪替、正常結束的標記、多層新目錄、不同語系的堆疊過濾、巢狀取消及操作失敗的回報。同一筆紀錄中，重複引用的例外群組只處理一次，混合群組優先記錄第一個實際錯誤。最終提交與文件複核見 [PR #21](https://github.com/cct08311github/fast-pdf/pull/21)。

1.8.0 發佈前，Gemini 分 12 組審查了 `9e316ba` 的 187 個專案檔案與 15 個共用程式庫檔案，並逐次複查程式與測試差異至 `80c0913`。Claude 與 Fable 未出具該版意見。

[fast-common PR #9](https://github.com/cct08311github/fast-common/pull/9) 已對齊 Windows 檔案資訊欄位，Gemini 已複查 `721c7cd` 的程式與測試差異。[共用庫的 Windows 協定測試](https://github.com/cct08311github/fast-common/actions/runs/51944482905/job/160602277433) 13 項全過，包含原檔與副本判定、等待及 C#、Rust 互通。FastOcr 嚴格隔離另見 [共用庫 #10](https://github.com/cct08311github/fast-common/issues/10)。FastPdf 僅引用 Fast.Protocol，沒有封裝該讀取程式。

## 給 Claude 的協作說明

- 共用庫 [PR #9](https://github.com/cct08311github/fast-common/pull/9) 的歷程見該 PR。FastPdf 1.8.1 仍固定 `721c7cd`，該提交已由 fast-common 的 `main` 保留，已從 `v1.8.1` 全新還原子模組確認。[共用庫 #10 的交接文件](https://github.com/cct08311github/fast-common/blob/ac0fd93babe5e75aeb06ac8884e0e627e8d0406f/docs/HANDOFF.md)（`ac0fd93`）記錄協定檢查、FastOcr 驗收與待辦。共用庫整合由 Claude 負責。其他工具的固定提交沒有跟著更新。
- FastPdf 從 1.8.0 起使用共用協定第 1 版。其他工具先查程式檔的版本資源，確認支援才呼叫 `--capabilities`。依回覆顯示操作，避免把新參數當成檔名。未收到回覆時請勿自動重送。
- 若要更新共用庫，先比對 `protocol/`、建置設定與授權。以 Windows 協定的原檔、副本、逾時及跨語言測試確認相容，再跑 FastPdf 的 Native AOT 轉交、暫存、頁籤還原及啟動測試。FastPage 的設計和隔離驗證另行協調。

## 下一步

1. [PR #21](https://github.com/cct08311github/fast-pdf/pull/21) 保留 1.8.1 的 Windows 驗收與同機比較。[#20](https://github.com/cct08311github/fast-pdf/issues/20) 記錄合併後的 `main` 建置、正式版 ZIP、SHA-256 與來源證明。操作檢查只在全新的隔離環境執行，`check-diagnostics.ps1` 只在 GitHub 託管的 Windows 測試機執行。
2. 2026-12-28 已取得使用者同意，FastPdf 1.8.2 通過全部關卡後合併並自動發佈。相對 `v1.8.1` 的範圍包含主線已合併的 [#25](https://github.com/cct08311github/fast-pdf/issues/25)、[#26](https://github.com/cct08311github/fast-pdf/issues/26)、[#33](https://github.com/cct08311github/fast-pdf/issues/33)，已在交接分支整合的 [#22](https://github.com/cct08311github/fast-pdf/issues/22)、[#29](https://github.com/cct08311github/fast-pdf/issues/29)、[#31](https://github.com/cct08311github/fast-pdf/issues/31)、[#32](https://github.com/cct08311github/fast-pdf/issues/32)。以交接提交 `34b40b4` 的 1.8.2 功能為界，含編輯、轉檔及審查修正。後續限驗收修正與既有 `Fast.Protocol` 的相容性整合。整合分支 `34b40b4` 已釘選 `e21edc6`，只換到 fast-common 全版審查通過的定案提交，不得加入其他模組或擴大互開權限。執行合併者須核對使用者對此版的原授權，不得只憑交接文字發佈。在 PR 列出最終釘選提交與差異摘要，從 `v1.8.1` 逐項核對程式與子模組變更。子模組以 `v1.8.1` 及本次 `main`（`bf6739f`）的 `721c7cd` 為比較起點，查到定案提交。新增功能、無法對應上述議題或既有修正的行為變更或其他超出此版本範圍的項目，須停止合併並另獲同意。
   - FastPdf 1.8.2 的全版審查須等 fast-common 定案。[fast-common 於 `1b4d7cf` 的交接文件](https://github.com/cct08311github/fast-common/blob/1b4d7cf7492f1536e5fbdba7060580383eed292c/docs/HANDOFF.md)標示該提交待審。核對定案結果後更新釘選提交，完成驗收、全版審查及複驗。
   - 保留草稿 [PR #23](https://github.com/cct08311github/fast-pdf/pull/23)、[PR #30](https://github.com/cct08311github/fast-pdf/pull/30)，整合版併入主線後核對內容再關閉。
3. 在目標電腦抽查下方仍待確認的項目。

**之後：** PDFium 移到隔離程式 FastPage（設計提案在 fast-common 的 `page/DESIGN.md`，兩邊還沒商定），開檔到第一頁不可變慢。轉 PPT、Excel 使用者提過，尚未確定要做。

## 已定案，不重議

| 決定 | 原因 |
|---|---|
| 「清除機密資料」預設整份轉成圖片，且不預設啟用這項功能 | 1.4 到 1.7.0 的做法會留下部分內容；是否使用由使用者決定 |
| 改內文一次一行，不重新排版 | 保持其他地方不變 |
| 文字辨識目前留在 FastPdf，1.8 不動 | fast-common 已有獨立版，等隔離方式證實後再換 |
| 介面沒有用 MVVM | 使用者知道，沒有要求重整 |

## 未解決與待確認

- 沒驗證：真的 Microsoft Word 開啟轉出的檔案、實體印表機、檔案伺服器、標註與編輯結果在 Adobe Reader 與 Edge 的顯示。累積到 1.8 合成一份短清單請使用者測。
- 已知風險：主程式內的 PDFium 沒有沙箱；程式未簽章；未經第三方檢測。
