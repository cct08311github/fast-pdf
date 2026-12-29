# FastPdf 交接

**接力棒：** 可接手（2026-12-29，先到 [#22](https://github.com/cct08311github/fast-pdf/issues/22) 確認 Codex 已就[登記 8182301008](https://github.com/cct08311github/fast-pdf/issues/22#issuecomment-8182301008) 交棒）。**目前用候選版，等 fast-common 定案**。定案後從 `codex/22-common-candidate` 接續 1.8.2 的「下一步」第 1 項。定案前不送 1.8.2 全版審查、不合併、不發佈。1.8.2 併回主線後從 `main` 接手。

**審查規則已更新（使用者 2026-12-29）：** 最多三輪，只剩低風險時列清單一次決定，合併和發佈前先問。見 [工作方式](workflow.md#審查與交付)。

**整合位置**　[PR #35](https://github.com/cct08311github/fast-pdf/pull/35) 與 [PR #36](https://github.com/cct08311github/fast-pdf/pull/36) 已完成文件同步。候選版工作分支從 `claude/project-thread-mg5att` 的 `74891c4` 分出，尚未併回。主線仍為 1.8.1。

接手與交棒的步驟見 [AGENTS.md](../AGENTS.md)，做事方式見 [workflow.md](workflow.md)。以前的測試、驗收與審查紀錄在 [history.md](history.md)。

## 現況

- 1.8.2 原有的修正都在 `claude/project-thread-mg5att`：
  - #22 相容漢字搜尋、#29 擴充漢字（原草稿 PR #23、#30）
  - #31 轉 Word 的跨頁表格、#32 文件比對的頁首頁尾數值（原本沒有 PR）
  - `main` 的 #25、#26、#33
- 接手後另外修正：改內文時保留相鄰的空隙、轉 Word 時接續佔滿整頁的段落，以及 Fable 審查查證屬實的問題（見 [reviews/1.8.2.md](reviews/1.8.2.md)）。
- #22、#29、#31、#32 的變更都已納入本分支。#31、#32 的工作分支已清理。保留草稿 [PR #23](https://github.com/cct08311github/fast-pdf/pull/23) 和 [PR #30](https://github.com/cct08311github/fast-pdf/pull/30)，不分別合併。
- [候選版整合提交 `6cec04f`](https://github.com/cct08311github/fast-pdf/commit/6cec04fbcc2b7c8a203041d77cbb28ebbb03ad84) 把子模組從 `e21edc6` 換到 [`f4ea94599a9e471a42a49176963c5c0e99c1e6f5`](https://github.com/cct08311github/fast-common/commit/f4ea94599a9e471a42a49176963c5c0e99c1e6f5)。只有 FastPdf 的整合變更，沒有修改 fast-common。
- 從 `Program.Main` 與 `ProcessHardening.Apply` 的程式碼確認，`--request` 先套用不碰標準控制代碼的 Windows 程序防護，由 `StandardRequest.Read` 最先接管標準輸入輸出。已轉送或拒絕的要求直接結束，不重送。讀取成功且由本程序處理時，才呼叫 `Timing.MarkStart`。`IReceiver.Take` 改收呼叫端程序編號，不保存也不拿來判斷權限。互開動作維持原有範圍。
- Claude Opus 5.6 以 `74891c4` 為基準審查 FastPdf 整合差異。初審到 `73ca2e3`，[程式提交 `4fd3de1`](https://github.com/cct08311github/fast-pdf/commit/4fd3de11d3f8a5edf651b85d1634369ca5757ba9) 依意見保留啟動防護，補測讀取失敗與輸入時限。非預期的讀取例外仍做本機診斷，不記錄要求內容或例外訊息。
- 複審 `6580192` 和 `a3b0cfa` 後，已核對啟動計時、測試範圍與議題編號。逾時測試從啟動前計算下限、從寫入後計算上限，避免測試端排程影響下限。`tools/check-requests.ps1` 另確認整輪互開未留下錯誤日誌。最新交接提交的結果見 #22 交棒紀錄。
- .NET SDK 10.0.116 鎖定還原及 Release 編譯通過，鎖定檔未變。Linux arm64 使用 qpdf 12.4.4、OCR 模型及文泉驛正黑，換版前 637/638、`4fd3de1` 639/640 通過，兩次都只略過 Windows 連結測試，沒有失敗。
- [Windows 驗收](https://github.com/cct08311github/fast-pdf/actions/runs/52510319509) 在 `4fd3de1` 通過 640/640 項。Native AOT 實測無輸入管道時拒絕、等待輸入時防護已生效、未關閉輸入時約五秒退出且不回覆。標準輸出結束、轉送、一般啟動、附件、預覽及診斷均通過。手動驗收不含同機啟動比較。
- 本次只做候選版相容性驗收。尚缺 fast-common 定案與完整審查收據，禁止合併與發佈。核對[候選版交接](https://github.com/cct08311github/fast-common/blob/f4ea94599a9e471a42a49176963c5c0e99c1e6f5/docs/HANDOFF.md) 及 [PR #1](https://github.com/cct08311github/fast-common/pull/1) 時，`f4ea945` 仍為候選版。

## 下一步

1. 等 [fast-common PR #1](https://github.com/cct08311github/fast-common/pull/1) 說明明列定案提交，再讀該庫最新交接，確認全版審查已通過。若定案提交不同，在 `codex/22-common-candidate` 重新核對介面、更新子模組編號並重跑鎖定還原、Release 編譯、Linux 全套測試及 Windows 檢查。不可沿用不同提交的驗收或收據。
2. 取得定案提交的子模組收據，核對 FastPdf 整合差異、驗收與收據。沒有 PR 時用 `workflow_dispatch` 執行 Windows 檢查。通過後依[工作方式](workflow.md)先將候選版工作分支以 PR 併回 `claude/project-thread-mg5att`，核對合併結果後再清理工作分支。整合分支須重新驗收。
3. 依[工作方式](workflow.md)更新交接，凍結提交後用 `ai-review` 審查整個版本，包含安全審查。查證並修正問題，重跑驗收與複審。核對全部收據後才開整合 PR。全版尚未送審，以前的範圍見 [1.8.2 審查紀錄](reviews/1.8.2.md)。最終審查結果、合併提交及清理紀錄寫在 PR，避免更動已送審的提交。
   - 整合 PR 在同一台 Windows 測試機與 1.8.1 比較一般開檔的啟動時間。`tools/check-windows.ps1` 直接以 `big.pdf` 啟動，不走 `--request`。顯示第一頁時讀取 `Timing.SinceProcessStart`，包含從程序建立到呼叫 `MarkStart` 的時間。
4. 使用者 2026-12-28 同意過 1.8.2 通過全部關卡後合併並自動發佈，依 2026-12-29 的規則動手前仍要再問一次。範圍限於 `34b40b4` 的功能（含 #22、#25、#26、#29、#31、#32、#33 及編輯、轉檔和審查修正）、既有 `Fast.Protocol` 的相容性整合及必要的驗收修正。不可新增模組或擴大互開權限。
   - 在 PR 列出定案提交，從 `v1.8.1` 逐項比對程式和子模組（起點 `721c7cd`）的變更。核對遠端提交、審查收據、啟動時間比較及必要檢查。
   - 執行合併者須直接核對使用者對 1.8.2 的原始授權及適用範圍。交接文件與 PR 只記錄進度，不能代替授權。無法核實原授權或變更超出範圍時，停止合併與發佈，再問時一併說明。
   - 全部通過後先問使用者，同意後才合併到 `main`（合併會自動發佈），再核對 ZIP、SHA-256 和來源證明。確認 #22、#29、#31、#32 的需求都已解決後再關閉。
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
