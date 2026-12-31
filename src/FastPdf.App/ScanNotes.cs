using FastPdf.Ocr;

namespace FastPdf.App;

/// <summary>What to tell about reading scans. Names turns pages counted from 0 into text.</summary>
internal static class ScanNotes
{
    public static string Describe(ReadResult result, Func<IEnumerable<int>, string> names)
    {
        var text = result.PagesRead == 0 ? (IsUnread(result) ? "沒有加入任何文字，檔案沒有改變。" : "這些頁面沒有找到可以辨識的文字，檔案沒有改變。")
            : $"辨識了 {result.PagesRead} 頁，共 {result.Characters:N0} 個字。現在可以搜尋、選取和複製，也可以轉成 Word。確認後請儲存，或另存新檔保留原檔。\n\n辨識可能有錯，尤其是相似的字，例如 0 和 O、1 和 l。重要的內容請對照原稿。";
        if (result.PagesRead > 0 && result.NothingFound.Count > 0) text += $"\n\n沒有找到文字的頁面：第 {names(result.NothingFound)} 頁。";
        if (result.Unsure.Count > 0) text += $"\n\n字跡不清楚、錯誤可能較多的頁面：第 {names(result.Unsure)} 頁。";
        if (result.LeftOut.Count > 0) text += $"\n\n沒有把握而未加入：第 {names(result.LeftOut)} 頁，共 {result.LinesLeftOut} 行。請對照原稿。";
        if (result.Unfinished.Count > 0) text += $"\n\n內容太多，第 {names(result.Unfinished)} 頁沒有讀完。";
        return text;
    }

    /// <summary>Whether there was something to read that got no text.</summary>
    public static bool IsUnread(ReadResult result) => result.LeftOut.Count > 0 || result.Unfinished.Count > 0;

    /// <summary>For a batch, when no page got text.</summary>
    public static string Nothing(ReadResult result, Func<IEnumerable<int>, string> names) =>
        IsUnread(result) ? $"沒有加入文字{Gaps(result, names)}" : "沒有找到可以辨識的文字";

    /// <summary>For a batch: what a person should look at, to follow other words.</summary>
    public static string Gaps(ReadResult result, Func<IEnumerable<int>, string> names)
    {
        var text = result.Unsure.Count > 0 ? $"，第 {names(result.Unsure)} 頁字跡不清楚" : "";
        if (result.LeftOut.Count > 0) text += $"，第 {names(result.LeftOut)} 頁有 {result.LinesLeftOut} 行沒把握未加入";
        if (result.Unfinished.Count > 0) text += $"，第 {names(result.Unfinished)} 頁沒有讀完";
        return text;
    }
}
