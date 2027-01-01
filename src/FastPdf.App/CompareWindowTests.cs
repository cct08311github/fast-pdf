using Avalonia.Controls;
using Avalonia.VisualTree;
using FastPdf.Engine.Compare;
using static FastPdf.App.SelfTest;

namespace FastPdf.App;

internal static class CompareWindowTests
{
    public static void CheckPageLocations()
    {
        foreach (var added in new[] { true, false })
        {
            var change = new Difference(added ? DifferenceKind.Added : DifferenceKind.Removed, "", "", [], []) { IsTextPage = true };
            var unknown = Label(change);
            Expect(unknown.Contains(added ? "新版多 1 頁" : "新版少 1 頁") && unknown.Contains("文字相同")
                && unknown.Contains(added ? "無法確定新增" : "無法確定刪除") && !unknown.Contains('第'),
                "The comparison guessed a location or did not explain the missing page number.");

            DifferencePlace[] places = [new(1, [])];
            var known = Label(added ? change with { New = places } : change with { Old = places });
            Expect(known.Contains(added ? "新版第 2 頁" : "舊版第 2 頁") && !known.Contains("無法確定"),
                "The comparison did not show a known page on the right side.");
        }

        static string Label(Difference change) => string.Join(' ', CompareWindow.RowOf(change)
            .GetVisualDescendants().OfType<TextBlock>().Select(text => text.Text));
    }
}
