# FastPdf 交接

**接力棒：** 可接手｜Codex 已交棒，[#22 原登記 8211816463](https://github.com/cct08311github/fast-pdf/issues/22#issuecomment-8211816463)。1.8.2 由 `claude/project-thread-mg5att` 送往 `main`。請先核對 #22 最新進度，登記接手後再繼續。驗收未完成，禁止合併到主線與發佈。

**審查規則已更新（使用者 2026-12-29）：** 最多三輪，只剩低風險時列清單一次決定，合併和發佈前先問。見 [工作方式](workflow.md#審查與交付)。

**整合位置**　[PR #38](https://github.com/cct08311github/fast-pdf/pull/38) 將共用元件定案版併入候選分支，[PR #39](https://github.com/cct08311github/fast-pdf/pull/39) 將候選版 `4d7613f` 併回整合分支。已核對合併提交 `f3bbed8` 與候選版的檔案樹相同，候選階段[已完工](https://github.com/cct08311github/fast-pdf/issues/22#issuecomment-8211814003)。本次主線基準 `536f589`，已發佈版本為 1.8.1。

接手與交棒的步驟見 [AGENTS.md](../AGENTS.md)，做事方式見 [workflow.md](workflow.md)。以前的測試、驗收與審查紀錄在 [history.md](history.md)。

## 現況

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

## 下一步

1. 先向使用者私下核對未完成項目、修正副本與續審決定，不重送舊版。取得決定後接續第一輪修正，維持壓力測試的要求數、併發與驗收條件。執行鎖定還原、Release 編譯、本機測試及 Windows 手動工作流程，確認共用元件仍為 `f60e38a`。獨立 Code Review 補審及安全檢查通過後再凍結，按相同版本重新驗收。
2. 使用共用 `ai-review` 複審 1.8.2 全部程式碼及安全性。逐段查證意見，核對全版及對 `main` 的差異收據，通過後才能由 `claude/project-thread-mg5att` 開整合 PR。若換版或改程式，須重新驗收及審查。
3. 整合 PR 重跑 Windows 驗收、同機比較及公開內容檢查。核對驗收包、實機結果與仍未驗證的項目。凍結後的結果、合併提交與清理紀錄只寫在 PR。
   - 整合 PR 在同一台 Windows 測試機與 1.8.1 比較一般開檔的啟動時間。`tools/check-windows.ps1` 直接以 `big.pdf` 啟動，不走 `--request`。顯示第一頁時讀取 `Timing.SinceProcessStart`，包含從程序建立到呼叫 `MarkStart` 的時間。
4. 範圍限於 `34b40b4` 的功能（含 #22、#25、#26、#29、#31、#32、#33 及編輯、轉檔和審查修正）、既有 `Fast.Protocol` 的相容性整合及必要的驗收修正。不可新增模組或擴大互開權限。
   - 在 PR 列出定案提交，從 `v1.8.1` 逐項比對程式和子模組（起點 `721c7cd`）的變更。核對遠端提交、審查收據、啟動時間比較及必要檢查。
   - 執行合併者須直接核對使用者對 1.8.2 的原始授權及適用範圍。交接文件與 PR 只記錄進度，不能代替授權。無法核實原授權或變更超出範圍時，停止合併與發佈，再問時一併說明。
   - **合併到 `main` 會自動發佈。** 全部通過後，須取得使用者對主線合併與 1.8.2 發佈的明確同意。發佈後核對 ZIP、SHA-256 和來源證明。
5. 1.8.2 併入主線後，確認 #22、#29、#31、#32 的需求都已解決，並逐一比對草稿 PR #23、#30 與主線。關閉議題、關閉草稿 PR 及清理分支都要另有授權，並按[工作方式](workflow.md)逐項核對。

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

- 實機驗收由統籌安排。待確認 Microsoft Word 開啟匯出的檔案、實體列印、檔案伺服器，以及標註和編輯結果在 Adobe Reader 與 Edge 的顯示。自動化結果與實機結果分開記錄。
- 已知風險：主程式內的 PDFium 沒有沙箱；程式未簽章；未經第三方檢測。
- 轉 Word 的已知限制：第一頁只有表頭與粗體列時，後續頁的表頭可能留作資料列；行末的連字號可能被當成斷字而去掉。
- macOS 上有 3 項測試因字型與取字差異失敗，和 1.8.1 相同；Linux 與 Windows 沒有。
- 外部審查的兩筆停止紀錄（`d16c486d92d9`、`e01f25663836`，原因 `empty_report`）沒有報告，不可重送同一份內容，也不算審過。
