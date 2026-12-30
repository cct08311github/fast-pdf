using System.Text.Json;
using Fast.Protocol;
using FastPdf.App;
using Xunit;

namespace FastPdf.Tests;

public sealed class ToolRequestTests
{
    private const int Caller = 123;
    private static readonly FileRef First = new(@"C:\work\a.pdf"), Second = new(@"C:\work\b.pdf");

    [Fact]
    public void Only_the_seven_advertised_requests_are_accepted()
    {
        using var info = JsonDocument.Parse(ToolRequests.Capabilities());
        var root = info.RootElement;
        Assert.Equal(1, root.GetProperty("version").GetInt32());
        Assert.Equal("FastPdf", root.GetProperty("program").GetString());
        Assert.Equal(typeof(ToolRequests).Assembly.GetName().Version!.ToString(3), root.GetProperty("program_version").GetString());
        IReceiver receiver = new ToolRequests();
        var actions = root.GetProperty("actions").EnumerateArray().Select(item => item.GetString()!).ToArray();
        Assert.Equal(["open", "compare", "merge", "word", "batch", "find", "show"], actions);
        Assert.All(actions, a => Assert.True(ToolRequests.Offers(a) && receiver.Offers(a)));
        RequestAction[] requests = [
            new OpenAction([new Place(First.Path, Page: 2)], Temporary: true), new CompareAction([First, Second]),
            new MergeAction([Second, First, Second]), new WordAction([First]), new BatchAction([First, Second]),
            new FindAction("測試", @"C:\work"), new ShowAction()
        ];
        foreach (var action in requests)
        {
            var request = new Request(action);
            var (text, code) = request.ToText();
            Assert.Equal(Code.Taken, code);
            var (read, id, accepted) = Request.Read(text!, receiver.Offers);
            Assert.Equal(Code.Taken, accepted);
            Assert.Equal(request.Id, id);
            Assert.Equal(action.GetType(), read!.Action.GetType());
            Assert.Equal(text, read.ToText().Text);
        }
        Assert.False(ToolRequests.Offers("OPEN"));
        Assert.False(receiver.Offers("OPEN"));
        var search = new Request(new SearchAction("a", 1)).ToText().Text!;
        Assert.Equal(Code.Action, Request.Read(search, receiver.Offers).Code);
        Assert.Equal(Code.TooLarge, Request.Read(new byte[Format.Most + 1], receiver.Offers).Code);
    }

    [Fact]
    public async Task The_callers_process_id_does_not_change_which_requests_are_queued()
    {
        var receiver = new ToolRequests();
        IReceiver pipe = receiver;
        var first = new FindAction("one");
        var second = new FindAction("two");
        Assert.Equal(Code.Taken, (await pipe.Take(new Request(first), Caller)).Code);
        Assert.Equal(Code.Taken, (await pipe.Take(new Request(second), Caller + 1)).Code);
        receiver.Stop();
        Assert.Equal(new RequestAction[] { first, second }, await ReadAll(receiver));
        Assert.Equal(Code.Busy, (await pipe.Take(new Request(first), Caller + 1)).Code);
    }

    [Fact]
    public void A_second_launch_uses_show_or_a_single_ordered_open()
    {
        Assert.IsType<ShowAction>(ToolRequests.FromFiles([]));
        var files = new[] { Second.Path, First.Path };
        var open = Assert.IsType<OpenAction>(ToolRequests.FromFiles(files));
        Assert.False(open.Temporary);
        Assert.Equal(files, open.Files.Select(place => place.Path));
    }

