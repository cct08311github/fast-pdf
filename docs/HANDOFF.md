# FastPdf 交接

**接力棒：** 進行中。Codex（2026-12-26 22:43 UTC+8）從 `main` 的 `aff9db9` 開出 `codex/20-local-diagnostics`，處理 [#20](https://github.com/cct08311github/fast-pdf/issues/20) 的本機錯誤與非預期結束日誌。

最後更新於 2026-12-26，Codex。接手與交棒的步驟見 [AGENTS.md](../AGENTS.md)。

## 現況

- 1.8.0 加入工具互開，從 `main` 的 `792373f` 開始。合併後由 Windows 流程再建置、驗收與發佈。請以 [Releases](https://github.com/cct08311github/fast-pdf/releases) 確認發佈結果與下載檔。
- 本次的比較基準是 1.7.1（2026-12-24，`fcb9a16`）。Fable 與 Gemini 對該版本的完整審查、安全審查與複查都已完成。
- 原訂的十項新功能在 1.7.0 全部完成。各版內容見 `tools/release-notes.md`。
- 已用 Git 子模組固定 `fast-common` 的 [`721c7cd`](https://github.com/cct08311github/fast-common/commit/721c7cd3b522998f06b1bd09e222fada591d35af)。先執行 `git submodule update --init --checkout fast-common`，再依 README 還原。Windows 建置檢查子模組自己的建置設定，並將授權文字放入下載檔。
- 接手時，1.7.1 的 Windows 記錄是 274 項通過。非 Windows 環境曾遇到原生程式中斷。改用同版 PDFium、固定順序循序測試，基準版的 274 項和工作分支的對應結果一致，包含 3 項字型與文字選取差異和 124 項略過。新增 29 項通過、2 項需要 qpdf。正式結果以 Windows 完整測試為準。

## Windows 驗收紀錄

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

第一輪後把相鄰頁預讀與背景工作延到首頁顯示後。後續增加兩份文件一起換檔、密碼取消後重試、連線重新確認、啟動只開一次、儲存期間收到請求及取消合併的檢查。最新提交的驗收見 PR #19。

## 1.8 已實作的行為

- 依 [共用協定](https://github.com/cct08311github/fast-common/blob/721c7cd3b522998f06b1bd09e222fada591d35af/protocol/SPEC.md) 在解析檔名前處理 `--capabilities` 和 `--request`。提供 `open`、`compare`、`merge`、`word`、`batch`、`find`、`show`，不提供 `search`。接收後先回覆，視窗再處理。提高權限時停用互開。
- 一般雙擊開檔時先建立管道。已有視窗時轉交，只有確定還沒送出才自行開窗。送出後沒有收到回覆時提示使用者，避免重送。保留本機檔案的首頁預讀。
- 在實際讀取前檢查伺服器與映射磁碟。延遲載入和重試時重新確認。暫存開啟不新增歷史或還原資料，遇到同一路徑的頁籤就沿用文件，保留已有的修改和先前的閱讀位置紀錄。
- 轉 Word 單檔用轉檔視窗，多檔用批次視窗。保留原視窗的輸入與結果。收到新請求時不執行搜尋、差異比對、合併、轉檔或儲存。使用者開始工作後，qpdf 由標準輸入讀取檔案清單。
- 收到帶檔案的請求時，先等進行中的修改、儲存與另存新檔結束，再依最新檔名找頁籤。單獨叫出視窗不必等。啟動時清理缺檔頁籤會保留使用者已選取或其他工具已要求開啟的頁籤。

## 發版審查

FastPdf 每次正式發版前，Claude、Fable、Gemini 至少一方要完成該版全部程式碼及安全審查，並複查修正。記錄審查方、提交範圍、結果、Windows 驗收及發版後核對。每次合併、發佈仍須有相應授權。共用庫沿用自己的規則。

1.8.0 發佈前，Gemini 分 12 組審查了 `9e316ba` 的 187 個專案檔案與 15 個共用程式庫檔案，並逐次複查程式與測試差異至 `80c0913`。Claude 與 Fable 未出具該版意見。

[fast-common PR #9](https://github.com/cct08311github/fast-common/pull/9) 已對齊 Windows 檔案資訊欄位，Gemini 已複查 `721c7cd` 的程式與測試差異。[共用庫的 Windows 協定測試](https://github.com/cct08311github/fast-common/actions/runs/51944482905/job/160602277433) 13 項全過，包含原檔與副本判定、等待及 C#、Rust 互通。共用庫另有既存的 FastOcr 嚴格隔離測試失敗。FastPdf 僅引用 Fast.Protocol，沒有封裝該讀取程式。

## 給 Claude 的協作說明

- 共用庫 PR #9 只合入 `claude/project-thread-j934em`。請保留 `721c7cd` 可供子模組還原。[共用庫交接](https://github.com/cct08311github/fast-common/blob/077db577f4f23de1bd3042372596d8a8cccda085/docs/HANDOFF.md) 記錄檢查結果與待辦，該庫 PR #1、#4 仍由 Claude 處理。其他工具的固定提交沒有跟著更新。
- FastPdf 從 1.8.0 起使用共用協定第 1 版。其他工具先查程式檔的版本資源，確認支援才呼叫 `--capabilities`。依回覆顯示操作，避免把新參數當成檔名。未收到回覆時請勿自動重送。
- 若要更新共用庫，先比對 `protocol/`、建置設定與授權。以 Windows 協定的原檔、副本、逾時及跨語言測試確認相容，再跑 FastPdf 的 Native AOT 轉交、暫存、頁籤還原及啟動測試。FastPage 的設計和隔離驗證另行協調。

## 下一步

1. [PR #19](https://github.com/cct08311github/fast-pdf/pull/19) 記錄 1.8.0 的 Windows 驗收與同機啟動時間。合併後另核對 `main` 對應的建置、發佈、ZIP 雜湊與來源證明。測試腳本只能在全新的隔離環境執行。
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
- 送 Gemini 審查時依模組拆成約 11 份，每份約 7 到 13 萬 tokens；提示裡要寫出檔名，它才會讀附檔。複查只送差異。
