using System.Text.Json;
using Octopus.App.Remote;
using Octopus.Remote.Protocol;
using Xunit;

namespace Octopus.App.Tests;

/// <summary>
/// How a conversation's entries are measured and cut for devices: the same bytes go out as when every step was
/// written out in full and a tool's outputs were joined before cutting, only with less work on the UI thread.
/// </summary>
public class RemoteEntryMeasureTests
{
    private const int EntryBudget = 256 * 1024;

    [Fact]
    public void A_tools_output_is_cut_exactly_as_its_joined_parts_would_be()
    {
        var random = new Random(20261201);
        var pool = new List<string?> { null, "", " ", "\n\t ", "x", "ab\U0001F600cd", "\U0001F600", "\U0001F600\U0001F600" };
        for (var round = 0; round < 4000; round++)
        {
            var parts = new string?[3];
            for (var i = 0; i < 3; i++)
            {
                parts[i] = random.Next(4) == 0 ? pool[random.Next(pool.Count)] : Text(random, random.Next(0, 40));
            }
            foreach (var max in new[] { 2, 3, 5, 16, 37 })
            {
                Assert.Equal(Reference(parts, max), HostConversations.JoinedTail(parts[0], parts[1], parts[2], max));
            }
        }
        var big = new[] { new string('o', 40_000), "  ", new string('e', 3_000) + "\U0001F600" + "end" };
        Assert.Equal(Reference(big, AcpLimits.ToolOutputChars), HostConversations.JoinedTail(big[0], big[1], big[2], AcpLimits.ToolOutputChars));

        static string? Reference(string?[] parts, int max)
        {
            var joined = string.Join("\n", parts.Where(part => !string.IsNullOrWhiteSpace(part)));
            return HostConversations.Tail(string.IsNullOrWhiteSpace(joined) ? null : joined, max);
        }
    }

    [Fact]
    public void The_same_bytes_hash_the_same_however_they_arrive_in_chunks()
    {
        var random = new Random(7);
        for (var round = 0; round < 300; round++)
        {
            var bytes = new byte[random.Next(0, 3000)];
            random.NextBytes(bytes);
            var whole = Hash(bytes, [bytes.Length]);
            var cuts = new List<int>();
            for (var left = bytes.Length; left > 0;)
            {
                var size = Math.Min(left, random.Next(1, 20));
                cuts.Add(size);
                left -= size;
            }
            Assert.Equal(whole, Hash(bytes, cuts));
            if (bytes.Length > 0)
            {
                var changed = (byte[])bytes.Clone();
                changed[random.Next(changed.Length)] ^= 0x20;
                Assert.NotEqual(whole, Hash(changed, [changed.Length]));
            }
        }

        static (int, ulong) Hash(byte[] bytes, IEnumerable<int> chunks)
        {
            var sink = new HostConversations.FingerprintSink();
            sink.Reset(hash: true);
            var at = 0;
            foreach (var size in chunks)
            {
                bytes.AsSpan(at, size).CopyTo(sink.GetSpan(size));
                sink.Advance(size);
                at += size;
            }
            return (sink.ByteLength, sink.Hash);
        }
    }

    [Fact]
    public void Entries_are_cut_the_same_and_measured_as_what_is_sent()
    {
        foreach (var entry in Entries())
        {
            var expected = Serialize(OldFit(Clone(entry)));
            var (fitted, length, hash) = HostConversations.Fit(Clone(entry));
            var actual = Serialize(fitted);
            Assert.Equal(expected, actual);
            Assert.Equal(actual.Length, length);
            var sink = new HostConversations.FingerprintSink();
            sink.Reset(hash: true);
            actual.CopyTo(sink.GetSpan(actual.Length));
            sink.Advance(actual.Length);
            Assert.Equal(sink.Hash, hash);
        }
    }

