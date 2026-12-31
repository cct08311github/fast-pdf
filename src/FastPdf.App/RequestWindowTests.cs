using Avalonia.Controls;
using Avalonia.VisualTree;
using Fast.Protocol;
using static FastPdf.App.SelfTest;

namespace FastPdf.App;

/// <summary>Checks the real tools without clicking a button that starts work.</summary>
internal static class RequestWindowTests
{
    public static async Task RunAsync(MainWindow window, string file)
    {
        var original = window.CurrentTab!;
        var folder = Path.GetDirectoryName(file)!;
        var copy = original.Path;
        await window.HandleRequestAsync(new ShowAction());
        Expect(window.CurrentTab == original && window.OwnedWindows.Count == 0, "Show changed the workspace.");

        await window.HandleRequestAsync(new FindAction("first", folder));
        var first = window.OwnedWindows.OfType<FolderSearchWindow>().Single();
        await Until(() => first.GetVisualDescendants().OfType<TextBox>().Any(box => box.Text == "first"), "Find did not fill in the query.");
        first.GetVisualDescendants().OfType<TextBox>().Single(box => box.Text == "first").Text = "typing";
        await window.HandleRequestAsync(new FindAction("second"));
        var second = window.OwnedWindows.OfType<FolderSearchWindow>().Single(w => w != first);
        await window.HandleRequestAsync(new FindAction("second"));
        Expect(window.OwnedWindows.Count == 2 && first.Input == (folder, "typing") && second.Input == ("", "second"), "Find replaced or reused a different query.");
        Expect(first.Status == "" && second.Status == "" && first.Rows.Count + second.Rows.Count == 0, "Find started a search.");
        first.Close();
        second.Close();

        // Test both orders. The result must not depend on file timestamps.
        await window.HandleRequestAsync(new CompareAction([new(copy), new(file)]));
        var left = window.OwnedWindows.OfType<CompareWindow>().Single();
        await window.HandleRequestAsync(new CompareAction([new(file), new(copy)]));
        var right = window.OwnedWindows.OfType<CompareWindow>().Single(w => w != left);
        Expect(left.Files == (copy, file) && right.Files == (file, copy), "Compare lost the sender's order or replaced an existing pair.");
        Expect(!left.IsComparing && !right.IsComparing && left.Result is null && right.Result is null, "Compare started finding differences.");
        left.Close();
        right.Close();
        await CheckComparePasswordsAsync(window, folder);
        await CheckWordRetryAsync(window, folder);

        // A missing file must stay in the list until the user asks to merge.
        var missing = Path.Combine(folder, $"{Guid.NewGuid():N}.pdf");
        await CheckDialogAsync<MergeWindow>(window, new MergeAction([new(copy), new(missing), new(copy)]),
            merge => Expect(merge.Files.SequenceEqual([copy, missing, copy]), "Merge changed the list of files."));
        var many = Enumerable.Repeat(new FileRef(copy), 10_000).ToArray();
        await CheckDialogAsync<BatchWindow>(window, new BatchAction(many),
            batch => Expect(batch.Files.Count() == many.Length, "Batch truncated the request."));
        await CheckDialogAsync<BatchWindow>(window, new WordAction([new(file), new(copy)]),
            batch => Expect(batch.Work == BatchWork.Word && batch.Files.SequenceEqual([file, copy]), "Word did not prepare a Word batch."));

        var other = Path.Combine(folder, "contract-old.pdf");
        await CheckDialogAsync<WordWindow>(window, new WordAction([new(other)]),
            word => Expect(word.Document.FilePath == other && word.Document == window.CurrentDocument, "Word opened the wrong document."));
        var opened = window.CurrentTab!;
        await window.HandleRequestAsync(new OpenAction([new(copy)]));
        Expect(window.CurrentTab == original, "Open did not return to the existing tab.");
        await window.CloseTabAsync(opened);

        await window.HandleRequestAsync(new WordAction([new(missing)])).WaitAsync(TimeSpan.FromSeconds(10));
        Expect(window.CurrentTab is { Problem: not null, Document: null } && window.OwnedWindows.Count == 0, "Word used a different tab when opening failed.");
        await window.CloseTabAsync(window.CurrentTab!);
        Expect(window.CurrentTab == original, "The original tab was not restored.");
    }

    internal static async Task CheckCancelledReplacementAsync(CompareWindow compare, string folder)
    {
        var files = compare.Files;
        var views = compare.Views;
        var result = compare.Result;
        var pane = compare.GetVisualDescendants().OfType<ComparePane>().Single(p => p.View == views.Old);
        var opening = compare.LoadAsync(pane, Path.Combine(folder, "E_enc_user.pdf"));
        await Until(() => compare.OwnedWindows.Count == 1, "No password prompt for the replacement.");
        compare.OwnedWindows.Single().Close();
        await opening.WaitAsync(TimeSpan.FromSeconds(10));
        Expect(compare.Files == files && compare.Views == views && result is not null && ReferenceEquals(compare.Result, result),
            "A cancelled replacement cleared the existing files or comparison.");

        // Do not mix one side of the next pair with the other side of the previous pair.
        await compare.LoadAsync(Path.Combine(folder, "A.pdf"), Path.Combine(folder, $"{Guid.NewGuid():N}.pdf"));
        Expect(compare.Files == files && compare.Views == views && ReferenceEquals(compare.Result, result),
            "A failed pair left documents from two different comparisons.");
    }

