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

    /// <summary>Why the document could not be opened.</summary>
    public string? Problem { get; set; }

    public string Name => SafeText.FileName(Path);
    public bool IsModified => Document?.IsModified == true;

    public void SetDocument(PdfDocument document, PdfView view) => (Document, View) = (document, view);
}
