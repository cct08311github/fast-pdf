using FastPdf.Engine;
using Xunit;

namespace FastPdf.Tests;

public sealed class InboxTests : IDisposable
{
    private static readonly DateTime Start = new(2026, 1, 5, 8, 0, 0, DateTimeKind.Utc);
    private readonly string _root = Directory.CreateTempSubdirectory("fastpdf-inbox-").FullName;
    private string Store => Path.Combine(_root, "state", "inbox.txt");
    private string Folder => Directory.CreateDirectory(Path.Combine(_root, "收件 夾")).FullName;

    public void Dispose() => Directory.Delete(_root, true);

    private static FoundFile File(string name, int minute = 0, long size = 100) => new(name, Start.AddMinutes(minute), size);

    private Inbox Watched(params FoundFile[] first)
    {
        var inbox = new Inbox(Store);
        inbox.Watch(Folder);
        inbox.Update(first, Start.AddHours(1));
        return inbox;
    }

    [Fact]
    public void Files_from_before_are_read_and_later_ones_are_not()
    {
        var inbox = Watched(File("舊.pdf"));
        Assert.Equal(0, inbox.Unread);
        var (fresh, changed) = inbox.Update([File("舊.pdf"), File("新.pdf")], Start.AddHours(2));
        Assert.True(changed);
        Assert.Equal(["新.pdf"], fresh);
        Assert.Equal(["新.pdf", "舊.pdf"], inbox.Files.Select(f => f.Name));
        Assert.Equal([false, true], inbox.Files.Select(f => f.IsRead));
        (fresh, changed) = inbox.Update([File("舊.pdf"), File("新.pdf")], Start.AddHours(3));
        Assert.False(changed);
        Assert.Empty(fresh);
    }

    [Fact]
    public void An_empty_folder_still_makes_the_next_file_new()
    {
        var inbox = Watched();
        Assert.Equal(["a.pdf"], inbox.Update([File("a.pdf")], Start).New);
    }

    [Fact]
    public void A_file_that_grows_while_it_is_copied_arrives_once()
    {
        var inbox = Watched();
        Assert.Single(inbox.Update([File("a.pdf", 0, 10)], Start.AddHours(2)).New);
        Assert.Empty(inbox.Update([File("a.pdf", 1, 900)], Start.AddHours(3)).New);
        Assert.Equal(Start.AddHours(2), Assert.Single(inbox.Files).Arrived);
        Assert.Equal(900, inbox.Files[0].Size);
    }

    [Fact]
    public void Another_file_with_the_name_of_an_unread_one_that_went_away_is_news()
    {
        var inbox = Watched();
        inbox.Update([File("a.pdf")], Start.AddHours(2));
        inbox.Update([], Start.AddHours(3));
        Assert.Equal(["a.pdf"], inbox.Update([File("a.pdf", 9, 300)], Start.AddHours(4)).New);
        Assert.Equal(Start.AddHours(4), Assert.Single(inbox.Files).Arrived);
    }

    [Fact]
    public void A_folder_that_ends_with_a_separator_is_the_same_folder()
    {
        var inbox = new Inbox(Store);
        inbox.Watch(Folder + Path.DirectorySeparatorChar);
        Assert.Equal("a.pdf", inbox.NameOf(Path.Combine(Folder, "a.pdf")));
    }

    [Fact]
    public void Changes_of_others_make_a_file_unread_but_own_ones_do_not()
    {
        var inbox = Watched(File("a.pdf"));
        inbox.SetToDo("a.pdf", true);
        Assert.True(inbox.Seen(File("a.pdf", 5, 200), Start));
        Assert.Empty(inbox.Update([File("a.pdf", 5, 200)], Start).New);
        Assert.Equal(["a.pdf"], inbox.Update([File("a.pdf", 9, 200)], Start.AddHours(5)).New);
        Assert.True(Assert.Single(inbox.Files) is { IsRead: false, IsToDo: true });
    }

    [Fact]
    public void A_file_that_was_opened_before_the_first_look_is_read()
    {
        var inbox = new Inbox(Store);
        inbox.Watch(Folder);
        inbox.Seen(File("a.pdf"), Start);
        Assert.Empty(inbox.Update([File("a.pdf")], Start).New);
        Assert.True(Assert.Single(inbox.Files).IsRead);
    }

    [Fact]
    public void A_file_that_vanishes_for_a_moment_keeps_its_marks()
    {
        var inbox = Watched(File("a.pdf"), File("b.pdf"));
        inbox.SetToDo("a.pdf", true);
        Assert.True(inbox.Update([File("b.pdf")], Start).Changed);
        Assert.Equal(["b.pdf"], inbox.Files.Select(f => f.Name));
        Assert.Empty(inbox.Update([File("a.pdf"), File("b.pdf")], Start).New);
        Assert.True(inbox.Files.Single(f => f.Name == "a.pdf") is { IsRead: true, IsToDo: true });
    }