    [Fact]
    public async Task A_local_startup_file_is_not_also_queued_and_every_other_open_is_delivered_once()
    {
        var plain = new OpenAction([new(First.Path)]);
        foreach (var (action, local) in new[]
        {
            (plain, true), (plain, false),
            (new OpenAction([new Place(First.Path, Page: 2)]), true),
            (new OpenAction([new Place(First.Path)], Temporary: true), true),
            (new OpenAction([new Place(First.Path), new Place(Second.Path)]), true)
        })
        {
            var receiver = new ToolRequests();
            var (answer, first) = receiver.PrepareStart(action, _ => local);
            Assert.Equal(Code.Taken, answer.Code);
            receiver.Stop();
            var queued = new List<RequestAction>();
            await foreach (var pending in receiver.ReadAllAsync()) queued.Add(pending);
            if (local && ReferenceEquals(action, plain))
            {
                Assert.Equal(First.Path, first);
                Assert.Empty(queued);
            }
            else
            {
                Assert.Null(first);
                Assert.Same(action, Assert.Single(queued));
            }
        }
    }

    [Theory]
    [InlineData(Delivery.Answered, false)]
    [InlineData(Delivery.NoAnswer, false)]
    [InlineData(Delivery.NotSent, true)]
    [InlineData(Delivery.NotAllowed, true)]
    [InlineData(Delivery.NotRunning, true)]
    [InlineData(Delivery.Invalid, true)]
    public void Ordinary_launch_falls_back_only_before_sending(Delivery delivery, bool openHere) =>
        Assert.Equal(openHere, ToolRequests.MayOpenHere(delivery));

    [Fact]
    public async Task A_late_window_gets_each_accepted_request_once_and_in_order()
    {
        var receiver = new ToolRequests();
        var accepted = new List<RequestAction>();
        for (var i = 0; i < 1024; i++)
        {
            var next = new FindAction(i.ToString());
            var answer = await receiver.Take(new Request(next), Caller);
            if (answer.Code == Code.Busy) break;
            Assert.Equal(Code.Taken, answer.Code);
            accepted.Add(next);
        }
        Assert.Equal(512, accepted.Count);
        receiver.Stop();
        Assert.Equal(Code.Busy, (await receiver.Take(new Request(new ShowAction()), Caller)).Code);
        var received = new List<RequestAction>();
        await foreach (var action in receiver.ReadAllAsync()) received.Add(action);
        Assert.Equal(accepted, received);
    }

    [Theory]
    [InlineData(15)]
    [InlineData(512)]
    public async Task Many_files_opened_before_the_window_reads_are_all_taken_in_order(int count)
    {
        var receiver = new ToolRequests();
        var sent = Enumerable.Range(0, count).Select(i => new OpenAction([new($@"C:\work\{i}.pdf")])).ToList();
        foreach (var action in sent) Assert.Equal(Code.Taken, (await receiver.Take(new Request(action), Caller)).Code);
        if (count == 512) Assert.Equal(Code.Busy, (await receiver.Take(new Request(sent[0]), Caller)).Code);
        receiver.Stop();
        Assert.Equal(sent, await ReadAll(receiver));
        Assert.False(receiver.HasWaiting);
    }

    // Weighs an eighth of what may wait: the path and the allowance for one file.
    private static OpenAction Large() => new([new(new string('a', 1_000_000 - 64))]);

    [Fact]
    public async Task Waiting_requests_are_limited_by_size_and_reading_makes_room()
    {
        var receiver = new ToolRequests();
        for (var i = 0; i < 8; i++) Assert.Equal(Code.Taken, (await receiver.Take(new Request(Large()), Caller)).Code);
        Assert.Equal(Code.Busy, (await receiver.Take(new Request(Large()), Caller)).Code);
        Assert.Equal(Code.Busy, (await receiver.Take(new Request(new FindAction("a")), Caller)).Code);
        await using var reader = receiver.ReadAllAsync().GetAsyncEnumerator();
        Assert.True(await reader.MoveNextAsync());
        Assert.Equal(Code.Taken, (await receiver.Take(new Request(Large()), Caller)).Code);
        Assert.Equal(Code.Busy, (await receiver.Take(new Request(Large()), Caller)).Code);
        receiver.Stop();
        Assert.Equal(Code.Busy, (await receiver.Take(new Request(new FindAction("a")), Caller)).Code);
    }

