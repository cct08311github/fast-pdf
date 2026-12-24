namespace FastPdf.Engine.Compare;

/// <summary>A word, or a single Chinese character or sign. Start and End are the first and last character in the text of the page.</summary>
internal readonly record struct PageWord(string Text, int Start, int End);

/// <summary>Where a line begins in the list of words, and how far down the page it stands.</summary>
internal readonly record struct WordLine(int First, double Bottom);

internal sealed record PageWords(List<PageWord> Words, List<WordLine> Lines)
{
    public void Clear()
    {
        Words.Clear();
        Lines.Clear();
    }
}
