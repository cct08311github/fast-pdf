# FastPdf 交接

**接力棒：** 進行中。Codex 於 2026-12-26 16:35（UTC+8）接手 [#18](https://github.com/cct08311github/fast-pdf/issues/18)，工作分支為 `codex/18-tool-requests`。上一棒為 Claude（2026-12-24）。

最後更新於 2026-12-26，Codex。接手與交棒的步驟見 [AGENTS.md](../AGENTS.md)。

## 現況

- 最新正式版是 1.7.1（2026-12-24），`main` 是 `fcb9a16`。Fable 與 Gemini 的完整審查、安全審查與複查都已完成。
- 原訂的十項新功能在 1.7.0 全部完成。各版內容見 `tools/release-notes.md`。
- 1.8.0 的資料已讀完，還沒寫程式。

## 下一步

**1.8.0：和其他工具互相開啟**

1. 用 git submodule 固定引用 fast-common 的 `protocol/csharp/Fast.Protocol.csproj`（提交 `6970c99`），例子是 `protocol/csharp.peer/Peer.cs`。CI 的 checkout 要加 submodules，並確認本庫的 `Directory.Build.props` 不影響它。授權說明放進發佈檔。
2. 用它取代 `SingleInstance.cs` 的管道；加上 `--request` 與 `--capabilities`，在 `Program.cs` 解析檔名之前處理。
3. 提供 `open`、`compare`、`merge`、`word`、`batch`、`find`、`show`；不提供 `search`。只開視窗並帶入檔案，不自動開始或存檔。檢查完先回覆，之後才問使用者。
4. 補 Windows 檢查腳本與 AOT 檢查，並量測啟動沒有變慢。提早讀第一頁的流程要保留。
5. 送 Fable 與 Gemini 審查，範圍要包含這個共用程式庫：它還沒審過，也沒實測過 AOT。

設計方向（暫定，寫程式前先請另一個模型看過）：

- 一般雙擊開檔時先建立管道伺服器；名稱已被用就送 `open`。對方不在、不允許或路徑不被規格接受時，自己開視窗。
- 已送出但沒回覆時不重送。是否自己開視窗，還沒決定。
- 提高權限的行程不送也不收。
- 沒在使用的伺服器先詢問再連線。`temporary` 的檔案不進最近檔案、歷史與還原。
- `word` 帶多個檔案時用批次視窗，一個檔案用轉 Word 視窗。同一個視窗已開著時，目前只會切到前面，要改成能處理新的請求。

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