    [Fact]
    public async Task Requests_taken_from_several_threads_keep_within_the_limits_and_none_is_lost()
    {
        foreach (var (make, limit) in new (Func<RequestAction>, int)[] { (() => new FindAction("a"), 512), (Large, 8) })
        {
            var receiver = new ToolRequests();
            var taken = 0;
            void Send() => Parallel.For(0, 2000, new ParallelOptions { MaxDegreeOfParallelism = 4 }, _ =>
            {
                if (receiver.Take(new Request(make()), Caller).Result.Code == Code.Taken) Interlocked.Increment(ref taken);
            });
            Send();
            Assert.Equal(limit, taken);
            // Count while the window reads, without keeping gigabytes of already delivered requests.
            var reading = receiver.ReadAllAsync().CountAsync();
            Send();
            receiver.Stop();
            Assert.Equal(taken, await reading);
            Assert.False(receiver.HasWaiting);
        }
    }

    private static async Task<List<RequestAction>> ReadAll(ToolRequests receiver)
    {
        var all = new List<RequestAction>();
        await foreach (var action in receiver.ReadAllAsync()) all.Add(action);
        return all;
    }

    /// <summary>Runs the launch decision against prepared answers. The last one repeats.</summary>
    private static (Handover Result, int Asked, int Tried, long Time) HandOver(Reply[] replies, int ownAt = 0)
    {
        var (asked, tried, time) = (0, 0, 0L);
        var result = ToolRequests.HandOver(() => ++tried == ownAt, () => replies[Math.Min(asked++, replies.Length - 1)],
            () => time, ms => time += ms);
        return (result, asked, tried, time);
    }

    private static readonly Reply Busy = new(Delivery.Answered, new(Code.Busy)), Taken = new(Delivery.Answered, new(Code.Taken));

    [Fact]
    public void A_busy_window_is_asked_again_for_a_limited_time()
    {
        Assert.Equal((Handover.Taken, 3, 2, 200L), HandOver([Busy, Busy, Taken]));
        // The other window has gone: this process takes the pipe instead of sending.
        Assert.Equal((Handover.Owner, 2, 2, 200L), HandOver([Busy], ownAt: 2));
        Assert.Equal((Handover.Refused, 31, 30, 3000L), HandOver([Busy]));
        var absent = new Reply(Delivery.NotRunning);
        Assert.Equal((Handover.OwnWindow, 13, 13, 1200L), HandOver([absent, Busy, absent]));
        Assert.Equal((Handover.Refused, 31, 31, 3000L), HandOver([.. Enumerable.Repeat(Busy, 29), absent]));
    }

    [Fact]
    public void A_launch_sends_again_only_after_a_busy_answer()
    {
        Assert.Equal((Handover.Owner, 1, 1, 0L), HandOver([new(Delivery.NotRunning)], ownAt: 1));
        // Another launch may be taking the pipe at this moment.
        Assert.Equal((Handover.Taken, 2, 1, 100L), HandOver([new(Delivery.NotRunning), Taken]));
        Assert.Equal((Handover.Owner, 2, 2, 100L), HandOver([new(Delivery.NotRunning)], ownAt: 2));
        Assert.Equal((Handover.NoAnswer, 2, 2, 200L), HandOver([new(Delivery.NotRunning), new(Delivery.NoAnswer)]));
        Assert.Equal((Handover.OwnWindow, 11, 11, 1000L), HandOver([new(Delivery.NotRunning)]));
        Assert.Equal((Handover.NoAnswer, 1, 1, 100L), HandOver([new(Delivery.NoAnswer)]));
        Assert.Equal((Handover.NoAnswer, 2, 2, 200L), HandOver([Busy, new(Delivery.NoAnswer)]));
        Assert.Equal((Handover.NoAnswer, 1, 1, 100L), HandOver([new(Delivery.Answered, new(Code.NoAnswer))]));
        // The other window has closed meanwhile.
        Assert.Equal((Handover.Owner, 1, 1, 100L), HandOver([new(Delivery.NoAnswer)], ownAt: 1));
        Assert.Equal((Handover.Owner, 1, 1, 0L), HandOver([new(Delivery.Invalid, new(Code.TooLarge))], ownAt: 1));
        Assert.Equal((Handover.Refused, 1, 0, 0L), HandOver([new(Delivery.Answered, new(Code.Action))]));
        foreach (var delivery in new[] { Delivery.Invalid, Delivery.NotAllowed, Delivery.NotSent })
            Assert.Equal((Handover.SecondWindow, 1, 1, 0L), HandOver([new(delivery, delivery == Delivery.Invalid ? new(Code.TooLarge) : null)]));
    }

