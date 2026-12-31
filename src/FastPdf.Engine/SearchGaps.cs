namespace FastPdf.Engine;

/// <summary>Why a search could not look at all of a page.</summary>
public enum SearchGapReason { NoText, Unreadable, TooMany, Unplaced, TooLong, FieldsOrNotes, Pictures, Interrupted, ListFull, NotReached }

/// <summary>A page that was not searched completely. Pages count from 0.</summary>
public sealed record SearchGap(int Page, SearchGapReason Reason);

public static class SearchGaps
{
    private const int MostRanges = 12;

    /// <summary>One line for each reason, with the pages.</summary>
    public static IReadOnlyList<string> Describe(IEnumerable<SearchGap> gaps) =>
        [.. gaps.GroupBy(g => g.Reason).OrderBy(g => g.Key).Select(g => Line(g.Key, [.. g.Select(x => x.Page + 1).Distinct().Order()]))];

    private static string Line(SearchGapReason reason, int[] pages)
    {
        var ranges = PageRanges.Join(pages);
        var list = string.Join("、", ranges.Take(MostRanges)) + (ranges.Count > MostRanges ? $"…（共 {pages.Length} 頁）" : "");
        return $"第 {list} 頁" + reason switch
        {
            SearchGapReason.NoText => "沒有可以檢查的文字（例如掃描頁），請自己看過並框選。",
            SearchGapReason.Unreadable => "讀取失敗，沒有檢查。",
            SearchGapReason.TooMany => "符合的項目太多，只查到一部分。",
            SearchGapReason.Unplaced => "有符合的文字無法完整定位，可能沒有列出或只標到一部分，請自己看過。",
            SearchGapReason.TooLong => "文字太多，後面的部分沒有檢查。",
            SearchGapReason.FieldsOrNotes => "有表單欄位或文字註記，裡面的字沒有檢查，請自己看過。",
            SearchGapReason.Pictures => "有圖片，圖片裡的字沒有檢查，請自己看過。",
            SearchGapReason.Interrupted => "尋找中斷，尚未完成檢查。",
            SearchGapReason.ListFull => "沒有檢查，因為找到的項目太多。",
            _ => "還沒有檢查。",
        };
    }

    /// <summary>All that a search for more to remove could not look at. Empty when it looked everywhere.</summary>
    /// <param name="skipped">How many marked lines were not looked for.</param>
    /// <param name="tooShort">How many say too little to be looked for.</param>
    public static IReadOnlyList<string> Unfinished(IEnumerable<SearchGap> gaps, int skipped, int tooShort = 0) =>
        [.. skipped > 0 ? [$"標示的文字很多或很長，其中 {skipped} 行沒有檢查是否也出現在其他地方。"] : Array.Empty<string>(),
         .. tooShort > 0 ? [$"標示的文字有 {tooShort} 行太短，沒有檢查是否也出現在其他地方。"] : Array.Empty<string>(),
         .. Describe(gaps)];

    /// <summary>What a list of possible personal data says about itself.</summary>
    public static string Status(int found, int ticked, bool complete) => (found, complete) switch
    {
        (0, true) => "沒有找到疑似個資，仍請自己再看一次。",
        (0, false) => "還沒查完：目前沒有找到疑似個資，但有地方沒有檢查到。",
        (_, true) => $"找到 {found} 項，已勾選 {ticked} 項",
        _ => $"還沒查完。找到 {found} 項，已勾選 {ticked} 項",
    };
}
