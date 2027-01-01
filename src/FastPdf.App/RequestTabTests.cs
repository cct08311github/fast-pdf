using Avalonia.Controls;
using Avalonia.VisualTree;
using Fast.Protocol;
using static FastPdf.App.SelfTest;

namespace FastPdf.App;

internal sealed partial class MainWindow
{
    /// <summary>Exercises real tabs on copies of the three-page fixture. State stays in memory.</summary>
    internal static class RequestTabTests
    {
        internal static async Task RunAsync(MainWindow window, string folder, string features)
        {
            var original = window.CurrentTab!;
            var count = window._tabs.Count;
            var first = Path.Combine(folder, "request-first.pdf");
            var last = Path.Combine(folder, "request-last.pdf");
            File.Copy(features, first, overwrite: true);
            File.Copy(features, last, overwrite: true);
            Expect(window._options.Preload is null, "The application kept the startup document and page.");

            var state = new AppState();
            state.Snapshot([original], original);
            void CheckPrivate()
            {
                var lines = state.Snapshot(window._tabs.Skip(count).Prepend(original), window.CurrentTab);
                Expect(state.CurrentTab == original.Path && !lines.Any(line => line.EndsWith(first, StringComparison.OrdinalIgnoreCase)
                    || line.EndsWith(last, StringComparison.OrdinalIgnoreCase)), "A temporary visit changed the saved session.");
            }

            // This asks the gate only, without opening a file or connecting to a server.
            var asking = MayConnectAsync(window, [@"\\unused.invalid\docs\a.pdf"]);
            await Until(() => asking.IsCompleted || window.OwnedWindows.Count != 0, "No connection question.");
            var dialog = window.OwnedWindows.Single();
            Expect(dialog.Title == "要連線到網路位置嗎？", "An unknown server did not need permission.");
            dialog.Close();
            Expect(!await asking && window.CurrentTab == original, "Cancelling a connection did not stop the request.");

            // A local drive can hide a link to a server. Check the session before and after refusing the open.
            if (OperatingSystem.IsWindows())
            {
                var link = Path.Combine(folder, $"{Guid.NewGuid():N}.pdf");
                try { File.CreateSymbolicLink(link, @"\\unused.invalid\docs\a.pdf"); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                    throw new IOException("The connection test requires permission to create a symbolic link.", e);
                }
                try
                {
                    await RefuseAsync(background: false);
                    await RefuseAsync(background: true);
                }
                finally { File.Delete(link); }

                // Select a local tab while its background path check is pending, then leave it at once.
                window.OpenFiles([original.Path, last]);
                var switching = window.Find(last)!;
                Expect(switching.Loading is null, "The second file was opened before selection.");
                switching.NeedsConnectionCheck = true; // Also exercise the race if the disk check has already finished.
                window.SelectTab(switching);
                window.SelectTab(original);
                await switching.Loading!.WaitAsync(TimeSpan.FromSeconds(10));
                Expect(switching.Document is not null && switching.Problem is null && !switching.NeedsConnectionCheck
                    && window.CurrentTab == original && window.OwnedWindows.Count == 0
                    && new AppState().Snapshot([original, switching], original).Contains($"tab\t{last}"),
                    "A quick tab switch blocked a local file or lost it from the session.");
                await window.CloseTabAsync(switching);

                async Task RefuseAsync(bool background)
                {
                    window.OpenRequested(background ? new OpenAction([new(original.Path), new(link), new(last)]) : new OpenAction([new(link)]));
                    var blocked = window.Find(link)!;
                    void CheckSelection()
                    {
                        var lines = state.Snapshot([original, blocked], blocked);
                        Expect(state.StartTab == original.Path && !lines.Any(l => l.EndsWith(link, StringComparison.OrdinalIgnoreCase)),
                            "A pending or refused connection entered the saved session.");
                    }
                    CheckSelection();
                    if (background)
                    {
                        var local = window.Find(last)!;
                        Expect(window.CurrentTab == original && blocked.Loading is null && local.Loading is null,
                            "A background document started loading.");
                        await Until(() => !local.NeedsConnectionCheck, "The local tab was not checked.");
                        var lines = state.Snapshot([original, blocked, local], original);
                        Expect(lines.Contains($"tab\t{last}") && !state.Tabs.Contains(link) && local.Loading is null && blocked.Loading is null,
                            "Only the local background tab should be remembered, without opening either document.");
                        window.SelectTab(blocked);
                    }
                    await Until(() => blocked.Problem is not null || window.OwnedWindows.Count != 0, "No question about the link.");
                    var question = window.OwnedWindows.Single();
                    Expect(question.Title == "要連線到網路位置嗎？", "The link did not ask about its server.");
                    CheckSelection();
                    question.Close();
                    await blocked.Loading!.WaitAsync(TimeSpan.FromSeconds(10));
                    Expect(blocked.Document is null && blocked.NeedsConnectionCheck, "The link was not refused.");
                    CheckSelection();
                    state.Snapshot([blocked], blocked);
                    Expect(state.StartTab is null && !state.Tabs.Contains(link), "The refused link would reopen on its own.");
                    state.Snapshot([original], original);
                    window.Open(original.Path);
                    await window.CloseTabAsync(blocked);
                    if (background) await window.CloseTabAsync(window.Find(last)!);
                }
            }

            // The drive changed after preloading, and another tab is active. Discard the old document
            // without waiting for a user answer. A cached document may have released its file already.
            var waiting = window.AddTab(first);
            waiting.NeedsConnectionCheck = true;
            var preload = EarlyPage.Start(first, window._options.Settings, default);
            await window.LoadAsync(waiting, preload);
            Expect(preload.Document.IsCompletedSuccessfully && waiting.NeedsConnectionCheck, "The abandoned open was not observed.");
            try
            {
                await (await preload.Document).SelectPageAsync(0);
                throw new InvalidOperationException("The abandoned document was still open.");
            }
            catch (OperationCanceledException) { } // A closed document rejects further page work.
            Expect(waiting.Problem is not null && waiting.Document is null, "An inactive tab tried to connect.");
            var failed = EarlyPage.Start(Path.Combine(folder, $"{Guid.NewGuid():N}.pdf"), null, default);
            await window.LoadAsync(waiting, failed);
            Expect(failed.Document.IsFaulted && waiting.NeedsConnectionCheck && waiting.Document is null,
                "A failed preload replaced the connection check.");
            var jumped = false;
            waiting.WhenOpen = () => jumped = true;
            var restored = window.AddTab(last);
            restored.Restored = true;
            var tab = window.OpenRequested(new OpenAction([
                new(first, Page: 2), new(last, Page: 9_007_199_254_740_991), .. Enumerable.Repeat(new Place(first, Page: 1), 9_998)
            ], Temporary: true));
            var lazy = window._tabs[^1];
            Expect(tab == waiting && lazy == restored && window.CurrentTab == tab && window._tabs.Count == count + 2 && window._tabs[^2] == tab
                && tab.Path == first && lazy.Path == last && lazy.Loading is null && lazy.Document is null,
                "The request did not open the tabs in order or loaded a background tab.");
            // A late answer about a restored file must not remove a tab requested since then.
            var missing = window.AddTab(Path.Combine(folder, $"{Guid.NewGuid():N}.pdf"));
            missing.Restored = true;
            var removed = await window.RemoveMissingAsync([last, missing.Path]);
            Expect(removed.Count == 1 && removed[0] == missing && window._tabs.Contains(lazy) && lazy.Loading is null,
                "A late startup check removed a requested tab or opened it.");
            await CheckPageAsync(tab, 1);
            Expect(!jumped, "An earlier search overrode the page in a later request.");
            Expect(!tab.NeedsConnectionCheck, "An approved tab still needs permission.");
            CheckPrivate();
            // Selecting a tab is a visit. Opening the file would make it an ordinary tab.
            window.SelectTab(lazy);
            await CheckPageAsync(lazy, 2);
            CheckPrivate();
            // Ctrl+Tab is a selection too, even if this restored tab shows a previous open error.
            var selected = window.AddTab(Path.Combine(folder, $"{Guid.NewGuid():N}.pdf"));
            selected.Restored = true;
            selected.Problem = "The file could not be opened.";
            window.MoveTab(1);
            Expect((await window.RemoveMissingAsync([selected.Path])).Count == 0 && window.CurrentTab == selected,
                "A delayed check closed the tab selected from the keyboard.");
            await window.CloseTabAsync(selected);
            window.Open(original.Path);
            CheckPrivate();
            state.Remember(tab);
            await window.CloseTabAsync(tab);
            state.Remember(lazy);
            await window.CloseTabAsync(lazy);
            CheckPrivate();

            // Closing a different tab can remain pending while a save finishes.
            var saving = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var other = window.AddTab(last, temporary: true);
            other.Saving = saving.Task;
            var closing = window.CloseTabAsync(other);
            var opening = window.HandleRequestAsync(new OpenAction([new(first, Page: 2)], Temporary: true));
            Expect(!closing.IsCompleted && !opening.IsCompleted && window.CurrentTab == original,
                "The request was lost or ran while a tab was closing.");
            saving.SetResult(true);
            await Task.WhenAll(closing, opening).WaitAsync(TimeSpan.FromSeconds(10));
            var afterSave = window.CurrentTab!;
            Expect(afterSave.Path == first && window._tabs.Count == count + 1 && !window._tabs.Contains(other),
                "The accepted request did not open exactly once after the save.");
            await CheckPageAsync(afterSave, 1);
            // A file tool needs the saved input even when the saving tab is staying open.
            var writing = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            afterSave.Saving = writing.Task;
            var batching = window.HandleRequestAsync(new BatchAction([new(first)]));
            try
            {
                Expect(!batching.IsCompleted && window.OwnedWindows.Count == 0, "Batch did not wait for its input.");
            }
            finally { writing.SetResult(true); }
            await Until(() => batching.IsCompleted || window.OwnedWindows.Count != 0, "No batch after the save.");
            var batch = window.OwnedWindows.OfType<BatchWindow>().Single();
            Expect(!batch.IsRunning && batch.Files.SequenceEqual([first]), "Batch started or lost its input after the save.");
            batch.Close();
            await batching.WaitAsync(TimeSpan.FromSeconds(10));

            // Save As publishes the new path just before its task completes. Do not open a second copy.
            var renaming = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var renamed = window.AddTab(Path.Combine(folder, "before-save-as.pdf"), temporary: true);
            renamed.Saving = renaming.Task;
            var reopen = window.HandleRequestAsync(new OpenAction([new(last, Page: 2)], Temporary: true));
            try
            {
                await window.HandleRequestAsync(new ShowAction()).WaitAsync(TimeSpan.FromSeconds(2));
                Expect(!reopen.IsCompleted && window.CurrentTab == afterSave, "Open did not wait for Save As.");
                renamed.Path = last;
            }
            finally { renaming.SetResult(true); }
            await reopen.WaitAsync(TimeSpan.FromSeconds(10));
            Expect(window.CurrentTab == renamed && window._tabs.Count == count + 2, "Save As left duplicate tabs.");
            await CheckPageAsync(renamed, 1);
            window.Open(original.Path);
            await window.CloseTabAsync(renamed);
            await window.CloseTabAsync(afterSave);
            CheckPrivate();

            // A temporary visit to an existing document must not reload it, save edits or change its prior history.
            tab = window.OpenRequested(new OpenAction([new(first, Page: 2)]));
            await CheckPageAsync(tab, 1);
            var prior = tab.View!.State;
            var document = tab.Document!;
            // An edit can still be in flight before its first change is recorded.
            var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var edit = window.ChangeAsync(tab, 0, async d =>
            {
                await finish.Task;
                await d.AddNoteAsync(0, (300, 250), "selftest", AppState.Palette[0].Color, "selftest");
            });
            var merging = window.HandleRequestAsync(new MergeAction([new(first), new(last)]));
            try
            {
                Expect(!merging.IsCompleted && window.OwnedWindows.Count == 0, "Merge did not wait for the pending edit.");
            }
            finally { finish.SetResult(); }
            await edit.WaitAsync(TimeSpan.FromSeconds(10));
            await Until(() => merging.IsCompleted || window.OwnedWindows.Count != 0, "No merge after the edit.");
            var merge = window.OwnedWindows.OfType<MergeWindow>().Single();
            try
            {
                Expect(window.HasUnsavedChanges(first) && !merge.IsRunning, "Merge did not keep the unsaved change.");
                Button? MergeButton() => merge.GetVisualDescendants().OfType<Button>().SingleOrDefault(b => b.Classes.Contains("primary"));
                await Until(() => MergeButton() is not null, "No merge button.");
                MergeButton()!.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
                Expect(!merge.IsRunning && merge.IsVisible && merge.GetVisualDescendants().OfType<TextBlock>()
                    .Any(t => t.Text?.Contains("還沒儲存的修改") == true), "Merge did not stop before asking for an output file.");
            }
            finally { merge.Close(); }
            await merging.WaitAsync(TimeSpan.FromSeconds(10));
            var same = window.OpenRequested(new OpenAction([new(first, Page: 1)], Temporary: true));
            Expect(same == tab && same.Document == document && same.IsModified && same.View?.CurrentPage == 0,
                "Reusing a tab lost the pending edit or the requested page.");
            var session = window._state;
            session.Snapshot(window._tabs, same);
            Expect(session.CurrentTab == first && session.Tabs.Contains(first) && prior.Position > 0.5 && session.Find(first) == prior,
                "A temporary page replaced an existing tab's saved position.");
            var unconfirmed = new DocTab(last) { NeedsConnectionCheck = true };
            session.Snapshot([original, same, unconfirmed], unconfirmed);
            Expect(session.CurrentTab == first && !session.Tabs.Contains(last), "An unconfirmed network tab replaced the previous selection.");
            await document.UndoAsync();
            Expect(!tab.IsModified, "The test edit could not be undone.");
            window.Open(original.Path);
            await window.CloseTabAsync(tab);

            // Opened by the user, a temporary visit becomes an ordinary tab. So does it by an ordinary request.
            foreach (var open in new Action[] { () => window.Open(last), () => window.OpenRequested(new OpenAction([new(last)])) })
            {
                var visit = window.OpenRequested(new OpenAction([new(last)], Temporary: true));
                Expect(visit.Temporary, "A temporary request did not make a temporary tab.");
                open();
                Expect(!visit.Temporary, "A file the user opened stayed temporary.");
                await CheckPageAsync(visit, 0);
                Expect(session.Snapshot(window._tabs, visit).Contains($"tab\t{last}") && session.CurrentTab == last,
                    "An ordinary file was not remembered after the path check.");
                window.Open(original.Path);
                await window.CloseTabAsync(visit);
            }

            // A window beside the one that keeps the state reads it, brings back no tabs and writes nothing.
            var saved = Path.Combine(folder, "second-window-state.txt");
            string[] written = [$"tab\t{first}", $"current\t{first}", "author\tselftest"];
            var fresh = AppState.Load(file: Path.Combine(folder, $"{Guid.NewGuid():N}.txt"));
            Expect(fresh.CanSave && !Warns(fresh), "A first start was mistaken for an unreadable session.");
            File.WriteAllLines(saved, written);
            var alone = AppState.Load(alone: true, saved);
            Expect(alone.Tabs.Count == 0 && alone.StartTab is null && alone.Author == "selftest", "A second window brought back tabs.");
            Expect(!Warns(alone), "A second window reported a session failure.");
            alone.Save([original], original);
            Expect(File.ReadAllLines(saved).SequenceEqual(written), "A second window wrote the state.");
            using (File.Open(saved, FileMode.Open, FileAccess.Read, FileShare.None))
            {
                var unreadable = AppState.Load(file: saved);
                Expect(!unreadable.CanSave && unreadable.Tabs.Count == 0, "An unreadable session was writable.");
                Expect(Warns(unreadable) && !Warns(AppState.Load(alone: true, saved)),
                    "Only the main window should warn about disabled settings, tabs and inbox.");
                alone = unreadable;
            }
            alone.Save([original], original);
            Expect(File.ReadAllLines(saved).SequenceEqual(written), "An unreadable session was overwritten after the lock cleared.");
            Expect(!Warns(AppState.Load(file: saved)), "A readable session still reported a failure.");

            bool Warns(AppState loaded)
            {
                // Inspect the window before opening it, so it never starts another self-test.
                var probe = new MainWindow(new StartOptions([], folder), loaded);
                try
                {
                    return ((DockPanel)probe.Content!).Children.OfType<TextBlock>().Any(t =>
                        t.IsVisible && t.Text is { } text && text.Contains("設定") && text.Contains("頁籤") && text.Contains("收件匣"));
                }
                finally { probe.Close(); }
            }

            var many = Enumerable.Range(0, AppState.MaxTabs + 2).Select(i => new DocTab(Path.Combine(folder, $"tab-{i}.pdf"))).ToList();
            File.WriteAllLines(saved, many.Select(t => $"tab\t{t.Path}").Append($"current\t{many[^1].Path}"));
            var previous = AppState.Load(file: saved);
            Expect(previous.Tabs.Count == AppState.MaxTabs && previous.StartTab == many[^1].Path, "The selected tab in an old session was lost.");
            previous.Save(many, many[^2]);
            var limit = AppState.Load(file: saved);
            Expect(limit.Tabs.Count == AppState.MaxTabs && limit.StartTab == many[^2].Path, "The selected tab was past the session limit.");
            Expect(SafeText.Line("甲\U000E0001\U00020000乙") == "甲 \U00020000乙", "The name filter lost a letter or kept a format character.");
            Expect(window._tabs.Count == count && window.CurrentTab == original, "The original tabs were not preserved.");
        }

        private static async Task CheckPageAsync(DocTab tab, int page)
        {
            await (tab.Loading ?? throw new InvalidOperationException("The selected tab did not load.")).WaitAsync(TimeSpan.FromSeconds(10));
            await Until(() => tab.View is { IsDrawn: true } view && view.CurrentPage == page,
                $"The requested page {page + 1} did not appear.");
        }
    }
}
