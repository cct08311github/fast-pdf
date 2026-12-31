using FastPdf.Engine;

namespace FastPdf.App;

/// <summary>Says in plain Chinese what went wrong. The technical text follows only when nothing better is known.</summary>
internal static class Problems
{
    public static string Explain(Exception e) => e switch
    {
        PdfOpenException open => MainWindow.Explain(open),
        FileChangedException => "檔案在開啟之後被改過或移走了。",
        PageToolException tool => tool.Error switch
        {
            PageToolError.FileExists => $"已經有同名的檔案：{SafeText.Line(tool.Message)}",
            PageToolError.ReplacesSource => "新檔案不能蓋掉原檔，請換一個檔名。",
            PageToolError.Encrypted => "有加密保護的檔案不能合併。",
            PageToolError.NotAllowed => "這份 PDF 的權限設定不允許變更頁面。",
            PageToolError.NotStarted => $"頁面處理工具無法啟動，可能是檔案不完整或被防毒軟體擋下：{SafeText.Line(tool.Message)}",
            _ => $"頁面處理工具回報錯誤：{SafeText.Line(tool.Message)}",
        },
        FileNotFoundException or DirectoryNotFoundException or DriveNotFoundException => "找不到檔案，可能已經移走、改名或刪除。",
        UnauthorizedAccessException => "沒有存取這個檔案或資料夾的權限。",
        PathTooLongException => "檔案路徑太長。",
        System.ComponentModel.Win32Exception win => $"Windows 無法執行這個動作（代碼 {win.NativeErrorCode}）。",
        // The low half of HResult is the Windows error number.
        IOException io => (io.HResult & 0xFFFF) switch
        {
            32 or 33 => "檔案正被其他程式使用。",
            39 or 112 => "磁碟空間不足。",
            19 => "磁碟有寫入保護。",
            53 or 59 or 64 or 67 or 121 or 1231 or 1232 => "連不上檔案所在的伺服器，請檢查網路。",
            _ => io.InnerException is IOException inner && inner != io ? Explain(inner) : SafeText.Line(io.Message),
        },
        _ => e.InnerException is null ? SafeText.Line(e.Message) : $"{SafeText.Line(e.Message)}\n{SafeText.Line(e.InnerException.Message)}",
    };
}
