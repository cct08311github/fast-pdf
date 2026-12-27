# FastPdf 交接

**接力棒：** 可接手。Codex 於 2026-12-27 19:22 UTC+8 交棒，請 Claude 從 `codex/31-word-table-rows` 接手 [#31](https://github.com/cct08311github/fast-pdf/issues/31)。先核對遠端、更新接力棒並推送成功再續作。

最後更新於 2026-12-27，Codex。接手與交棒的步驟見 [AGENTS.md](../AGENTS.md)。

## 現況

- #31 的程式提交 `27c045a21676d672ad190196ef87f40b975ed240` 修正頁首貼近表格、高表跨欄標題、框外重複頁碼與無框全形頁碼。六個合成案例修正前五項失敗，修正後連同原有 Word 測試 108 項全過。macOS 全套 441 項中 312 通過、126 略過、3 失敗。macOS 的三項失敗與 1.8.1 相同，分別為缺頁檔新增文字的例外類型、註解測試與複製測試的中文取字差異。保留測試，正式驗收以 Windows 為準。
- `8b1c44d` 的 Claude Opus 5.6 API 審查已讀完並針對四項意見修正。新提交的複審 `d16c486d92d9` 回報 `empty_report`，已預檢及核對缺少收據。不得重送、改道、拆段或以交接文件變動規避。待共用審查流程釐清後核對最終差異、測試和收據，再開 PR 跑 Windows。另有舊版跨三頁段落接續、行末連字號的問題待釐清，保留原報告，暫不擴大範圍。

- [#31](https://github.com/cct08311github/fast-pdf/issues/31) 轉 Word 時保留跨頁重複資料與靠近頁首尾的格線表格。上一表未到頁底或下一表不在頁首時，欄寬相同還需相同的非空首列才視為接續。單層表頭可含空白或符號欄，需有相同欄位、粗體標籤及後續一般文字。第二層起另需上一層跨欄分組。單層框線可屬頁首，連通的分欄框線或寬度與高度相近的相鄰文字列會保留。頁緣兩到三行的小表格若有明示的連續頁碼（Page、第幾頁、頁次或頁碼）且其他內容重複，可視為頁首尾。頁碼分章重設、缺框、跨入正文、無明示頁碼或非標準寫法可能留在內文，打斷跨頁表格。無框線的表格若只有數字不同，仍可能被視為頁首尾。已確認的完整表頭可接粗體合計列。純靠版面推定，首列粗體資料若無數字且與標題格式相同，仍有歧義。填滿的粗體文字分組列可能被視為新表。高列提早換頁且沒有重複首列時也可能分表。第一頁沒有一般字重資料、續頁只有標題時，優先保留可能的資料列，標題可能重複。一般字重、部分符合、含數字或跨列合併的標題可能重複保留。合成檔涵蓋連續三頁、不同表頭、靠近頁緣的數值及單頁表格，核對輸出 DOCX 的逐格文字，未操作 Microsoft Word。測試與 Windows 驗收見該票。

- [#33](https://github.com/cct08311github/fast-pdf/issues/33) 頁碼清單只接受一般或全形數字、原有分隔符號與符號周圍的空白。數字間有空白、隱形記號、上標或圈號時停止解析，不把兩個數字接成另一頁。舊版 9 個案例與初修後 2 個額外案例重現誤選，現有 39 項頁碼測試通過。macOS 共 365 項，236 通過、3 項既有失敗、126 項略過。Windows 驗收與審查見該票。

- [#25](https://github.com/cct08311github/fast-pdf/issues/25) 的 `codex/25-word-table-text` 以同一位置判定表格與儲存格的上下界。表外的標題和附註交回段落處理，欄位左右的標籤維持原有的高度重疊判斷。首輪 9 項新測試在舊程式有 5 項失敗，補足單格、偏位標籤、空表、合併儲存格與推斷欄位後，新增 19 項及全部 32 項 Word 測試通過。合成 PDF 的內容未變，已核對輸出 DOCX 的段落及表格，未在 Microsoft Word 實機開啟。[首輪 Windows 驗收](https://github.com/cct08311github/fast-pdf/actions/runs/52059926004) 337 項全過，32 位元預覽截圖受遮擋。整合 [#27](https://github.com/cct08311github/fast-pdf/pull/27) 並加入 3 項推斷欄列邊界測試後，macOS 單次跑完 340 項，211 通過、3 項既有字型與文字選取差異、126 略過。原有 321 項逐項結果與 1.8.1 一致。最新 Windows 結果見 [PR #28](https://github.com/cct08311github/fast-pdf/pull/28)。

- 1.8.1 從 [1.8.0](https://github.com/cct08311github/fast-pdf/releases/tag/v1.8.0)（`aff9db9`）接續。1.8.0 的工具互開及固定的共用庫提交維持不變。發佈與正式下載核對結果見 [#20](https://github.com/cct08311github/fast-pdf/issues/20)。
- 遇到錯誤時，使用「⋯」→「時間與錯誤紀錄」查看說明。請只取出 `%LOCALAPPDATA%\FastPdf\errors.log` 及需要時的 `errors.previous.log`，每份上限 256 KiB。一般取消和密碼提示不算錯誤。使用者資料夾還有開檔歷史，不能整個傳送。
- `ProblemLog` 只記錄 UTC 時間、版本、階段、例外類型或數值代碼和可取得的堆疊位置。致命例外同步寫入，程式無法執行處理常式時，下次開啟可能只有 `Interrupted` 和前次啟動時間。不能據此判斷是斷電、強制關閉或哪個元件故障。經 UAC 提權時不寫入這份日誌。無寫入權限、磁碟已滿、寫入鎖逾時或啟動過早中止時可能沒有紀錄。
- [Windows Server 2025 驗收](https://github.com/cct08311github/fast-pdf/actions/runs/51975846524) 的 `70dccdc` 使用 .NET SDK 10.0.116，321 項全過。另以實際檢視器驗證開檔失敗、同窗恢復、強制結束、重啟及正常關閉。獨立 Native AOT 探針驗證背景致命例外、兩程序同時輪替與連結目錄拒寫，探針不放入下載檔。
- 同機交替開啟 300 頁檔案，1.8.0 與候選版各模式各 21 次，首頁中位數為一般繪製 98 → 97 毫秒、顯示卡繪製 169 → 173 毫秒，候選版採用首頁預讀 42/42 次。macOS 逐項比對，原有 305 項與 1.8.0 同樣有 3 項失敗、126 項略過，新增 16 項日誌測試全過。
- 1.8.0 的比較基準是 1.7.1（2026-12-24，`fcb9a16`）。Fable 與 Gemini 對 1.7.1 的完整審查、安全審查與複查都已完成。
- 原訂的十項新功能在 1.7.0 全部完成。各版內容見 `tools/release-notes.md`。
- 已用 Git 子模組固定 `fast-common` 的 [`721c7cd`](https://github.com/cct08311github/fast-common/commit/721c7cd3b522998f06b1bd09e222fada591d35af)。先執行 `git submodule update --init --checkout fast-common`，再依 README 還原。Windows 建置檢查子模組自己的建置設定，並將授權文字放入下載檔。
- 開發 1.8.0 時，1.7.1 的 Windows 記錄是 274 項通過。非 Windows 環境曾遇到原生程式中斷。改用同版 PDFium、固定順序循序測試，基準版的 274 項和工作分支的對應結果一致，包含 3 項字型與文字選取差異和 124 項略過。新增 29 項通過、2 項需要 qpdf。正式結果以 Windows 完整測試為準。

- [#26](https://github.com/cct08311github/fast-pdf/issues/26) 的 `codex/26-render-buffer-lifetime` 只調整繪製佇列測試。由同一工作執行緒排入背景工作並發出取消要求後才開始繪製。每個背景工作結束前都保留像素陣列，並等候取消、完成與可見頁繪製後才關閉文件。macOS arm64 指定測試連跑 12 次通過。Debug、Release 各完整跑兩輪，均完成 321 項，每輪 192 通過、3 失敗、126 略過，與 1.8.1 基準逐項一致。

## 1.8.0 的 Windows 驗收紀錄

每輪在同一台 Windows Server 2025 主機交替開啟同一份 300 頁文件。表中時間為從啟動到第一頁顯示的中位數，單位為毫秒，左側是 1.7.1，右側是候選版。每輪只在同一列內比較。各輪引擎與頁面工具測試均無失敗或略過。

| 提交與驗收 | 通過項數 | 每版每種模式次數 | 一般繪製 | 顯示卡繪製 | 候選版採用預讀 |
|---|---:|---:|---:|---:|---:|
| [6259fa8](https://github.com/cct08311github/fast-pdf/actions/runs/51945010236) | 305 | 21 | 144 → 144 | 228 → 219 | 42/42 |
| [ddc3299](https://github.com/cct08311github/fast-pdf/actions/runs/51939993548) | 305 | 21 | 102 → 99 | 164 → 159 | 42/42 |
| [80c0913](https://github.com/cct08311github/fast-pdf/actions/runs/51938324279) | 305 | 21 | 102 → 99 | 150 → 147 | 42/42 |
| [bcb726e](https://github.com/cct08311github/fast-pdf/actions/runs/51936465513) | 304 | 21 | 151 → 145 | 234 → 228 | 42/42 |
| [82ea8d1](https://github.com/cct08311github/fast-pdf/actions/runs/51934672460) | 303 | 21 | 142 → 132 | 204 → 198 | 42/42 |
| [9e316ba](https://github.com/cct08311github/fast-pdf/actions/runs/51929659823) | 303 | 21 | 117 → 115 | 185 → 181 | 42/42 |
| [1c49c9c](https://github.com/cct08311github/fast-pdf/actions/runs/51927818535) | 300 | 21 | 134 → 132 | 203 → 195 | 42/42 |
| [a20e829](https://github.com/cct08311github/fast-pdf/actions/runs/51925210006) | 297 | 9 | 132 → 135 | 194 → 200 | 未記錄 |

第一輪後把相鄰頁預讀與背景工作延到首頁顯示後。後續增加兩份文件一起換檔、密碼取消後重試、連線重新確認、啟動只開一次、儲存期間收到請求及取消合併的檢查。1.8.0 的驗收見 [PR #19](https://github.com/cct08311github/fast-pdf/pull/19)。

## 1.8 已實作的行為

- 依 [共用協定](https://github.com/cct08311github/fast-common/blob/721c7cd3b522998f06b1bd09e222fada591d35af/protocol/SPEC.md) 在解析檔名前處理 `--capabilities` 和 `--request`。提供 `open`、`compare`、`merge`、`word`、`batch`、`find`、`show`，不提供 `search`。接收後先回覆，視窗再處理。提高權限時停用互開。
- 一般雙擊開檔時先建立管道。已有視窗時轉交，只有確定還沒送出才自行開窗。送出後沒有收到回覆時提示使用者，避免重送。保留本機檔案的首頁預讀。
- 在實際讀取前檢查伺服器與映射磁碟。延遲載入和重試時重新確認。暫存開啟不新增歷史或還原資料，遇到同一路徑的頁籤就沿用文件，保留已有的修改和先前的閱讀位置紀錄。
- 轉 Word 單檔用轉檔視窗，多檔用批次視窗。保留原視窗的輸入與結果。收到新請求時不執行搜尋、差異比對、合併、轉檔或儲存。使用者開始工作後，qpdf 由標準輸入讀取檔案清單。
- 收到帶檔案的請求時，先等進行中的修改、儲存與另存新檔結束，再依最新檔名找頁籤。單獨叫出視窗不必等。啟動時清理缺檔頁籤會保留使用者已選取或其他工具已要求開啟的頁籤。

## 發版審查

FastPdf 每次正式發版前，Claude、Fable、Gemini 至少一方要完成該版全部程式碼及安全審查，並複查修正。記錄審查方、提交範圍、結果、Windows 驗收及發版後核對。每次合併、發佈仍須有相應授權。共用庫沿用自己的規則。

完整審查依模組分組，核對每個檔案及固定共用庫版本。複查涵蓋上次完成審查後的全部差異。

1.8.1 的獨立程式碼及安全審查由 Gemini 完成。首輪按 14 個模組檢視 `c1c94d5` 的 194 個專案檔案與固定的 15 個共用協定相關檔案，複查至 `bab4965`，再審查 `aff9db9..cb4e354` 的完整變更，之後複查 `cb4e354..70dccdc`。修正並驗證跨程序輪替、正常結束的標記、多層新目錄、不同語系的堆疊過濾、巢狀取消及操作失敗的回報。同一筆紀錄中，重複引用的例外群組只處理一次，混合群組優先記錄第一個實際錯誤。最終提交與文件複核見 [PR #21](https://github.com/cct08311github/fast-pdf/pull/21)。

1.8.0 發佈前，Gemini 分 12 組審查了 `9e316ba` 的 187 個專案檔案與 15 個共用程式庫檔案，並逐次複查程式與測試差異至 `80c0913`。Claude 與 Fable 未出具該版意見。

[fast-common PR #9](https://github.com/cct08311github/fast-common/pull/9) 已對齊 Windows 檔案資訊欄位，Gemini 已複查 `721c7cd` 的程式與測試差異。[共用庫的 Windows 協定測試](https://github.com/cct08311github/fast-common/actions/runs/51944482905/job/160602277433) 13 項全過，包含原檔與副本判定、等待及 C#、Rust 互通。FastOcr 嚴格隔離另見 [共用庫 #10](https://github.com/cct08311github/fast-common/issues/10)。FastPdf 僅引用 Fast.Protocol，沒有封裝該讀取程式。

## 給 Claude 的協作說明

- 共用庫 PR #9 只合入 `claude/project-thread-j934em`。FastPdf 1.8.1 仍固定 `721c7cd`，請保留該提交供子模組還原。[共用庫 #10 的交接文件](https://github.com/cct08311github/fast-common/blob/ac0fd93babe5e75aeb06ac8884e0e627e8d0406f/docs/HANDOFF.md)（`ac0fd93`）記錄協定檢查、FastOcr 驗收與待辦。該庫 PR #1、#4 仍由 Claude 處理。其他工具的固定提交沒有跟著更新。
- FastPdf 從 1.8.0 起使用共用協定第 1 版。其他工具先查程式檔的版本資源，確認支援才呼叫 `--capabilities`。依回覆顯示操作，避免把新參數當成檔名。未收到回覆時請勿自動重送。
- 若要更新共用庫，先比對 `protocol/`、建置設定與授權。以 Windows 協定的原檔、副本、逾時及跨語言測試確認相容，再跑 FastPdf 的 Native AOT 轉交、暫存、頁籤還原及啟動測試。FastPage 的設計和隔離驗證另行協調。

## 下一步

1. [PR #21](https://github.com/cct08311github/fast-pdf/pull/21) 保留 1.8.1 的 Windows 驗收與同機比較。[#20](https://github.com/cct08311github/fast-pdf/issues/20) 記錄合併後的 `main` 建置、正式版 ZIP、SHA-256 與來源證明。操作檢查只在全新的隔離環境執行，`check-diagnostics.ps1` 只在 GitHub 託管的 Windows 測試機執行。
2. 在目標電腦抽查下方仍待確認的項目。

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