    [Theory]
    [InlineData(@"\Device\HarddiskVolume3", true)]
    [InlineData(@"\??\C:\folder", true)]
    [InlineData(@"\??\D:", true)]
    [InlineData(@"\??\E:\through two", true)]
    [InlineData(@"\??\F:\loop", false)]
    [InlineData(@"\??\UNC\server\share", false)]
    [InlineData(@"\??\N:\mapped", false)]
    [InlineData(@"\??\Volume{0}\folder", false)]
    [InlineData(@"\??\C:folder", false)]
    [InlineData(@"\Device\LanmanRedirector\;Z:0\server\share", false)]
    [InlineData(null, false)]
    public void A_drive_made_with_subst_is_as_local_as_the_drive_it_points_to(string? target, bool local) =>
        Assert.Equal(local, RequestConnections.IsLocalDrive("X:", drive => drive switch
        {
            "X:" => target,
            "C:" or "D:" => @"\Device\HarddiskVolume1",
            "E:" => @"\??\C:\deeper",
            "F:" => @"\??\X:\back",
            "N:" => @"\Device\Mup\server\share",
            _ => null,
        }));

    [Fact]
    public void Only_four_subst_drives_are_followed()
    {
        static string Chain(string drive, char disk) => drive[0] == disk ? @"\Device\HarddiskVolume1" : $@"\??\{(char)(drive[0] + 1)}:\a";
        Assert.True(RequestConnections.IsLocalDrive("K:", drive => Chain(drive, 'O')));
        Assert.False(RequestConnections.IsLocalDrive("K:", drive => Chain(drive, 'P')));
    }

    /// <summary>C: and D: are local disks.</summary>
    private static string? LocalDisk(string name) => name.ToUpperInvariant() is "C:" or "D:" ? @"\Device\HarddiskVolume1" : null;

    private static Func<string, string?> Links(Dictionary<string, string> links) => path =>
    {
        Assert.True(LocalDisk(path[..2]) is not null, $"Asked about {path}");
        return links.GetValueOrDefault(path);
    };

