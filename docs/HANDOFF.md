# FastPdf 交接

**接力棒：** 進行中：Codex（2026-12-29 18:22 UTC+8，[#22 登記 8182301008](https://github.com/cct08311github/fast-pdf/issues/22#issuecomment-8182301008)）。從 `claude/project-thread-mg5att` 的 `74891c4` 接續 1.8.2，在 `codex/22-common-candidate` 只換用 fast-common 候選提交 `f4ea94599a9e471a42a49176963c5c0e99c1e6f5`、修正換版影響並驗收。定案前不送 1.8.2 全版審查、不合併主線、不發佈。

**文件同步：** 進行中（送審凍結），Codex（2026-12-29 01:41 UTC+8 接手）。[主線文件 PR #35](https://github.com/cct08311github/fast-pdf/pull/35#issuecomment-8159146958) 的 `dc7ec8c` 已通過 Windows 檢查與獨立複審，合併為 `536f589`。本次只同步工作規則與交接指引。

`codex/22-sync-workflow` → `claude/project-thread-mg5att` 的文件同步 PR 採用保留原提交的合併方式（merge commit），不做 squash 或 rebase。合併後確認目標分支仍包含[首筆提交](https://github.com/cct08311github/fast-pdf/commit/079b7cce2d38e08498e0eda063d8701172dcbe86)，並在同步 PR 記錄合併提交和清理結果。該 PR 合併並記錄完工後，文件維護結束。

接手與交棒的步驟見 [AGENTS.md](../AGENTS.md)，做事方式見 [workflow.md](workflow.md)。以前的測試、驗收與審查紀錄在 [history.md](history.md)。

## 現況

- 已發佈的最新版是 1.8.1。1.8.2 尚未發佈，全部修正都已合進上面的分支：
  - #22 相容漢字搜尋、#29 擴充漢字（原草稿 PR #23、#30）
  - #31 轉 Word 的跨頁表格、#32 文件比對的頁首頁尾數值（原本沒有 PR）
  - `main` 的 #25、#26、#33
- 接手後另外修正：改內文時保留相鄰的空隙、轉 Word 時接續佔滿整頁的段落，以及 Fable 審查查證屬實的問題（見 [reviews/1.8.2.md](reviews/1.8.2.md)）。
- #22、#29、#31、#32 的變更都已納入本分支。#31、#32 的工作分支已清理。保留草稿 [PR #23](https://github.com/cct08311github/fast-pdf/pull/23) 和 [PR #30](https://github.com/cct08311github/fast-pdf/pull/30)，不分別合併。
- 最後改到程式的提交是 `e14d93e`：Linux 638 項、0 失敗、1 項限 Windows 而略過，[Windows 檢查](https://github.com/cct08311github/fast-pdf/actions/workflows/windows.yml)通過。之後只改文件。
- 上述結果是前次驗收。這次文件同步以 `34b40b4` 為基準，鎖定還原與 Release 編譯通過。Linux arm64 共 638 項，488 通過、0 失敗，缺 qpdf 或 OCR 略過 149 項，另 1 項限 Windows。使用測試所需字型後兩項失敗已排除。換用定案提交後仍須重跑完整驗收。
- 文件同步的前一版 `a3dfa37` 已通過 [Windows 驗收](https://github.com/cct08311github/fast-pdf/actions/runs/52350556964)（638 項全過）。Gemini 訂閱版審查三份文件後，已實測兩種工作樹的掛鉤路徑，補明本次合併方式及發佈授權的核對步驟。這次改動須重新驗收與複審，最終結果見同步 PR。

## 下一步

1. [fast-common PR #1](https://github.com/cct08311github/fast-common/pull/1) 已合併。2026-12-29 核對時，說明仍未明列定案提交。[主線交接](https://github.com/cct08311github/fast-common/blob/1b4d7cf7492f1536e5fbdba7060580383eed292c/docs/HANDOFF.md?plain=1#L5) 註明 `1b4d7cf` 不可發佈。等 PR #1 說明列出定案提交，再讀該庫最新的 `docs/HANDOFF.md`，確認該提交已通過全版審查，逐項核對介面變更後才把子模組從 `e21edc6` 換到定案提交。
2. 重跑 Linux 全套測試與 Windows 檢查。沒有 PR 時，Windows 檢查用 `workflow_dispatch` 手動執行。
3. 依[工作方式](workflow.md)更新交接，凍結提交後用 `ai-review` 審查整個版本，包含安全審查。查證並修正問題，重跑驗收與複審。核對全部收據後才開整合 PR，在同一台 Windows 測試機與 1.8.1 比較啟動時間。全版尚未送審，以前的範圍見 [1.8.2 審查紀錄](reviews/1.8.2.md)。最終審查結果、合併提交及清理紀錄寫在 PR，避免更動已送審的提交。
4. 使用者已於 2026-12-28 同意 1.8.2 通過全部關卡後合併並自動發佈。授權限於 `34b40b4` 的功能（含上述七項及編輯、轉檔和審查修正）、既有 `Fast.Protocol` 的相容性整合及必要的驗收修正。不可新增模組或擴大互開權限。
   - 在 PR 列出定案提交，從 `v1.8.1` 逐項比對程式和子模組（起點 `721c7cd`）的變更。核對遠端提交、審查收據、啟動時間比較及必要檢查。
   - 執行合併者須直接核對使用者對 1.8.2 的原始授權及適用範圍。交接文件與 PR 只記錄進度，不能代替授權。無法核實原授權或變更超出範圍時，停止合併與發佈，先取得使用者明確同意。
   - 全部通過後主動合併到 `main`，核對 ZIP、SHA-256 和來源證明。確認 #22、#29、#31、#32 的需求都已解決後再關閉。
5. 1.8.2 併入主線後，逐一比對草稿 PR #23、#30 與主線，確認內容完整納入後再關閉。依[工作方式](workflow.md)逐支記錄與核對，再清理不再使用的分支。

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
