namespace FastPdf.Engine;

public enum FieldKind { Text, CheckBox, Radio, Choice, List }

/// <summary>A field of a form. Index is its place among the page's annotations.</summary>
public sealed record FormField(int Page, int Index, FieldKind Kind, PageRect Bounds, string Name, string Value, bool Checked,
    IReadOnlyList<string> Options, IReadOnlyList<int> Selected, bool ReadOnly, bool Multiline, bool Password, bool CanType, bool ManySelected)
{
    /// <summary>What tells two states of a field apart.</summary>
    internal string State => $"{Name}|{Value}|{Checked}|{string.Join(',', Selected)}";

    /// <summary>Like <see cref="State"/>, but blind to how the lines of a text with several of them end.</summary>
    internal string RestoredState => Multiline ? (this with { Value = Value.Replace("\r\n", "\n").Replace('\r', '\n') }).State : State;
}

public sealed partial class PdfDocument
{
    private const int CheckBoxField = 2, RadioField = 3, ChoiceField = 4, ListField = 5, TextField = 6;
    private const int FlagReadOnly = 1, FlagMultiline = 1 << 12, FlagPassword = 1 << 13, FlagEdit = 1 << 18, FlagManySelected = 1 << 21;
    private const int MaxOptions = 2000, MaxOptionsPerPage = 50_000;

    public Task<IReadOnlyList<FormField>> GetFieldsAsync(int pageIndex, CancellationToken ct = default) =>
        PdfWorker.Shared.RunAsync<IReadOnlyList<FormField>>(PdfPriority.Neighbor, () => _form == 0 ? [] : WithPage(pageIndex, page => ReadFields(page, pageIndex)), ct);

    private List<FormField> ReadFields(nint page, int pageIndex)
    {
        var fields = new List<FormField>();
        var characters = MaxCharsPerPage;
        ForEachField(page, pageIndex, field =>
        {
            characters -= field.Name.Length + field.Value.Length + field.Options.Sum(o => o.Length);
            if (characters < 0) throw new InvalidOperationException("這一頁的表單文字太多，無法完整讀取。");
            fields.Add(field);
        });
        return fields;
    }

    /// <summary>Hands over one field at a time, so that a page with more text than may be kept can still be looked at.</summary>
    private void ForEachField(nint page, int pageIndex, Action<FormField> use)
    {
        if (_form == 0) return;
        // Many fields can share one long list, so a small file could fill the memory.
        var room = MaxOptionsPerPage;
        var count = Math.Min(Native.FPDFPage_GetAnnotCount(page), MaxAnnotationsPerPage);
        for (var i = 0; i < count; i++)
        {
            var index = i;
            WithAnnot(page, i, annot =>
            {
                if (Native.FPDFAnnot_GetSubtype(annot) != Native.AnnotWidget) return;
                if ((Native.FPDFAnnot_GetFlags(annot) & (Native.AnnotFlagHidden | Native.AnnotFlagNoView)) != 0) return;
                if (Native.FPDFAnnot_GetRect(annot, out var rect) == 0 || !IsUsable(rect)) return;
                if (ReadField(annot, pageIndex, index, ToDisplay(page, pageIndex, rect), room) is not { } field) return;
                room -= field.Options.Count;
                use(field);
            });
        }
    }

    /// <summary>
    /// The length of the form text of each page that shows the field. With <paramref name="newLength"/>, as it would be
    /// with a value of that length in the field.
    /// </summary>
    private Dictionary<int, long> FormTextLengths(nint page, FormField field, int? newLength = null)
    {
        long Length(nint p, int pageIndex)
        {
            long sum = 0;
            ForEachField(p, pageIndex, f => sum += f.Name.Length + f.Options.Sum(o => o.Length)
                + (f.Name == field.Name && newLength is { } length ? length : f.Value.Length));
            return sum;
        }
        var lengths = new Dictionary<int, long> { [field.Page] = Length(page, field.Page) };
        if (IsRepeated(page, field))
        {
            _repeated ??= FindRepeated(page, field.Page);
            foreach (var other in _repeated.GetValueOrDefault(field.Name) ?? [])
                if (other != field.Page) lengths[other] = WithPage(other, p => Length(p, other));
        }
        return lengths;
    }