    [Theory]
    [InlineData(@"C:\work\plain.pdf", @"C:\work\plain.pdf")]
    [InlineData(@"C:\work\file.pdf", @"\\server\share\a.pdf")]
    [InlineData(@"C:\work\folder\sub\a.pdf", @"\\server\share\sub\a.pdf")]
    [InlineData(@"C:\work\nt\a.pdf", @"\\server\share\a.pdf")]
    [InlineData(@"C:\work\win32\a.pdf", @"\\server\share\a.pdf")]
    [InlineData(@"C:\work\drive\a.pdf", @"N:\docs\a.pdf")]
    [InlineData(@"C:\work\up\a.pdf", @"C:\other\a.pdf")]
    [InlineData(@"C:\work\above\a.pdf", @"C:\other\a.pdf")]
    [InlineData(@"C:\work\rooted\a.pdf", @"C:\other\a.pdf")]
    [InlineData(@"C:\work\two\a.pdf", @"\\server\share\a.pdf")]
    [InlineData(@"C:\work\inside\a.pdf", @"\\server\share\deeper\a.pdf")]
    [InlineData(@"C:\work\loop\a.pdf", null)]
    [InlineData(@"C:\work\volume\a.pdf", null)]
    [InlineData(@"C:\work\relative-drive\a.pdf", null)]
    [InlineData(@"C:\work\empty\a.pdf", null)]
    [InlineData(@"C:\work\globalroot\a.pdf", null)]
    [InlineData(@"C:\work\nt-globalroot\a.pdf", null)]
    [InlineData(@"C:\work\global\a.pdf", null)]
    [InlineData(@"C:\work\other-prefix\a.pdf", null)]
    [InlineData(@"C:\work\slashes\a.pdf", null)]
    [InlineData(@"C:\work\mixed\a.pdf", null)]
    [InlineData(@"C:\work\globally\a.pdf", @"C:\work\Globally\x\a.pdf")]
    [InlineData(@"C:\work\uncle\a.pdf", @"C:\work\UNCLE\a.pdf")]
    public void Links_are_followed_to_where_they_lead(string path, string? end) =>
        Assert.Equal(end, RequestConnections.Follow(path, LocalDisk, Links(new()
        {
            [@"C:\work\file.pdf"] = @"\\server\share\a.pdf",
            [@"C:\work\folder"] = @"\\server\share",
            [@"C:\work\nt"] = @"\??\UNC\server\share",
            [@"C:\work\win32"] = @"\\?\unc\server\share\",
            [@"C:\work\drive"] = @"\??\N:\docs",
            [@"C:\work\up"] = @"..\.\other",
            [@"C:\work\above"] = @"..\..\..\other",
            [@"C:\work\rooted"] = @"\other",
            [@"C:\work\two"] = @"D:\next",
            [@"D:\next"] = @"\\server\share",
            [@"C:\work\inside"] = @"D:\a\middle\deeper",
            [@"D:\a\middle"] = @"\\server\share",
            [@"C:\work\loop"] = @"C:\work\loop",
            [@"C:\work\volume"] = @"Volume{0}\",
            [@"C:\work\relative-drive"] = "D:folder",
            [@"C:\work\empty"] = "",
            [@"C:\work\globalroot"] = @"GLOBALROOT\Device\Mup\server\share",
            [@"C:\work\nt-globalroot"] = @"\??\GLOBALROOT\Device\Mup\server\share",
            [@"C:\work\global"] = @"global\UNC\server\share",
            [@"C:\work\other-prefix"] = @"\\?\Other\x",
            [@"C:\work\slashes"] = "//server/share",
            [@"C:\work\mixed"] = @"..\a/b",
            [@"C:\work\globally"] = @"Globally\x",
            [@"C:\work\uncle"] = "UNCLE",
        })).Path);

    [Theory]
    [InlineData(@"S:\a.pdf")]
    [InlineData(@"C:\first\a.pdf")]
    public void The_folders_behind_a_drive_are_checked_first(string path)
    {
        static string? Target(string name) => name switch
        {
            "S:" => @"\??\T:\books",
            "T:" => @"\??\D:\library",
            _ => LocalDisk(name),
        };
        var links = Links(new()
        {
            [@"C:\first"] = @"S:\",
            [@"D:\library"] = @"\\server\share",
        });
        Assert.Equal((@"\\server\share\books\a.pdf", false), RequestConnections.Follow(path, Target, links));
        Assert.Equal([@"\\server"], RequestConnections.LinkedLocations([path], Target, links));
        Assert.Equal((@"D:\library\books\a.pdf", true), RequestConnections.Follow(@"S:\a.pdf", Target, Links([])));
        Assert.Equal((@"D:\library\a.pdf", true), RequestConnections.Follow(@"S:\up\a.pdf", Target, Links(new() { [@"D:\library\books\up"] = ".." })));
    }

