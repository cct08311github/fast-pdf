using FastPdf.Engine;
using FastPdf.Engine.Word;
using static FastPdf.App.SelfTest;

namespace FastPdf.App;

internal sealed partial class MainWindow
{
    internal static class CleanNoticeWindowTests
    {
        private static void CheckSummaries()
        {
            const string backup = "舊內容仍保留在「sample.bak」。";
            var unfinished = SearchGaps.Unfinished([new(2, SearchGapReason.Pictures)], skipped: 1);
            foreach (var partial in new[] { false, true })
            foreach (var kept in new[] { false, true })
            {
                var note = kept ? backup : null;
                var result = new RedactionResult(2, [0], partial ? [1] : []) { BackupNote = note };
                var clean = CleanFileWindow.Describe("clean.pdf", result, all: !partial, unfinished: partial ? unfinished : null);
                Check(clean, "clean.pdf");
                Check(clean, "已清除 2 處");
                Check(clean, "整份文件都已轉成圖片", !partial);
                Check(clean, "第 2 頁沒有標示", partial);
                Check(clean, "還沒查完", partial);
                Check(clean, "其中 1 行沒有檢查", partial);
                Check(clean, "第 3 頁有圖片", partial);
                Check(clean, backup, kept);
                Check(clean, "請打開新檔從頭看一次");

                var export = new WordExportResult(4, partial ? [1] : [], partial ? [3] : [], 0) { BackupNote = note };
                var word = WordWindow.Describe("export.docx", export);
                Check(word, "export.docx");
                Check(word, "由 4 頁 PDF 轉換而成");
                Check(word, "請對照原稿檢查一次");
                Check(word, "1 頁只有圖片", partial);
                Check(word, "沒有文字資料）：第 2 頁", partial);
                Check(word, "1 頁無法完整轉換", partial);
                Check(word, "在 Word 裡是空白的：第 4 頁", partial);
                Check(word, backup, kept);
            }

            static void Check(string summary, string part, bool present = true)
            {
                var first = summary.IndexOf(part, StringComparison.Ordinal);
                Expect(present ? first >= 0 && first == summary.LastIndexOf(part, StringComparison.Ordinal) : first < 0,
                    $"Expected '{part}' {(present ? "once" : "to be absent")} in: {summary}");
            }
        }

        // TryRedaction has marked the fixture. Cancel the dialog before choosing any output.
        internal static async Task RunAsync(MainWindow window)
        {
            CheckSummaries();
            if (window.CurrentTab is not { Document: not null, Marks.Count: > 0, HasUnusedMarks: true, Searching: 0 } tab
                || window._makeClean is not { } button || window.OwnedWindows.Count != 0)
                throw new InvalidOperationException("Expected an idle marked tab with no dialogs.");

            var marks = tab.Marks.ToArray();
            var (status, visible, timed) = (window._status.Text, window._notice.IsVisible, window._noticeTimer.IsEnabled);
            try
            {
                for (var count = 2; count >= 0; count--)
                {
                    tab.Searching = count;
                    window.UpdateMarks();
                    Expect(button.IsEnabled == (count == 0), $"Wrong clean button state with {count} searches.");
                    window._noticeTimer.Stop();
                    window._notice.IsVisible = false;
                    window._status.Text = "";
                    var action = window.MakeCleanFileAsync();
                    try
                    {
                        await Until(() => action.IsCompleted || window.OwnedWindows.Count > 0, "No response to the clean command.");
                        if (action.IsCompleted) await action;
                        if (count > 0)
                            Expect(action.IsCompleted && window.OwnedWindows.Count == 0 && window._notice.IsVisible
                                && window._status.Text == "還在尋找，完成後才能產生新檔", $"Cleaning was not refused with {count} searches.");
                        else
                            Expect(!action.IsCompleted && window.OwnedWindows is [CleanFileWindow { IsVisible: true }],
                                "Cleaning did not become available after the last search.");
                    }
                    finally
                    {
                        foreach (var dialog in window.OwnedWindows.OfType<CleanFileWindow>().ToArray()) dialog.Close();
                    }
                    await action.WaitAsync(TimeSpan.FromSeconds(10));
                    Expect(window.CurrentTab == tab && tab.Marks.SequenceEqual(marks) && tab.HasUnusedMarks && tab.Searching == count,
                        "A rejected or cancelled clean command changed the marks.");
                }
            }
            finally
            {
                tab.Searching = 0;
                window.UpdateMarks();
                window._noticeTimer.Stop();
                window._status.Text = status;
                window._notice.IsVisible = visible;
                if (timed) window._noticeTimer.Start();
            }
        }
    }
}