    /// <summary>A page over the limit cannot be read again. One that already is may still get shorter.</summary>
    private static bool GrowsTooLong(Dictionary<int, long> before, Dictionary<int, long> after) =>
        after.Any(page => page.Value > MaxCharsPerPage && page.Value > before[page.Key]);

    private const string TooMuchForChange = "相關頁面的表單文字太多，無法套用這項變更。";

    private unsafe FormField? ReadField(nint annot, int pageIndex, int index, PageRect bounds, int room)
    {
        FieldKind kind;
        switch (Native.FPDFAnnot_GetFormFieldType(_form, annot))
        {
            case CheckBoxField: kind = FieldKind.CheckBox; break;
            case RadioField: kind = FieldKind.Radio; break;
            case ChoiceField: kind = FieldKind.Choice; break;
            case ListField: kind = FieldKind.List; break;
            case TextField: kind = FieldKind.Text; break;
            // Buttons and signature fields.
            default: return null;
        }
        var form = _form;
        var flags = Native.FPDFAnnot_GetFormFieldFlags(form, annot);
        var options = new List<string>();
        var selected = new List<int>();
        if (kind is FieldKind.Choice or FieldKind.List)
        {
            var count = Math.Min(Native.FPDFAnnot_GetOptionCount(form, annot), Math.Min(MaxOptions, room));
            for (var i = 0; i < count; i++)
            {
                var option = i;
                options.Add(ReadUtf16((buffer, bytes) => Native.FPDFAnnot_GetOptionLabel(form, annot, option, buffer, bytes), 1000));
                if (Native.FPDFAnnot_IsOptionSelected(form, annot, i) != 0) selected.Add(i);
            }
        }
        var value = ReadUtf16((buffer, bytes) => Native.FPDFAnnot_GetFormFieldValue(form, annot, buffer, bytes), MaxContents);
        return new FormField(pageIndex, index, kind, bounds,
            ReadUtf16((buffer, bytes) => Native.FPDFAnnot_GetFormFieldName(form, annot, buffer, bytes), 1000),
            value,
            kind is FieldKind.CheckBox or FieldKind.Radio && Native.FPDFAnnot_IsChecked(form, annot) != 0,
            // The end of a very long text is not read, so changing it would lose that.
            options, selected, (flags & FlagReadOnly) != 0 || value.Length >= MaxContents, kind == FieldKind.Text && (flags & FlagMultiline) != 0,
            kind == FieldKind.Text && (flags & FlagPassword) != 0, kind == FieldKind.Choice && (flags & FlagEdit) != 0,
            kind == FieldKind.List && (flags & FlagManySelected) != 0);
    }

    /// <summary>Types into a text field, or into a list that accepts other values.</summary>
    public Task SetFieldTextAsync(FormField field, string text)
    {
        if (field.Kind != FieldKind.Text && !field.CanType) throw new ArgumentException("Not a text field.", nameof(field));
        text = field.Multiline ? text.ReplaceLineEndings("\r") : text.ReplaceLineEndings(" ");
        if (text.Length >= MaxContents || text.Contains('\0'))
            throw new InvalidOperationException($"表單欄位須少於 {MaxContents} 個字元，且不能含有空字元。");
        return TypeAsync(field, text);
    }

    private async Task TypeAsync(FormField field, string text)
    {
        CheckFill(field);
        // Undo types the old value again. Where that cannot give it back, undo has to go back to the file as it was.
        if (!await CanTypeBackAsync(field).ConfigureAwait(false))
            await FillInNewVersionAsync(field, page => Type(page, field, text)).ConfigureAwait(false);
        // Only a text field surely keeps what is typed; a drop-down list may store another value for it.
        else await FillAsync(field, page => Type(page, field, text), field.Kind == FieldKind.Text ? text.Length : null).ConfigureAwait(false);
    }

    /// <summary>Values of text fields that are known to survive being typed again.</summary>
    private readonly HashSet<(int Page, int Index, string Name, string Value)> _typeable = [];

