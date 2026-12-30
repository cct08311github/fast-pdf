# FastPdf 歷程

到 1.8.2 整合為止的測試、驗收與審查紀錄。現況與下一步在 [HANDOFF.md](HANDOFF.md)，需要查以前的依據時才讀這份。

## 1.8.2 整合前的紀錄（2026-12-27 19:24 UTC+8）

- 1.8.2 尚未發佈。以 #22 的 `809895e97237327a14ab56e307da7202a0e0167c` 和草稿 PR #23 整合。先核對 `main`（交接時 `bf6739f`，已含 #25、#26、#33），再核對各工作分支接力棒。舊版 Windows 357 項通過（執行 52077799826），目前 PR 與主線交接文件有合併衝突，舊驗收不代表整合版通過。
- 分支進度以各自接力棒為準。#31 `codex/31-word-table-rows`（交接 `40c209ec82`）108 項 Word 測試通過。#32 `codex/32-compare-edge-values`（交接 `de38ee2e3d`）105 項比對測試通過。兩案最新複審均為 `empty_report`，缺少有效收據，尚未開 PR 或跑 Windows。#29 `codex/29-supplementary-text`（交接 `07ccfdc092`）的草稿 PR #30 也需解決交接文件衝突並複驗。macOS 的三項失敗與 1.8.1 相同，分別為缺頁檔新增文字的例外類型、註解測試與複製測試的中文取字差異。保留測試，正式驗收以 Windows 為準。
- 下一步先核對待確認的報告及停止紀錄，不重送、不改道、不以交接變動重審原段。待共用審查流程釐清後，逐案完成差異審查、安全複核、Windows 驗收及合併，最後整合到 #23。Claude Opus 5.6 API 全版程式與安全審查尚未完成，必須核對最終版本與鎖定的共用協定 `721c7cd3b522998f06b1bd09e222fada591d35af`，修正並複驗後再合併發版。合併前確認版本，避免提早觸發自動發佈。另記字距偏移等事項，暫不擴大開發範圍。

