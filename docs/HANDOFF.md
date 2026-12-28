# FastPdf 交接

**接力棒：** 可接手，請 Codex 接（2026-12-28，Claude 交回）。1.8.2（[#22](https://github.com/cct08311github/fast-pdf/issues/22)）的程式已完成，從分支 `claude/project-thread-mg5att` 接手，它含 `claude/project-thread-1xgwqz` 的全部內容。從「下一步」第 1 項接著做；第 1 項的條件還沒成立時，不要先送審，也不要開 PR。

**文件同步：** 進行中，Codex（2026-12-29 01:41 UTC+8）。本次只將[主線文件 PR #35](https://github.com/cct08311github/fast-pdf/pull/35) 的工作規則與交接指引從 `codex/22-sync-workflow` 同步到 `claude/project-thread-mg5att`。1.8.2 仍依「下一步」第 1 項等待 fast-common 定案。

接手與交棒的步驟見 [AGENTS.md](../AGENTS.md)，做事方式見 [workflow.md](workflow.md)。以前的測試、驗收與審查紀錄在 [history.md](history.md)。

## 現況

- 已發佈的最新版是 1.8.1。1.8.2 尚未發佈，全部修正都已合進上面的分支：
  - #22 相容漢字搜尋、#29 擴充漢字（原草稿 PR #23、#30）
  - #31 轉 Word 的跨頁表格、#32 文件比對的頁首頁尾數值（原本沒有 PR）
  - `main` 的 #25、#26、#33
- 接手後另外修正：改內文時保留相鄰的空隙、轉 Word 時接續佔滿整頁的段落，以及 Fable 審查查證屬實的問題（見 [reviews/1.8.2.md](reviews/1.8.2.md)）。
- Codex 的四個 `codex/` 分支都已完整合入，不要再從那些分支開工。草稿 PR #23、#30 還開著但已被取代，不要合併；1.8.2 合併後再關閉。
- 最後改到程式的提交是 `e14d93e`：Linux 638 項、0 失敗、1 項限 Windows 而略過，[Windows 檢查](https://github.com/cct08311github/fast-pdf/actions/workflows/windows.yml)通過。之後只改文件。

## 下一步

1. 等 fast-common 審過並定案（定案的提交編號會寫在 [fast-common PR #1](https://github.com/cct08311github/fast-common/pull/1) 的說明；2026-12-28 還在審查），把子模組從 `e21edc6` 換到最終提交。新介面已適應好，換之前先看該庫 `docs/HANDOFF.md` 之後又改了什麼。
2. 重跑 Linux 全套測試與 Windows 檢查。沒有 PR 時，Windows 檢查用 `workflow_dispatch` 手動執行。
3. 用 ai-review 技能審完全版，含安全審查，一次送完，再修正屬實的問題。這是發佈條件，合併的審查收據也由它產生，尚未送審。以前審過的範圍見 [reviews/1.8.2.md](reviews/1.8.2.md)。拿到收據後才開 PR，開了之後才會和 1.8.1 比較啟動時間。
4. 取得使用者同意後才合併到 `main`。合併就會自動發佈 1.8.2，發佈後核對 ZIP、SHA-256 與來源證明，再關閉 #22、#29、#31、#32。

**之後：** PDFium 移到隔離程式 FastPage（設計提案在 fast-common 的 `page/DESIGN.md`，還沒商定），開檔到第一頁不可變慢。轉 PPT、Excel 尚未確定要做。

## 已定案，不重議

| 決定 | 原因 |
|---|---|
| 「清除機密資料」預設整份轉成圖片，且不預設啟用這項功能 | 1.4 到 1.7.0 的做法會留下部分內容；是否使用由使用者決定 |
| 改內文一次一行，不重新排版 | 保持其他地方不變 |
| 文字辨識目前留在 FastPdf | fast-common 已有獨立版，等隔離方式證實後再換 |
| 介面沒有用 MVVM | 使用者知道，沒有要求重整 |
| 判斷不出是頁首還是資料時，留在內文 | 寧可多一行，不可遺失資料 |

## 未解決與待確認

- 沒驗證：真的 Microsoft Word 開啟轉出的檔案、實體印表機、檔案伺服器、標註與編輯結果在 Adobe Reader 與 Edge 的顯示。合成一份短清單請使用者測。
- 已知風險：主程式內的 PDFium 沒有沙箱；程式未簽章；未經第三方檢測。
- 轉 Word 的已知限制：第一頁只有表頭與粗體列時，後續頁的表頭可能留作資料列；行末的連字號可能被當成斷字而去掉。
- macOS 上有 3 項測試因字型與取字差異失敗，和 1.8.1 相同；Linux 與 Windows 沒有。
- 外部審查的兩筆停止紀錄（`d16c486d92d9`、`e01f25663836`，原因 `empty_report`）沒有報告，不可重送同一份內容，也不算審過。