    /// <summary>
    /// Whether the value that a field has now can be typed into it again. Length limits can come from a parent field and
    /// other things can change what is typed, so it is tried out on a copy of the document.
    /// </summary>
    private async Task<bool> CanTypeBackAsync(FormField field)
    {
        var known = await PdfWorker.Shared.RunAsync(PdfPriority.Visible, () => WithPage<bool?>(field.Page, page =>
        {
            FormField? now = null;
            WithAnnot(page, field.Index, annot => now = ReadField(annot, field.Page, field.Index, field.Bounds, field.Options.Count));
            if (now is not { Kind: FieldKind.Text }) return null;
            if (now.Value.Length == 0 || _typeable.Contains((now.Page, now.Index, now.Name, now.Value))) return true;
            if (_source.Length <= MemoryCopyLimit || IsRepeated(page, now)) return null;
            var original = TryOriginalText(now);
            if (original == true) _typeable.Add((now.Page, now.Index, now.Name, now.Value));
            return original;
        })).ConfigureAwait(false);
        if (known is { } canTypeBack) return canTypeBack;

        var copy = (await CopyAsync(PdfPriority.Visible, () => { }, () => true, () => { }, evenIncomplete: true).ConfigureAwait(false))!;
        try
        {
            var tried = await PdfWorker.Shared.RunAsync(PdfPriority.Visible, () => copy.TryTypingAgain(field)).ConfigureAwait(false);
            if (tried is { Back: true, Field: { Kind: FieldKind.Text } text })
                await PdfWorker.Shared.RunAsync(PdfPriority.Visible, () => { _typeable.Add((text.Page, text.Index, text.Name, text.Value)); }).ConfigureAwait(false);
            return tried.Back;
        }
        finally
        {
            await copy.CloseAsync().ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Before the first edit a second PDFium document can read the same open file, avoiding a full write to disk.
    /// Call on the PDFium worker for a text field that appears only once. Null means to try a copy of the current version.
    /// </summary>
    internal bool? TryOriginalText(FormField field)
    {
        if (_source is not ChunkedFileSource { HoldsFileOpen: true, LastError: null } file
            || _changes != 0 || _edits.Count != 0 || IsModified || _versions.Count != 1 || _version != _versions[0]
            || _failedReads != 0 || !_saving.Wait(0)) return null;
        try
        {
            if (FilePath != file.FilePath || _stamp != new FileStamp(file.Length, file.LastWriteUtc)) return null;
            var trial = new PdfDocument(file, FilePath, _password);
            try
            {
                trial.OpenAndReadProperties();
                trial.ThrowIfIncomplete();
                if (trial.PageCount != PageCount || !trial.CanFillForm) return null;
                var tried = trial.TryTypingAgain(field);
                trial.ThrowIfIncomplete();
                if (tried.Field is not { Kind: FieldKind.Text } old || old.Name != field.Name || old.Value != field.Value
                    || old.Bounds != field.Bounds || old.Multiline != field.Multiline || old.Password != field.Password
                    || old.ReadOnly != field.ReadOnly) return null;
                return tried.Back;
            }
            finally
            {
                // Close only the independent PDFium handles. The original still owns the shared byte source.
                trial.Free();
                if (trial.IsIncomplete) _failedReads++;
            }
        }
        finally { _saving.Release(); }
    }

    private (FormField? Field, bool Back) TryTypingAgain(FormField field) => WithPage(field.Page, page =>
    {
        var before = ReadFields(page, field.Page);
        if (before.FirstOrDefault(f => f.Index == field.Index) is not { } now) return ((FormField?)null, false);
        // Something else first, so that typing the old value has to do all of the work.
        WithSamePages(page, field.Page, [now], () => Type(page, now, now.Value.Length == 0 ? "x" : ""));
        try { Restore(page, field.Page, before); }
        catch (InvalidOperationException) { return (now, false); }
        return (now, true);
    });

    /// <summary>Chooses options of a list by their numbers.</summary>
    public Task SetFieldOptionsAsync(FormField field, IReadOnlyList<int> options)
    {
        if (field.Kind is not (FieldKind.Choice or FieldKind.List)) throw new ArgumentException("Not a list.", nameof(field));
        return ChooseAsync(field, options);
    }

    private async Task ChooseAsync(FormField field, IReadOnlyList<int> options)
    {
        CheckFill(field);
        // Once something is chosen in a drop-down list, nothing can clear it again. A value that is none of the options
        // may be lost by choosing, too.
        if (field is { Kind: FieldKind.Choice, Selected.Count: 0 } && options.Count > 0 || !await CanChooseBackAsync(field, options).ConfigureAwait(false))
            await FillInNewVersionAsync(field, page => Choose(page, field, options)).ConfigureAwait(false);
        else await FillAsync(field, page => Choose(page, field, options)).ConfigureAwait(false);
    }

    /// <summary>Whether undo can give a list its present state back. Where in doubt, it is tried out on a copy.</summary>
    private async Task<bool> CanChooseBackAsync(FormField field, IReadOnlyList<int> options)
    {
        var known = await PdfWorker.Shared.RunAsync(PdfPriority.Visible, () => WithPage(field.Page, page =>
        {
            FormField? now = null;
            WithAnnot(page, field.Index, annot => now = ReadField(annot, field.Page, field.Index, field.Bounds, field.Options.Count));
            // Choosing again cannot recreate several selections in a single-choice list.
            if (now is { ManySelected: false, Selected.Count: > 1 }) return false;
            // Nothing chosen and no value, or the value is the chosen option.
            if (now is not null && (now.Selected.Count == 0 ? now.Value.Length == 0 : now.Options[now.Selected[0]] == now.Value)) return true;
            return (bool?)null;
        })).ConfigureAwait(false);
        if (known is { } canChooseBack) return canChooseBack;

        var copy = (await CopyAsync(PdfPriority.Visible, () => { }, () => true, () => { }, evenIncomplete: true).ConfigureAwait(false))!;
        try
        {
            return await PdfWorker.Shared.RunAsync(PdfPriority.Visible, () => copy.WithPage(field.Page, page =>
            {
                var before = copy.ReadFields(page, field.Page);
                if (before.FirstOrDefault(f => f.Index == field.Index) is not { } now) return false;
                copy.WithSamePages(page, field.Page, [now], () => copy.Choose(page, now, options));
                try { copy.Restore(page, field.Page, before); }
                catch (InvalidOperationException) { return false; }
                return true;
            })).ConfigureAwait(false);
        }
        finally
        {
            await copy.CloseAsync().ConfigureAwait(false);
        }
    }

    /// <summary>Clicks a check box or a round button.</summary>
    public Task ToggleFieldAsync(FormField field)
    {
        if (field.Kind is not (FieldKind.CheckBox or FieldKind.Radio)) throw new ArgumentException("Not a check box.", nameof(field));
        if (field.Kind == FieldKind.CheckBox) return FillAsync(field, page => Click(page, field.Index));
        return ChooseRadioAsync(field);
    }

    private async Task ChooseRadioAsync(FormField field)
    {
        if ((await GetFieldsAsync(field.Page).ConfigureAwait(false)).Any(f => f.Kind == FieldKind.Radio && f.Name == field.Name && f.Checked))
        {
            await FillAsync(field, page => Click(page, field.Index)).ConfigureAwait(false);
            return;
        }
        // Once a round button is chosen, nothing can clear the group again.
        await FillInNewVersionAsync(field, page => Click(page, field.Index)).ConfigureAwait(false);
    }

    /// <summary>For what cannot be taken back in the form itself: undo goes back to the file as it was.</summary>
    private Task FillInNewVersionAsync(FormField field, Action<nint> work)
    {
        CheckFill(field);
        return RewriteAsync(field.Page, true, (input, output) => Task.Run(() => File.Move(input, output)), _ =>
        {
            WithPage(field.Page, page =>
            {
                var lengths = FormTextLengths(page, field);
                WithSamePages(page, field.Page, [field], () => work(page));
                // Failing here brings the old version back.
                if (GrowsTooLong(lengths, FormTextLengths(page, field))) throw new InvalidOperationException(TooMuchForChange);
                return true;
            });
            _filledPages.Add(field.Page);
        }, CancellationToken.None);
    }

    private void CheckFill(FormField field)
    {
        if (!CanFillForm) throw new InvalidOperationException("這份 PDF 不允許填寫表單。");
        if (field.ReadOnly) throw new InvalidOperationException("這個欄位是唯讀的。");
    }

    /// <summary>
    /// Fields with the same name share their value, also on other pages, and a round button changes its neighbours. So a
    /// step back restores the state of every field on the page that differs.
    /// </summary>
    private Task FillAsync(FormField field, Action<nint> work, int? newLength = null)
    {
        CheckFill(field);
        return PdfWorker.Shared.RunAsync(PdfPriority.Visible, () => WithPage(field.Page, page =>
        {
            var before = ReadFields(page, field.Page);
            var lengths = FormTextLengths(page, field);
            // Refused before anything changes, when the new length is known.
            if (newLength is not null && GrowsTooLong(lengths, FormTextLengths(page, field, newLength)))
                throw new InvalidOperationException("這一頁的表單文字太多，請縮短輸入內容。");
            List<FormField> after;
            try
            {
                WithSamePages(page, field.Page, [field], () => work(page));
                // What a choice or a button stores is only known after the change.
                if (GrowsTooLong(lengths, FormTextLengths(page, field))) throw new InvalidOperationException(TooMuchForChange);
                after = ReadFields(page, field.Page);
                if (field.Kind is FieldKind.CheckBox or FieldKind.Radio && before.Any(f => f.Index == field.Index
                    && after.Any(next => next.Index == f.Index && next.State == f.State))
                    && !before.Select(f => f.State).SequenceEqual(after.Select(f => f.State)))
                    throw new InvalidOperationException("未能變更選取的表單欄位。");
            }
            catch
            {
                try { Restore(page, field.Page, before); }
                catch { RememberFailedChange(field.Page, form: true); }
                throw;
            }
            if (before.Select(f => f.State).SequenceEqual(after.Select(f => f.State))) return false;
            // What the editor itself has stored can be typed again.
            if (field.Kind == FieldKind.Text && after.FirstOrDefault(f => f.Index == field.Index) is { } typed)
                _typeable.Add((typed.Page, typed.Index, typed.Name, typed.Value));
            Record(new Edit(field.Page, p => RestoreOrKeep(p, field.Page, after, before), p => RestoreOrKeep(p, field.Page, before, after), AllPages: true));
            _filledPages.Add(field.Page);
            return true;
        }));
    }

    private readonly HashSet<int> _filledPages = [];

    /// <summary>The pages of each field that shows more than once, by its name. Read when it is first needed.</summary>
    private Dictionary<string, HashSet<int>>? _repeated;

    /// <summary>PDFium only draws a changed field anew on pages that are open, so this opens every page that shows it.</summary>
    private void WithSamePages(nint page, int pageIndex, IEnumerable<FormField> fields, Action work)
    {
        var names = fields.Where(f => IsRepeated(page, f)).Select(f => f.Name).ToHashSet();
        var open = new List<nint>();
        try
        {
            if (names.Count > 0)
            {
                _repeated ??= FindRepeated(page, pageIndex);
                foreach (var other in names.SelectMany(n => _repeated.GetValueOrDefault(n) ?? []).Distinct().Where(p => p != pageIndex))
                {
                    var loaded = Native.FPDF_LoadPage(_doc, other);
                    if (loaded == 0) continue;
                    Native.FORM_OnAfterLoadPage(loaded, _form);
                    open.Add(loaded);
                }
            }
            work();
            Native.FORM_ForceToKillFocus(_form);
        }
        finally
        {
            foreach (var other in open)
            {
                Native.FORM_OnBeforeClosePage(other, _form);
                Native.FPDF_ClosePage(other);
            }
        }
    }

    private bool IsRepeated(nint page, FormField field)
    {
        var count = 0;
        WithAnnot(page, field.Index, annot => count = Native.FPDFAnnot_GetFormControlCount(_form, annot));
        return count > 1;
    }

    /// <summary>
    /// Telling the form about a page that is already open, a second time, breaks the first one: its fields are no longer
    /// drawn anew. So the open page is used as it is, and the others are read without the form knowing.
    /// </summary>
    private Dictionary<string, HashSet<int>> FindRepeated(nint openPage, int openIndex)
    {
        var found = new Dictionary<string, HashSet<int>>();
        for (var i = 0; i < PageCount; i++)
        {
            var page = i == openIndex ? openPage : Native.FPDF_LoadPage(_doc, i);
            if (page == 0) continue;
            try
            {
                var index = i;
                ForEachField(page, i, field =>
                {
                    if (IsRepeated(page, field)) (found.TryGetValue(field.Name, out var pages) ? pages : found[field.Name] = []).Add(index);
                });
            }
            finally
            {
                if (page != openPage) Native.FPDF_ClosePage(page);
            }
        }
        return found;
    }

    /// <summary>A step that cannot be completed must not leave a third value behind.</summary>
    private void RestoreOrKeep(nint page, int pageIndex, List<FormField> wanted, List<FormField> current)
    {
        try { Restore(page, pageIndex, wanted); }
        catch
        {
            Restore(page, pageIndex, current);
            throw;
        }
    }

    private void Restore(nint page, int pageIndex, List<FormField> wanted)
    {
        // One field at a time: this must also work when the whole page is too long to be read.
        string? Now(FormField field)
        {
            string? state = null;
            WithAnnot(page, field.Index, annot => state = ReadField(annot, pageIndex, field.Index, field.Bounds, field.Options.Count)?.RestoredState);
            return state;
        }
        foreach (var field in wanted)
            if (Now(field) is { } state && state != field.RestoredState)
                WithSamePages(page, pageIndex, [field], () => Restore(page, field));
        if (wanted.Any(f => Now(f) != f.RestoredState)) throw new InvalidOperationException("未能完整還原表單，請核對欄位內容。");
    }

    private void Restore(nint page, FormField field)
    {
        switch (field.Kind)
        {
            case FieldKind.CheckBox or FieldKind.Radio:
                // Clicking the chosen round button again may do nothing; choosing another one also clears it.
                if (field.Kind == FieldKind.CheckBox || field.Checked) Click(page, field.Index);
                break;
            case FieldKind.Text: Type(page, field, field.Value.ReplaceLineEndings("\r")); break;
            default:
                if (field.Selected.Count == 0 && field.CanType) Type(page, field, field.Value);
                else Choose(page, field, field.Selected);
                break;
        }
    }

    private void Type(nint page, FormField field, string text)
    {
        Focus(page, field.Index);
        // A cursor key puts an editable drop-down in text mode. Otherwise the selected option wins on blur.
        const int leftArrow = 0x25;
        if (field.CanType) Native.FORM_OnKeyDown(_form, page, leftArrow, 0);
        Native.FORM_SelectAllText(_form, page);
        Native.FORM_ReplaceSelection(_form, page, text);
    }

    private void Choose(nint page, FormField field, IReadOnlyList<int> options)
    {
        Focus(page, field.Index);
        if (field.Kind == FieldKind.List)
            for (var i = 0; i < field.Options.Count; i++) Native.FORM_SetIndexSelected(_form, page, i, options.Contains(i) ? 1 : 0);
        else if (options.Count > 0) Native.FORM_SetIndexSelected(_form, page, options[0], 1);
    }

    private void Focus(nint page, int index) => WithAnnot(page, index, annot =>
    {
        if (Native.FORM_SetFocusedAnnot(_form, annot) == 0) throw new InvalidOperationException("無法填寫這個欄位。");
    });

    private void Click(nint page, int index) => WithAnnot(page, index, annot =>
    {
        if (Native.FPDFAnnot_GetRect(annot, out var r) == 0) return;
        double x = (r.Left + r.Right) / 2, y = (r.Bottom + r.Top) / 2;
        Native.FORM_OnLButtonDown(_form, page, 0, x, y);
        Native.FORM_OnLButtonUp(_form, page, 0, x, y);
    });

    private List<string> DescribeFields(int pageIndex) => WithPage(pageIndex, page => ReadFields(page, pageIndex).Select(f => f.State).ToList());
}