    [Theory]
    [InlineData("work.")]
    [InlineData("work ")]
    public void A_name_that_may_be_shortened_is_not_opened(string name)
    {
        var path = $@"C:\{name}\a.pdf";
        Assert.Equal([path], RequestConnections.LinkedLocations([path], LocalDisk, _ => throw new InvalidOperationException()));
    }

    [Theory]
    [InlineData(63, @"C:\0")]
    [InlineData(64, null)]
    public void Only_so_many_links_are_followed(int count, string? end) =>
        Assert.Equal(end is null ? null : $@"C:\{count}", RequestConnections.Follow(@"C:\0", LocalDisk,
            path => int.Parse(path[3..]) is var i && i < count ? $@"C:\{i + 1}" : null).Path);

    [Fact]
    public void A_place_that_is_not_local_is_never_looked_into() =>
        Assert.Equal((@"\\server\share\a.pdf", false), RequestConnections.Follow(@"\\server\share\a.pdf", LocalDisk, Links([])));

    [Fact]
    public void A_missing_entry_is_local_and_one_that_cannot_be_read_is_unknown()
    {
        foreach (var missing in new Exception[] { new FileNotFoundException(), new DirectoryNotFoundException() })
            Assert.Equal((@"C:\gone\a.pdf", true), RequestConnections.Follow(@"C:\gone\a.pdf", LocalDisk, _ => throw missing));
        foreach (var refused in new Exception[] { new UnauthorizedAccessException(), new IOException() })
            Assert.Null(RequestConnections.Follow(@"C:\locked\a.pdf", LocalDisk, _ => throw refused).Path);
    }

    [Fact]
    public void Links_are_reported_as_their_servers_and_unknown_paths_as_their_drive()
    {
        var links = Links(new()
        {
            [@"C:\one"] = @"\\server\share",
            [@"C:\two"] = @"\\SERVER\other",
            [@"C:\lost"] = @"Volume{0}\",
        });
        var connections = new RequestConnections();
        Assert.Equal([@"C:\lost\a.pdf"], connections.ToConfirm(RequestConnections.LinkedLocations([@"C:\a.pdf", @"C:\lost\a.pdf"], LocalDisk, links)));
        Assert.Equal([@"\\server"], connections.ToConfirm(RequestConnections.LinkedLocations([@"C:\one\a.pdf", @"C:\two\b.pdf"], LocalDisk, links)));
    }