    private static IEnumerable<AcpEntryMessage> Entries()
    {
        yield return new AcpEntryMessage { Id = "small", Text = "Hello", Thought = "Thinking" };
        // Escaped text weighs more than its characters: within the budget by characters, over it by bytes.
        yield return new AcpEntryMessage { Id = "escaped", Text = new string('中', 60_000), Thought = new string('\n', 40_000) };
        yield return new AcpEntryMessage { Id = "near", Text = new string('a', EntryBudget - 200) };
        yield return new AcpEntryMessage { Id = "over", Text = new string('a', EntryBudget + 10) };
        yield return Tools("tools", count: 90, outputChars: 4_000, diffLines: 120);
        yield return Tools("many-tools", count: 400, outputChars: 4_000, diffLines: 200);
        var everything = Tools("everything", count: 150, outputChars: 4_000, diffLines: 60);
        everything.Text = new string('t', 30_000);
        everything.Thought = new string('h', 30_000);
        everything.Notes = [.. Enumerable.Range(0, 20).Select(i => new AcpWorkNoteMessage { Text = new string('n', 5_000), BeforeToolIndex = i })];
        everything.Blocks = [.. Enumerable.Range(0, 30).Select(i => new AcpBlockMessage { Id = $"b{i}", Kind = i % 2 == 0 ? AcpBlockKinds.Thought : AcpBlockKinds.Markdown, Text = new string('m', 8_000) })];
        everything.StructuredResult = new AcpStructuredResultMessage { Outcome = "done", Summary = new string('s', 20_000) };
        yield return everything;
    }

    private static AcpEntryMessage Tools(string id, int count, int outputChars, int diffLines) => new()
    {
        Id = id,
        Text = "Done.",
        Tools =
        [
            .. Enumerable.Range(0, count).Select(i => new AcpToolMessage
            {
                Id = $"t{i}",
                Title = $"Tool {i}",
                Kind = "execute",
                Status = "completed",
                Command = new string('c', 600),
                Output = new string((char)('a' + i % 26), outputChars),
                Diff = [.. Enumerable.Range(0, diffLines).Select(line => $"+line {line} of {i}")],
            }),
        ],
    };

    private static byte[] Serialize(AcpEntryMessage entry) => JsonSerializer.SerializeToUtf8Bytes(entry, RemoteJsonContext.Default.AcpEntryMessage);

    private static AcpEntryMessage Clone(AcpEntryMessage entry) => JsonSerializer.Deserialize(Serialize(entry), RemoteJsonContext.Default.AcpEntryMessage)!;

    // The cut as it was made before sizes were measured once: every step written out to measure it.
    private static AcpEntryMessage OldFit(AcpEntryMessage entry)
    {
        if (Serialize(entry).Length <= EntryBudget) return entry;
        foreach (var tool in entry.Tools ?? [])
        {
            tool.Output = HostConversations.Tail(tool.Output, 512);
            if (tool.Diff is { Count: > 40 } diff) tool.Diff = diff[..40];
        }
        if (Serialize(entry).Length <= EntryBudget) return entry;
        entry.Thought = HostConversations.Tail(entry.Thought, 2 * 1024);
        if (entry.StructuredResult is { } result) result.Summary = HostConversations.Tail(result.Summary, 4 * 1024);
        foreach (var note in entry.Notes ?? []) note.Text = HostConversations.Tail(note.Text, 1024) ?? "";
        foreach (var block in entry.Blocks ?? [])
        {
            if (block.Kind == AcpBlockKinds.Thought) block.Text = HostConversations.Tail(block.Text, 2 * 1024);
        }
        foreach (var tool in entry.Tools ?? [])
        {
            tool.Output = null;
            tool.Diff = null;
            tool.Command = HostConversations.Tail(tool.Command, 256);
        }
        if (Serialize(entry).Length <= EntryBudget) return entry;
        entry.Text = HostConversations.Tail(entry.Text, 8 * 1024);
        entry.Thought = null;
        entry.Notes = null;
        foreach (var block in entry.Blocks ?? [])
        {
            if (block.Kind == AcpBlockKinds.Markdown) block.Text = HostConversations.Tail(block.Text, 4 * 1024);
            else if (block.Kind == AcpBlockKinds.Thought) block.Text = HostConversations.Tail(block.Text, 512);
        }
        if (entry.Tools is { Count: > 100 } tools) entry.Tools = tools[^100..];
        return entry;
    }

    private static string Text(Random random, int length)
    {
        const string letters = "abc xyz\n\t中文";
        var chars = new List<char>(length + 2);
        while (chars.Count < length)
        {
            if (random.Next(8) == 0)
            {
                chars.Add('\uD83D');
                chars.Add('\uDE00');
            }
            else
            {
                chars.Add(letters[random.Next(letters.Length)]);
            }
        }
        return new string([.. chars]);
    }
}
