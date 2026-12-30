# fast-pdf

Windows 用的快速 PDF 閱讀與編輯工具：多頁籤、搜尋（含整個資料夾）、螢光筆與便利貼、修改內文與圖片、填寫表單、浮水印、轉成可以編輯的 Word 檔、掃描檔文字辨識、印章與簽名圖、批次處理、會議模式、文件收件匣、兩版比對、匯出筆記、清除機密資料、合併與拆分、列印，並可在檔案總管與 Outlook 直接預覽。

- 下載：[Releases](https://github.com/cct08311github/fast-pdf/releases) 的 `FastPdf-<版本>-win-x64.zip`，解壓縮後執行 `FastPdf.exe`。操作方式見 [使用說明](tools/使用說明.txt)。
- 規格與架構：https://claude.ai/artifact/W4JG7nAM3vxYoqCBHddY3X

## 發生錯誤時（1.8.1 起）

在「更多」選「時間與錯誤紀錄」，或在檔案總管的網址列輸入 `%LOCALAPPDATA%\FastPdf`。取出 `errors.log`，需要較早的紀錄時再取 `errors.previous.log`。各檔上限 256 KiB。只提供需要的日誌，請勿傳送含有開檔紀錄的整個資料夾。

日誌留在本機，記錄 UTC 時間、版本、操作階段、錯誤類型或代碼，以及可取得的堆疊位置。程式不寫入例外訊息原文、文件內容、密碼、檔名或完整路徑。正常取消與密碼提示不算錯誤。

程式若突然結束，請再開一次。遇到斷電、強制終止或原生元件故障，可能只能在下次啟動記下上次未正常結束及其啟動時間。這筆紀錄無法判定原因。經 UAC 提權的程式不寫這份日誌。無法寫入、磁碟已滿或啟動太早失敗時，可能沒有紀錄。

## 從其他 Fast 工具開啟文件（1.8.0 起）

支援互開的 Fast 工具可以把 PDF 帶到指定頁面、並排顯示兩個版本，或預填合併、轉 Word、批次處理與資料夾搜尋。比對差異、合併、轉檔、搜尋和儲存都由使用者啟動。已開啟的工具視窗若有不同的內容，會保留原來的工作。

提供的操作為 `open`、`compare`、`merge`、`word`、`batch`、`find` 和 `show`。`find` 只預填搜尋視窗，FastPdf 不提供回傳搜尋結果的 `search`。開發時可用 `--capabilities` 檢查功能，`--request` 與具名管道的格式及相容性規則見 [Fast 共用協定](https://github.com/cct08311github/fast-common/blob/f60e38acaaefc259b5db16d2c0125065ba5cc706/protocol/SPEC.md)。

## 專案內容

| 位置 | 內容 |
|---|---|
| `src/FastPdf.Engine` | 唯一呼叫 PDFium 的部分：單一執行緒、依優先順序排隊；另以獨立程序呼叫 qpdf 處理頁面與內容 |
| `src/FastPdf.Ocr` | 在本機辨識掃描頁的文字：找出文字行、辨識、排出閱讀順序 |
| `src/FastPdf.App` | Avalonia 視窗、列印、頁籤還原、單一執行個體 |
| `fast-common/protocol/csharp` | 以 Git 子模組固定版本的 Fast.Protocol，負責工具間的請求與回覆 |
| `src/FastPdf.Preview` | 檔案總管與 Outlook 的預覽元件，由 Windows 載入，只讀不寫 |
| `tests/FastPdf.Tests` | 引擎與頁面工具的測試，含損壞檔案 |
| `tools/pack.ps1` | 在 Windows 上建置程式資料夾與下載用的 zip |
| `tools/check-windows.ps1` | 在 Windows 上實際操作程式、截圖並量時間 |
| `tools/check-requests.ps1` | 在全新的 Windows Actions 執行環境操作打包後的程式，檢查請求與頁籤還原 |
| `tools/check-preview.ps1` | 在 Windows 上以 64 位元、32 位元的測試視窗與檔案總管檢查預覽，包括整台電腦的登記 |
| `tools/make-empty-font.py` | 產生辨識文字用的空白字型 |
| `tools/make-compare.py` | 產生比對測試用的虛構文件 |
| `licenses` | 開放原始碼元件的授權文字，隨程式一起發佈 |

## 建置與測試

請使用 `global.json` 指定的 .NET SDK。先在專案根目錄取得子模組，再還原套件。

```
git submodule update --init --checkout fast-common
dotnet restore FastPdf.slnx --locked-mode
dotnet build FastPdf.slnx --no-restore -c Release
```

Native AOT 必須在 Windows 上建置，需要 Visual Studio 的 C++ 工具。操作檢查會截取桌面、登記及移除預覽與檔案關聯，並反覆重建測試使用者的設定。只在全新的拋棄式 Windows 虛擬機或 GitHub Actions 執行。若已有 FastPdf 設定或程式正在執行，檢查會停止。

```
./tools/pack.ps1
./tools/check-windows.ps1 -Isolated -Program artifacts/FastPdf/FastPdf.exe -Results artifacts/results
```

`dotnet test --project tests/FastPdf.Tests` 執行測試。頁面工具與編輯的測試需要環境變數 `FASTPDF_TEST_QPDF` 指向 qpdf 執行檔，文字辨識的測試另外需要 `FASTPDF_TEST_OCR` 指向模型資料夾（`tools/pack.ps1` 產生的 `artifacts/FastPdf/ocr`）。沒有設定時會略過。

每個 pull request 由 GitHub Actions 建置並檢查。檢查會在同一台 Windows 主機交替啟動 1.8.1 與候選版，分別量測一般與顯示卡繪製模式開啟 300 頁文件的時間。每個版本、每種模式各量 21 次。原始時間、中位數與候選版首頁預讀使用次數在 `check-results` 的 `startup.txt`，測試用成品在 `FastPdf-win-x64`。

## 發佈新版

修改 `Directory.Build.props` 的 `Version` 與 `tools/release-notes.md`，合併到 `main`。檢查通過後會自動建立該版本的 release；版本號沒變就不會重複發佈。

版本號是「主版本.大功能.小功能或改進.修正」四碼。一次發佈只看最大的那一項，只進一次，後面的碼歸零。第一碼要先取得使用者同意。

## 資料安全

- 直接存回原檔時，先寫入暫存檔並重新開啟檢查，再取代原檔。開啟之後被別人改過的檔案不會被蓋掉。讀取時連線中斷過、內容可能不完整的檔案也不會寫回原檔。
- 合併、拆分與重排一律寫成新檔案。
- 修改內文與圖片時只改動該處的內容，並比對前後畫面；其他地方有變化就不套用。
- 「遮蓋再重打」與刪除文字不是機密清除：遮住的內容仍在檔案裡。
- 「清除機密資料」一律寫成新檔，預設整份轉成圖片。取消勾選時，有標示的頁面先塗黑再轉成圖片，其他頁面複製到空白檔案，只帶過頁面真正用到的圖片、字型與元件，再清掉附件、屬性、照片的拍攝資訊與隱藏資料；無法確認的頁面也轉成圖片。新檔要重新打開檢查通過才會保留。沒有標示的頁面，其中看不見的文字不會清除，共用的字型也可能看得出清除的部分用過哪些字，除非全部轉成圖片。
- PDF 的處理都在本機完成。讀取網路共用資料夾時 Windows 可能會自動登入。其他工具帶入的路徑若無法確認伺服器正在使用，會先詢問。連結要使用者確認後才交給瀏覽器開啟，PDF 內的其他動作不會執行。
- 以 `temporary` 開啟不新增歷史或下次還原的項目。同一文件若已有一般頁籤，會保留原本的還原資料與未儲存的修改。這個選項不會刪除來源檔案或清除先前的紀錄。
- PDFium 不含 JavaScript 與 XFA；表單可以填寫，但不會執行其中的計算。
- 程式庫只從程式資料夾與 System32 載入，不從 PDF 所在的資料夾載入。
- 文字辨識在本機執行，頁面內容不會離開電腦。它的程式庫只從程式的 `ocr` 資料夾以完整路徑載入。
- 印章與簽名圖以 Windows 帳號加密（DPAPI）存放。蓋上的印章只是圖片，不是電子簽章。
- 密碼不寫入磁碟，也不出現在命令列上。
- 當機回報不含文件內容；列印佇列與時間紀錄不含檔名。`state.txt` 會記錄開過的檔案路徑，`inbox.txt` 會記錄收件匣資料夾裡的檔名；程式不在該資料夾寫入任何東西。
- Outlook 預覽需要系統管理員執行一次。那個步驟只接受同一次建置產生的兩個程式庫（比對指紋，數位簽章不影響比對），複製到只有系統管理員能改的資料夾，也不在使用者的資料夾寫入任何檔案。
- 發佈的 zip 附有來源證明，可用 `gh attestation verify FastPdf-<版本>-win-x64.zip --repo cct08311github/fast-pdf` 檢查。
- 套件版本由 `packages.lock.json` 鎖定，還原時檢查已知漏洞；qpdf 與辨識模型的下載要符合指定的雜湊值。

已知限制：PDFium 與視窗在同一個程序內，沒有另外的沙箱；程式沒有數位簽章。

## 授權

本專案的程式碼採用 [MIT 授權](LICENSE)。隨程式發佈的第三方元件各有自己的授權，見 [licenses](licenses)。
