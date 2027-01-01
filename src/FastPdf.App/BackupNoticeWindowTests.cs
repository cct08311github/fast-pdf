using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using FastPdf.Engine;
using static FastPdf.App.SelfTest;

namespace FastPdf.App;

internal sealed partial class MainWindow
{
    // InterruptionTests holds a real backup open on Windows. Here the same kind of result
    // exercises the notices without a file picker, a race with deletion or opening an export.
    internal static class BackupNoticeWindowTests
    {
        private const string Kept = "新檔已儲存。舊內容仍保留在同一個資料夾的「.sample.bak」，請確認後再處理。";
        private const string Failed = "舊檔保留在「.sample.bak」，新檔沒有寫成。";

        internal static async Task RunAsync(MainWindow window)
        {
            var tab = window.CurrentTab ?? throw new InvalidOperationException("No open test file.");
            Expect(window.OwnedWindows.Count == 0, "Another window is open before the backup checks.");
            var error = new BackupKeptException(Kept, saved: true);
            await CheckDialogAsync(window, window.ShowSavedBackupAsync(tab, error, saveAs: false),
                "已儲存，請再確認", $"{tab.Name}\n\n{Kept}", "確定");
            await CheckDialogAsync(window, window.ShowSavedBackupAsync(tab, error, saveAs: true),
                "已另存新檔，請再確認", Kept, "確定");

            foreach (var name in new[] { "marks.docx", "marks.xlsx" })
            {
                var path = Path.Combine("example", name);
                var plain = $"{name}，共 3 筆標註。";
                Expect(MarkupWindow.Describe(path, 3, null) == plain, "A normal export reported a leftover backup.");
                var file = new WordFile(path, MarkupWindow.Describe(path, 3, Kept));
                var asking = window.ConfirmMarkupExportAsync(file);
                await CheckDialogAsync(window, asking, "已匯出", $"{plain}\n\n{Kept}", "關閉");
                Expect(!await asking, "Closing the notice requested opening the export.");
            }

            await CheckToolAsync(window);
            Expect(window.CurrentTab == tab && window.OwnedWindows.Count == 0, "A backup notice changed tabs or stayed open.");
        }

        private static async Task CheckDialogAsync(MainWindow owner, Task showing, string title, string expected, string close)
        {
            var dialog = owner.OwnedWindows.Single();
            try
            {
                await Until(() => dialog.GetVisualDescendants().OfType<SelectableTextBlock>().Any(t => t.Bounds.Height > 0),
                    "The backup message did not appear.");
                var message = dialog.GetVisualDescendants().OfType<SelectableTextBlock>().Single();
                Expect(dialog.Title == title && message.IsVisible && message.Text == expected,
                    $"The {title} dialog lost or repeated part of its backup notice.");
                var button = dialog.GetVisualDescendants().OfType<Button>().Single(b => Equals(b.Content, close));
                Expect(button.IsDefault && button.IsEffectivelyEnabled, "The safe choice was not the default.");
                button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                await showing.WaitAsync(TimeSpan.FromSeconds(10));
            }
            finally { if (dialog.IsVisible) dialog.Close(); }
        }

        private static async Task CheckToolAsync(MainWindow owner)
        {
            var tool = new BackupTool { Width = 540, Height = 180 };
            tool.Show(owner);
            try
            {
                await Until(() => tool.GetVisualDescendants().OfType<Button>().Any(b => b.Classes.Contains("primary")),
                    "The tool did not open.");
                var go = tool.GetVisualDescendants().OfType<Button>().Single(b => b.Classes.Contains("primary"));
                foreach (var saved in new[] { true, false })
                {
                    tool.WasSaved = saved;
                    go.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    await Until(() => !tool.IsRunning, "The tool did not finish.");
                    var text = tool.GetVisualDescendants().OfType<TextBlock>().Single(t => t.Text?.Contains(".sample.bak") == true);
                    await Until(() => text.Bounds.Width > 0 && text.Bounds.Height > 0, "The tool notice was not laid out.");
                    Expect(text.IsVisible && text.Text == (saved ? Kept : $"沒有完成。{Failed}") && go.IsEffectivelyEnabled,
                        "The tool confused a saved file with an unsuccessful save.");
                }
            }
            finally { if (tool.IsVisible) tool.Close(); }
        }

        private sealed class BackupTool : ToolWindow
        {
            public bool WasSaved { get; set; }
            public BackupTool() : base("", "go") => Build(new Panel());
            protected override Task RunAsync(CancellationToken ct) =>
                Task.FromException(new BackupKeptException(WasSaved ? Kept : Failed, WasSaved));
        }
    }
}