    private static async Task CheckWordRetryAsync(MainWindow window, string folder)
    {
        var original = window.CurrentTab!;
        var file = Path.Combine(folder, "E_enc_user.pdf");
        var request = new WordAction([new(file)]);
        DocTab? retry = null;
        for (var attempt = 0; attempt < 2; attempt++)
        {
            var opening = window.HandleRequestAsync(request);
            await Until(() => opening.IsCompleted || window.OwnedWindows.Count != 0, "Missing password question for Word.");
            Expect(window.OwnedWindows.Count == 1 && window.OwnedWindows[0].Title == "需要密碼", "A fresh request did not ask for the password.");
            retry ??= window.CurrentTab!;
            Expect(window.CurrentTab == retry, "Retrying the password duplicated a tab.");
            window.OwnedWindows[0].Close();
            await opening.WaitAsync(TimeSpan.FromSeconds(10));
            Expect(window.CurrentTab is { Document: null, Problem: not null } tab && tab.Path == file && window.OwnedWindows.Count == 0,
                "Cancelling the password started a conversion or discarded the tab.");
        }
        window.Open(original.Path);
        await window.CloseTabAsync(retry!);
        Expect(window.CurrentTab == original, "Retrying a Word request lost the original tab.");
    }

    private static async Task CheckComparePasswordsAsync(MainWindow window, string folder)
    {
        // The two panes open separate copies of the same fixture. The name alone cannot tell them apart.
        var file = Path.Combine(folder, "E_enc_user.pdf");
        var request = new CompareAction([new(file), new(file)]);
        var opening = window.HandleRequestAsync(request);
        await Until(() => window.OwnedWindows.OfType<CompareWindow>().Any(), "The request did not open a comparison.");
        var compare = window.OwnedWindows.OfType<CompareWindow>().Single();
        foreach (var role in new[] { "舊版", "新版" })
        {
            await Until(() => compare.OwnedWindows.Any(w => w.IsVisible && w.GetVisualDescendants().OfType<SelectableTextBlock>()
                .Any(t => t.Text?.StartsWith($"「{role}」", StringComparison.Ordinal) == true)), $"Missing or out-of-order {role} password dialog.");
            var prompt = compare.OwnedWindows.Single();
            await window.HandleRequestAsync(new ShowAction());
            Expect(MainWindow.PendingDialog(window) == prompt && compare.OwnedWindows.Count == 1 && compare.Files == (file, file),
                "A password prompt was hidden, overlapped another or changed the inputs.");
            prompt.Close();
        }
        await opening.WaitAsync(TimeSpan.FromSeconds(10));
        Expect(compare.OwnedWindows.Count == 0 && compare.Files == (file, file) && compare.Views is (null, null), "Cancellation lost a file or opened a protected document.");
        compare.Close();

        opening = window.HandleRequestAsync(request);
        await Until(() => window.OwnedWindows.OfType<CompareWindow>().Any(), "The request did not open a comparison again.");
        compare = window.OwnedWindows.OfType<CompareWindow>().Single();
        await Until(() => compare.OwnedWindows.Count > 0, "No password prompt before closing the comparison.");
        compare.Close();
        await opening.WaitAsync(TimeSpan.FromSeconds(10));
        Expect(!compare.IsVisible && compare.OwnedWindows.Count == 0, "A closed comparison asked for another password.");
    }

    internal static async Task CancelWhileEditingAsync(MainWindow window, string file)
    {
        var (tab, card) = (window.CurrentTab, window.OpenCard);
        var asking = window.HandleRequestAsync(new WordAction([new(file)]));
        await Until(() => asking.IsCompleted || window.OwnedWindows.Count > 0, "No confirmation before switching away from the editor.");
        var prompt = window.OwnedWindows.Single();
        Expect(prompt.Title == "正在編輯", "The request bypassed the open editor.");
        prompt.Close();
        await asking.WaitAsync(TimeSpan.FromSeconds(10));
        Expect(card is not null && window.CurrentTab == tab && window.OpenCard == card, "Cancelling the request lost the edit.");
    }

    private static async Task CheckDialogAsync<T>(MainWindow window, RequestAction request, Action<T> check) where T : ToolWindow
    {
        var showing = window.HandleRequestAsync(request);
        await Until(() => showing.IsCompleted || window.OwnedWindows.OfType<T>().Any(), $"Waiting for {typeof(T).Name}.");
        if (showing.IsCompleted) await showing;
        var dialog = window.OwnedWindows.OfType<T>().Single();
        try
        {
            Expect(!dialog.IsRunning && !showing.IsCompleted, $"{typeof(T).Name} did not wait for the user.");
            check(dialog);
        }
        finally
        {
            dialog.Close();
            await showing.WaitAsync(TimeSpan.FromSeconds(10));
        }
    }
}