    [Fact]
    public void Real_links_to_a_server_are_found_without_going_there()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Links as Windows makes them.");
        var folder = Directory.CreateTempSubdirectory().FullName;
        try
        {
            var normal = Directory.CreateDirectory(Path.Combine(folder, "normal")).FullName;
            var plain = Path.Combine(normal, "plain.pdf");
            File.WriteAllText(plain, "");
            var link = Path.Combine(folder, "folder");
            Directory.CreateSymbolicLink(link, normal);
            File.CreateSymbolicLink(Path.Combine(normal, "a.pdf"), @"\\server.invalid\share\a.pdf");
            Assert.Equal([@"\\server.invalid"], RequestConnections.Check([Path.Combine(link, "a.pdf")]));
            Assert.Empty(RequestConnections.Check([plain]));
            // A relative target that names a device of the system: where it leads cannot be told.
            var device = Path.Combine(normal, "device.pdf");
            File.CreateSymbolicLink(device, @"PIPE\x.pdf");
            Assert.Equal([device], RequestConnections.Check([device]));
            Assert.Equal([device], RequestConnections.Check([device, plain]));
            Assert.False(RequestConnections.IsLocalFile(Path.Combine(link, "a.pdf")));
            Assert.True(RequestConnections.IsLocalFile(Path.Combine(link, "plain.pdf")));
        }
        finally { Directory.Delete(folder, recursive: true); }
    }

    [Fact]
    public async Task Show_can_wake_a_dialog_even_with_other_requests_pending()
    {
        var receiver = new ToolRequests();
        Assert.Equal(Code.Taken, (await receiver.Take(new Request(new FindAction("first")), Caller)).Code);
        for (var i = 0; i < 100; i++)
            Assert.Equal(Code.Taken, (await receiver.Take(new Request(new ShowAction()), Caller)).Code);
        receiver.Stop();
        var shows = 0;
        await foreach (var _ in receiver.ReadShowsAsync()) shows++;
        Assert.Equal(1, shows);
        var actions = new List<RequestAction>();
        await foreach (var action in receiver.ReadAllAsync()) actions.Add(action);
        Assert.Equal(new FindAction("first"), Assert.Single(actions));
    }

    [Fact]
    public void Only_an_exact_active_server_is_already_in_use()
    {
        var connections = new RequestConnections();
        connections.Add(null, @"\\active\other", active: true);
        connections.Add("G:", @"\\ACTIVE\docs", active: true);
        connections.Add("H:", @"\\asleep\docs", active: false);
        var request = new OpenAction([
            new(First.Path), new(Second.Path), new(@"G:\a.pdf"), new(@"\\Active\other\b.pdf"),
            new(@"H:\a.pdf"), new(@"\\ASLEEP\more\b.pdf"), new(@"\\active2\docs\b.pdf"), new(@"Z:\unmapped.pdf")
        ]);
        var checks = 0;
        var locations = RequestConnections.Locations(request.Files.Select(f => f.Path), path => { checks++; return path.StartsWith("C:", StringComparison.Ordinal); });
        Assert.Equal([@"\\asleep", @"\\active2", "Z:"], connections.ToConfirm(locations));
        Assert.Equal(4, checks);
    }

    [Fact]
    public void Recheck_disconnected_and_remapped_drives_at_the_time_of_use()
    {
        string[] paths = [@"X:\", @"X:\a.pdf", @"\\first\docs"];
        var before = new RequestConnections();
        before.Add("X:", @"\\first\docs", active: true);
        Assert.Empty(before.ToConfirm(RequestConnections.Locations(paths, _ => false)));
        var after = new RequestConnections();
        after.Add("X:", @"\\second\docs", active: false);
        Assert.Equal([@"\\second", @"\\first"], after.ToConfirm(RequestConnections.Locations(paths, _ => false)));
        var offline = new RequestConnections();
        Assert.Equal(["X:", @"\\first"], offline.ToConfirm(RequestConnections.Locations(paths, _ => false)));
    }

    [Fact]
    public async Task A_drive_remapped_while_a_question_is_open_needs_a_new_answer()
    {
        var reads = new Queue<string[]>([[@"\\first"], [@"\\second"]]);
        var asked = new List<string>();
        var allowed = await RequestConnections.ConfirmAsync(() => Task.FromResult(reads.Dequeue()), place =>
        {
            asked.Add(place);
            return Task.FromResult(place == @"\\first");
        });
        Assert.False(allowed);
        Assert.Equal([@"\\first", @"\\second"], asked);
    }

    [Fact]
    public async Task An_unknown_drive_is_confirmed_once_per_read_and_never_becomes_an_approved_server()
    {
        var approved = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var asked = new List<string>();
        var reads = new Queue<string[]>([["X:", @"\\one"], ["X:", @"\\ONE"], ["X:"], [@"\\two"], [@"\\two"]]);
        for (var i = 0; i < 2; i++)
            Assert.True(await RequestConnections.ConfirmAsync(() => Task.FromResult(reads.Dequeue()), place =>
            {
                asked.Add(place);
                return Task.FromResult(true);
            }, approved));
        Assert.Empty(reads);
        Assert.Equal(["X:", @"\\one", "X:", @"\\two"], asked);
        Assert.True(approved.SetEquals([@"\\one", @"\\two"]));
    }
}
