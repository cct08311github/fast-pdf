using System.Text.Json;
using Fast.Protocol;
using FastPdf.App;
using Xunit;

namespace FastPdf.Tests;

public sealed class ToolRequestTests
{
    private static readonly FileRef First = new(@"C:\work\a.pdf"), Second = new(@"C:\work\b.pdf");

    [Fact]
    public void Only_the_seven_advertised_requests_are_accepted()
    {
        using var info = JsonDocument.Parse(ToolRequests.Capabilities());
        var root = info.RootElement;
        Assert.Equal(1, root.GetProperty("version").GetInt32());
        Assert.Equal("FastPdf", root.GetProperty("program").GetString());
        Assert.Equal(typeof(ToolRequests).Assembly.GetName().Version!.ToString(3), root.GetProperty("program_version").GetString());
        var receiver = new ToolRequests();
        var actions = root.GetProperty("actions").EnumerateArray().Select(item => item.GetString()!).ToArray();
        Assert.Equal(["open", "compare", "merge", "word", "batch", "find", "show"], actions);
        Assert.All(actions, a => Assert.True(receiver.Offers(a)));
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
        Assert.False(receiver.Offers("OPEN"));
        var search = new Request(new SearchAction("a", 1)).ToText().Text!;
        Assert.Equal(Code.Action, Request.Read(search, receiver.Offers).Code);
        Assert.Equal(Code.TooLarge, Request.Read(new byte[Format.Most + 1], receiver.Offers).Code);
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
        for (var i = 0; i < 128; i++)
        {
            var next = new FindAction(i.ToString());
            var answer = await receiver.Take(next);
            if (answer.Code == Code.Busy) break;
            Assert.Equal(Code.Taken, answer.Code);
            accepted.Add(next);
        }
        Assert.InRange(accepted.Count, 1, 127);
        receiver.Stop();
        Assert.Equal(Code.Busy, (await receiver.Take(new ShowAction())).Code);
        var received = new List<RequestAction>();
        await foreach (var action in receiver.ReadAllAsync()) received.Add(action);
        Assert.Equal(accepted, received);
    }

    [Fact]
    public async Task Show_can_wake_a_dialog_even_with_other_requests_pending()
    {
        var receiver = new ToolRequests();
        Assert.Equal(Code.Taken, (await receiver.Take(new FindAction("first"))).Code);
        for (var i = 0; i < 100; i++)
            Assert.Equal(Code.Taken, (await receiver.Take(new ShowAction())).Code);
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