- 1.8.2 從 [1.8.1](https://github.com/cct08311github/fast-pdf/releases/tag/v1.8.1)（`eed2a58`）接續。以 Python 的 Unicode 16.0.0 資料執行 `python3 tools/make-folding.py` 產生字表。七個相容漢字的替代字超出基本多文種平面，C# 需要八位數的 `\U` 跳脫序列。2,241 筆中僅這七筆變更，搜尋與比對共用同一張表。
- 17 項新測試在 1.8.1 舊表全數失敗，改用新表全數通過。驗證 460 個相容漢字各對應一個字元、31,374 組相鄰字與索引，以及 126 份合成 PDF 的 630 次摘要和反白位置。
- [早期測試紀錄](https://github.com/cct08311github/fast-pdf/blob/58190861fc49911ab3e4f8adb67cad8a2b256070/docs/HANDOFF.md) 包含 macOS 測試中止及 Windows 64 位元預覽通訊中斷。[`5819086` 的 Windows 驗收](https://github.com/cct08311github/fast-pdf/actions/runs/52054395409) 338 項全過，兩種預覽宿主各快速切換 100 次。未降低檢查條件。後續整合了 [#27](https://github.com/cct08311github/fast-pdf/pull/27) 的測試修正與 [#28](https://github.com/cct08311github/fast-pdf/pull/28) 的 Word 表格修正。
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

1.8.2 候選版的差異由 Gemini 審查。依 `ea5ab26` 的意見補足兩處測試，已複查 `eed2a58..2f56946` 全部差異。複查至 `fc5814a` 時，確認 Unicode 13 重新產生字表會少三筆。已加入寫入前檢查，筆數不符就保留原檔。Unicode 15 會提示版本差異，15 與 16 各兩次都重建出相同的字表。後續複審見 [PR #23](https://github.com/cct08311github/fast-pdf/pull/23)。

針對 `2f56946` 的全版程式碼與安全審查，Gemini 已回覆 17/20 組，涵蓋 178/209 檔。加上 [#24](https://github.com/cct08311github/fast-pdf/pull/24) 新增的三個檢查檔共 181/212 檔。部分範例以摘要送審，原文在本機核對。`5819086` 的引擎、分頁管理及編輯三組各再送一次，仍未取得有效回覆。#27、#28 的變更已另做差異複審。全版進度以 [PR #23](https://github.com/cct08311github/fast-pdf/pull/23) 為準。

1.8.1 的獨立程式碼及安全審查由 Gemini 完成。首輪按 14 個模組檢視 `c1c94d5` 的 194 個專案檔案與固定的 15 個共用協定相關檔案，複查至 `bab4965`，再審查 `aff9db9..cb4e354` 的完整變更，之後複查 `cb4e354..70dccdc`。修正並驗證跨程序輪替、正常結束的標記、多層新目錄、不同語系的堆疊過濾、巢狀取消及操作失敗的回報。同一筆紀錄中，重複引用的例外群組只處理一次，混合群組優先記錄第一個實際錯誤。最終提交與文件複核見 [PR #21](https://github.com/cct08311github/fast-pdf/pull/21)。

1.8.0 發佈前，Gemini 分 12 組審查了 `9e316ba` 的 187 個專案檔案與 15 個共用程式庫檔案，並逐次複查程式與測試差異至 `80c0913`。Claude 與 Fable 未出具該版意見。

[fast-common PR #9](https://github.com/cct08311github/fast-common/pull/9) 已對齊 Windows 檔案資訊欄位，Gemini 已複查 `721c7cd` 的程式與測試差異。[共用庫的 Windows 協定測試](https://github.com/cct08311github/fast-common/actions/runs/51944482905/job/160602277433) 13 項全過，包含原檔與副本判定、等待及 C#、Rust 互通。FastOcr 嚴格隔離另見 [共用庫 #10](https://github.com/cct08311github/fast-common/issues/10)。FastPdf 僅引用 Fast.Protocol，沒有封裝該讀取程式。

## 給 Claude 的協作說明

- #25 與 #26 已合入 FastPdf 主線。1.8.2 由 Codex 在 #23 整合。三組共 31 檔如仍待審查，請維持草稿，先核對既有回覆與重審授權。
- 共用庫 PR #9 只合入 `claude/project-thread-j934em`。FastPdf 1.8.1 與 1.8.2 候選版都固定 `721c7cd`，請保留該提交供子模組還原。[共用庫 #10 的交接文件](https://github.com/cct08311github/fast-common/blob/ac0fd93babe5e75aeb06ac8884e0e627e8d0406f/docs/HANDOFF.md)（`ac0fd93`）記錄協定檢查、FastOcr 驗收與待辦。該庫 PR #1、#4 仍由 Claude 處理。其他工具的固定提交沒有跟著更新。
- FastPdf 從 1.8.0 起使用共用協定第 1 版。其他工具先查程式檔的版本資源，確認支援才呼叫 `--capabilities`。依回覆顯示操作，避免把新參數當成檔名。未收到回覆時請勿自動重送。
- 若要更新共用庫，先比對 `protocol/`、建置設定與授權。以 Windows 協定的原檔、副本、逾時及跨語言測試確認相容，再跑 FastPdf 的 Native AOT 轉交、暫存、頁籤還原及啟動測試。FastPage 的設計和隔離驗證另行協調。

## 下一步

1. [PR #23](https://github.com/cct08311github/fast-pdf/pull/23) 追蹤 1.8.2 的審查、Windows 驗收與同機比較。完成全版審查及複驗後才能合併。合併後需核對 `main` 的建置、正式版 ZIP、SHA-256 與來源證明，記錄於 [#22](https://github.com/cct08311github/fast-pdf/issues/22) 後結案。操作檢查只在全新的隔離環境執行，`check-diagnostics.ps1` 只在 GitHub 託管的 Windows 測試機執行。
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

## 1.8.2 整合期間的紀錄（2026-12-31 自交接文件移入）

- 1.8.2 原有的修正都在 `claude/project-thread-mg5att`：
  - #22 相容漢字搜尋、#29 擴充漢字（原草稿 PR #23、#30）
  - #31 轉 Word 的跨頁表格、#32 文件比對的頁首頁尾數值（原本沒有 PR）
  - `main` 的 #25、#26、#33
- 接手後另外修正：改內文時保留相鄰的空隙、轉 Word 時接續佔滿整頁的段落，以及 Fable 審查查證屬實的問題（見 [reviews/1.8.2.md](reviews/1.8.2.md)）。
- #22、#29、#31、#32 的變更都已納入本分支。#31、#32 的工作分支已清理。保留草稿 [PR #23](https://github.com/cct08311github/fast-pdf/pull/23) 和 [PR #30](https://github.com/cct08311github/fast-pdf/pull/30)，不分別合併。
- **fast-common 已換成定案提交 [`f60e38a`](https://github.com/cct08311github/fast-common/commit/f60e38acaaefc259b5db16d2c0125065ba5cc706)**（[PR #1](https://github.com/cct08311github/fast-common/pull/1) 說明列明）。`--request` 的答案前面多了 4 位元組長度，程式不再關閉標準輸入輸出，**第一個用新格式的版本是 1.8.2**，1.8.0、1.8.1 是舊格式。FastPdf 的程式不必改；`tools/request-client.cs` 改依長度讀取，只回答就結束的情況仍要求之後沒有多餘輸出。鎖定檔未變。
  - `cbe1f46` 在 Linux x64（SDK 10.0.116、qpdf 12.4.4、OCR 模型）通過 639/640 項，只略過 Windows 連結測試。[Windows 驗收](https://github.com/cct08311github/fast-pdf/actions/runs/52565736107) 640/640 項全過，包含 Native AOT 的互開驗收；手動執行不含同機啟動比較。
  - [PR #38 的 Windows 檢查](https://github.com/cct08311github/fast-pdf/actions/runs/52572136368) 640 項全過。候選分支 `1d52e5b` 已重新通過本機與 [Windows 驗收](https://github.com/cct08311github/fast-pdf/actions/runs/52678414398)，獨立 Code Review 與安全檢查範圍見 [1.8.2 審查紀錄](reviews/1.8.2.md)。凍結後的差異審查與 Windows 比較已記錄在 [PR #39](https://github.com/cct08311github/fast-pdf/pull/39)。
- 以下是候選版時期的紀錄。[候選版整合提交 `6cec04f`](https://github.com/cct08311github/fast-pdf/commit/6cec04fbcc2b7c8a203041d77cbb28ebbb03ad84) 把子模組從 `e21edc6` 換到 [`f4ea94599a9e471a42a49176963c5c0e99c1e6f5`](https://github.com/cct08311github/fast-common/commit/f4ea94599a9e471a42a49176963c5c0e99c1e6f5)。只有 FastPdf 的整合變更，沒有修改 fast-common。
- 從 `Program.Main` 與 `ProcessHardening.Apply` 的程式碼確認，`--request` 先套用不碰標準控制代碼的 Windows 程序防護，由 `StandardRequest.Read` 最先接管標準輸入輸出。已轉送或拒絕的要求直接結束，不重送。讀取成功且由本程序處理時，才呼叫 `Timing.MarkStart`。`IReceiver.Take` 改收呼叫端程序編號，不保存也不拿來判斷權限。互開動作維持原有範圍。
- Claude Opus 5.6 以 `74891c4` 為基準審查 FastPdf 整合差異。初審到 `73ca2e3`，[程式提交 `4fd3de1`](https://github.com/cct08311github/fast-pdf/commit/4fd3de11d3f8a5edf651b85d1634369ca5757ba9) 依意見保留啟動防護，補測讀取失敗與輸入時限。非預期的讀取例外仍做本機診斷，不記錄要求內容或例外訊息。
- 複審 `6580192` 和 `a3b0cfa` 後，已核對啟動計時、測試範圍與議題編號。逾時測試從啟動前計算下限、從寫入後計算上限，避免測試端排程影響下限。`tools/check-requests.ps1` 另確認整輪互開未留下錯誤日誌。最新交接提交的結果見 #22 交棒紀錄。
- .NET SDK 10.0.116 鎖定還原及 Release 編譯通過，鎖定檔未變。Linux arm64 使用 qpdf 12.4.4、OCR 模型及文泉驛正黑，換版前 637/638、`4fd3de1` 639/640 通過，兩次都只略過 Windows 連結測試，沒有失敗。
- [Windows 驗收](https://github.com/cct08311github/fast-pdf/actions/runs/52510319509) 在 `4fd3de1` 通過 640/640 項。Native AOT 實測無輸入管道時拒絕、等待輸入時防護已生效、未關閉輸入時約五秒退出且不回覆。標準輸出結束、轉送、一般啟動、附件、預覽及診斷均通過。手動驗收不含同機啟動比較。
- 整合後重新驗收，`1680776` 的 Windows 測試 650 項全過，單檔、多檔及快速切換頁籤的操作驗收也已通過。壓力測試修正後，`3c91670` 已重新通過本機與 Windows 驗收、獨立 Code Review 補審及安全檢查。涵蓋範圍見 [1.8.2 審查紀錄](reviews/1.8.2.md)。
- `899b73c` 已通過本機與 [Windows 檢查](https://github.com/cct08311github/fast-pdf/actions/runs/52708287052)，Windows 650 項全過。第一輪差異與全版報告已收齊。
- 本次交棒只更新文件，遠端程式、測試與工具仍與 `899b73c` 相同。後續修正僅在原工作副本，未推送。該批鎖定還原與 Release 編譯通過，Linux 689 項通過、macOS 指定測試 85 項通過，均只略過 Windows 連結測試。獨立 Code Review 補審未通過，未完成該批 Windows 驗收及正式複審。驗收未完成，禁止合併與發佈。
