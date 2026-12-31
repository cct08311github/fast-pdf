using System.Diagnostics;
using FastPdf.Engine;

namespace FastPdf.App;

/// <summary>One tab. The document is only opened when the tab is shown for the first time.</summary>
internal sealed class DocTab(string path)
{
    /// <summary>The document's file, or the one to open.</summary>
    public string Path { get; set; } = path;
    public TabHeader Header { get; } = new(path);
    public PdfDocument? Document { get; private set; }
    public PdfView? View { get; private set; }
    public SidePanel? Panel { get; set; }

    /// <summary>Where to start when the document opens.</summary>
    public ViewState Start { get; init; }
    public Stopwatch Clock { get; } = new();
    public bool IsLoading { get; set; }
    internal Task? Loading { get; set; }

    /// <summary>Do not record visits to this tab, even when it is selected again.</summary>
    internal bool Temporary { get; set; }

    /// <summary>A restored file may be on a server that is no longer connected.</summary>
    internal bool NeedsConnectionCheck { get; set; }

    /// <summary>Only a tab from the last session, still unclaimed, may be removed by the startup check.</summary>
    internal bool Restored { get; set; }

    // Requests count from one. Do not narrow the number until the document tells us its last page.
    private long? _requestedPage;
    private static int PageIndex(long number, int count) => (int)Math.Clamp(number, 1L, count) - 1;

    public ViewState StartFor(int count) =>
        _requestedPage is { } number ? Start with { Position = PageIndex(number, count) } : Start;

    public void RequestPage(long number)
    {
        // An earlier search may have queued a jump for the same tab while it was still loading.
        WhenOpen = null;
        if (View is not { } view || Document is not { } document)
        {
            _requestedPage = number;
            return;
        }
        var page = PageIndex(number, document.PageCount);
        // A document loaded in the background may still have its first layout ahead of it.
        if (view.Bounds is { Width: > 0, Height: > 0 }) view.GoToPage(page);
        else view.ScrollToPosition(page);
    }

    /// <summary>Why the document could not be opened.</summary>
    public string? Problem { get; set; }

    /// <summary>A save that has not ended yet. It includes what the user is asked when it fails.</summary>
    public Task<bool>? Saving { get; set; }
    public bool IsSaving => Saving is { IsCompleted: false };

    /// <summary>What the user marked to be taken out, and how many marks there were before each step.</summary>
    public List<RedactionArea> Marks { get; } = [];
    public Stack<int> MarkSteps { get; } = [];

    /// <summary>There are marks that no new file was made with yet.</summary>
    public bool HasUnusedMarks { get; set; }

    /// <summary>What the searches for things to mark could not look at. The summary of a clean copy says so.</summary>
    public IReadOnlyList<SearchGap> PersonalGaps { get; set; } = [];
    public HashSet<SearchGap> TextGaps { get; } = [];

    /// <summary>Searches that are still adding marks.</summary>
    public int Searching { get; set; }

    /// <summary>What to do once the document is open.</summary>
    public Action? WhenOpen { get; set; }

    public string Name => SafeText.FileName(Path);
    public bool IsModified => Document?.IsModified == true;

    public void SetDocument(PdfDocument document, PdfView view) => (Document, View) = (document, view);
}