    [Fact]
    public void Marks_survive_a_restart_and_a_new_folder_starts_again()
    {
        var inbox = Watched(File("a.pdf"), File("b.pdf"));
        inbox.Update([File("a.pdf"), File("b.pdf"), File("c.pdf")], Start.AddDays(1));
        inbox.SetToDo("a.pdf", true);
        inbox.SetRead("b.pdf", false);
        var again = new Inbox(Store);
        Assert.Equal(Folder, again.Folder);
        Assert.Equal(inbox.Files, again.Files);
        Assert.Equal(["d.pdf"], again.Update([File("a.pdf"), File("b.pdf"), File("c.pdf"), File("d.pdf")], Start.AddDays(2)).New);
        again.ReadAll();
        Assert.Equal(0, new Inbox(Store).Unread);
        again.Watch(_root);
        Assert.Empty(again.Files);
        Assert.Empty(new Inbox(Store).Files);
    }

    [Fact]
    public void Selecting_the_same_folder_preserves_the_users_marks()
    {
        var inbox = Watched(File("a.pdf"));
        inbox.SetToDo("a.pdf", true);
        inbox.SetRead("a.pdf", false);
        foreach (var path in new[] { Folder, Folder + Path.DirectorySeparatorChar })
        {
            inbox.Watch(path);
            Assert.True(Assert.Single(inbox.Files) is { IsToDo: true, IsRead: false });
            Assert.Equal(inbox.Files, new Inbox(Store).Files);
        }
    }

    [Fact]
    public void An_interrupted_save_does_not_block_the_next_writer()
    {
        var inbox = Watched(File("a.pdf"));
        System.IO.File.WriteAllText(Store + ".new", "earlier");
        inbox.SetToDo("a.pdf", true);
        Assert.Null(inbox.SaveProblem);
        Assert.True(Assert.Single(new Inbox(Store).Files).IsToDo);
        Assert.Equal("earlier", System.IO.File.ReadAllText(Store + ".new"));
    }

    [Fact]
    public void A_stale_view_cannot_erase_new_marks()
    {
        var first = Watched(File("a.pdf"), File("b.pdf"));
        var other = new Inbox(Store);
        first.SetToDo("a.pdf", true);
        other.SetToDo("b.pdf", true);
        Assert.NotNull(other.SaveProblem);
        Assert.Equal(first.Files, new Inbox(Store).Files);
        Assert.False(System.IO.File.Exists(Store + ".new"));
        Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(Store)!, Path.GetFileName(Store) + ".*.new"));
    }

    [Fact]
    public void Marked_files_stay_in_a_limited_list_and_older_files_do_not_arrive_as_new()
    {
        var inbox = Watched(File("a.pdf"));
        inbox.SetToDo("a.pdf", true);
        var files = new[] { File("a.pdf"), File("b.pdf", 1), File("c.pdf", 2) };
        var latest = Inbox.Latest(files, inbox.Marked(), 2);
        Assert.Equal(["c.pdf"], inbox.Update(latest, Start.AddHours(2)).New);
        Assert.True(inbox.Limited);
        Assert.Contains(inbox.Files, f => f is { Name: "a.pdf", IsToDo: true });
        var again = new Inbox(Store);
        Assert.Empty(again.Update(Inbox.Latest(files[..2], again.Marked(), 2), Start.AddHours(3)).New);
        Assert.False(again.Limited);
    }

    [Fact]
    public void A_damaged_list_does_no_harm()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Store)!);
        System.IO.File.WriteAllText(Store, $"folder\t1\t{Folder}\nfile\tx\t1\t1\t0\t0\t1\ta.pdf\nfile\t99999999999999999999\t1\t1\t0\t0\t1\tb.pdf\nfile\t1\t1\t1\t0\t0\t1\t../c.pdf\nfile\t1\t1\t1\t0\t0\t1\tok.pdf\n\0\0\nfile\n");
        Assert.Equal("ok.pdf", Assert.Single(new Inbox(Store).Files).Name);
    }

    [Fact]
    public void Looks_only_at_PDFs_directly_in_the_folder_and_writes_nothing_there()
    {
        System.IO.File.WriteAllText(Path.Combine(Folder, "一.PDF"), "x");
        System.IO.File.WriteAllText(Path.Combine(Folder, "二.docx"), "x");
        Directory.CreateDirectory(Path.Combine(Folder, "sub.pdf"));
        System.IO.File.WriteAllText(Path.Combine(Folder, "sub.pdf", "三.pdf"), "x");
        var found = Assert.Single(Inbox.Look(Folder));
        Assert.Equal(("一.PDF", 1L), (found.Name, found.Size));
        var inbox = Watched([.. Inbox.Look(Folder)]);
        inbox.SetToDo("一.PDF", true);
        Assert.Equal(3, Directory.GetFileSystemEntries(Folder).Length);
        Assert.Equal("一.PDF", inbox.NameOf(Path.Combine(Folder, "一.PDF")));
        Assert.Null(inbox.NameOf(Path.Combine(Folder, "sub.pdf", "三.pdf")));
        Assert.Throws<DirectoryNotFoundException>(() => Inbox.Look(Path.Combine(_root, "none")));
    }
}
