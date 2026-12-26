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

            // A restored tab lost focus before a connection prompt. A later request may retry it.
            var waiting = window.AddTab(first);
            waiting.NeedsConnectionCheck = true;
            await window.LoadAsync(waiting, null);
            Expect(waiting.Problem is not null && waiting.Document is null, "An inactive tab tried to connect.");
            var tab = window.OpenRequested(new OpenAction([
                new(first, Page: 2), new(last, Page: 9_007_199_254_740_991), .. Enumerable.Repeat(new Place(first, Page: 1), 9_998)
            ], Temporary: true));
            var lazy = window._tabs[^1];
            Expect(tab == waiting && window.CurrentTab == tab && window._tabs.Count == count + 2 && window._tabs[^2] == tab
                && tab.Path == first && lazy.Path == last && lazy.Loading is null && lazy.Document is null,
                "The request did not open the tabs in order or loaded a background tab.");
            await CheckPageAsync(tab, 1);
            Expect(!tab.NeedsConnectionCheck, "An approved tab still needs permission.");
            CheckPrivate();
            window.Open(last);
            await CheckPageAsync(lazy, 2);
            CheckPrivate();
            window.Open(original.Path);
            CheckPrivate();
            state.Remember(tab);
            await window.CloseTabAsync(tab);
            state.Remember(lazy);
            await window.CloseTabAsync(lazy);
            CheckPrivate();

            // A temporary visit to an existing document must not reload it, save edits or change its prior history.
            tab = window.OpenRequested(new OpenAction([new(first, Page: 2)]));
            await CheckPageAsync(tab, 1);
            var prior = tab.View!.State;
            var document = tab.Document!;
            await document.AddNoteAsync(0, (300, 250), "selftest", AppState.Palette[0].Color, "selftest");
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
