# fast-pdf

Windows 用的快速 PDF 閱讀器（試作版）。目前可以開檔、多頁籤、捲動、縮放、螢光筆標記後另存新檔、列印。

- 規格與架構：https://claude.ai/artifact/W4JG7nAM3vxYoqCBHddY3X
- 試作版不會覆蓋任何既有檔案，標記只能另存新檔。
- 啟動、開檔、捲動與列印的時間寫在 `%LOCALAPPDATA%\FastPdf\timing.log`，不含檔名。

## 專案內容

| 位置 | 內容 |
|---|---|
| `src/FastPdf.Engine` | 唯一呼叫 PDFium 的部分：單一執行緒、依優先順序排隊 |
| `src/FastPdf.App` | Avalonia 視窗、列印、單一執行個體 |
| `tests/FastPdf.Tests` | 引擎測試，含損壞檔案 |
| `tools/check-windows.ps1` | 在 Windows 上實際執行程式並量時間 |

## 建置

需要 .NET SDK 10.0.1xx。Native AOT 必須在 Windows 上建置（需要 Visual Studio 的 C++ 工具）：

```
dotnet test --project tests/FastPdf.Tests
dotnet publish src/FastPdf.App -c Release -r win-x64 -o artifacts/FastPdf
```

每個 pull request 也會由 GitHub Actions 建置，成品在該次執行頁面的 `FastPdf-win-x64`。

## 資安設計

- PDFium 不含 JavaScript 與 XFA；PDF 內的動作與連結不會執行；表單只顯示。
- 程式庫只從程式資料夾與 System32 載入，不從 PDF 所在的資料夾載入。
- 已開啟的程式只接受同一位使用者傳來的檔案路徑。
- 當機回報不含文件內容；列印佇列與時間紀錄不含檔名。
- 套件版本由 `packages.lock.json` 鎖定，還原時檢查已知漏洞。

已知限制：PDFium 與視窗在同一個程序內，沒有另外的沙箱。
