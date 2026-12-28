using SpekkieTwitchBot.Systems.Twitch.Infrastructure.Chat;

namespace SpekkieTwitchBot.Tests;

public class ChatMessageSplitterTests
{
    [Fact]
    public void Split_ShortMessage_ReturnsItUnchanged()
    {
        IReadOnlyList<string> chunks = ChatMessageSplitter.Split("hi chat!");

        Assert.Equal(["hi chat!"], chunks);
    }

    [Fact]
    public void Split_MessageExactlyAtLimit_IsNotSplit()
    {
        string message = new string('a', ChatMessageSplitter.MaxLength);

        IReadOnlyList<string> chunks = ChatMessageSplitter.Split(message);

        Assert.Equal([message], chunks);
    }

    [Fact]
    public void Split_LongMessage_KeepsEveryChunkUnderTheLimit()
    {
        // The !commands reply that Twitch was dropping: 530 characters of comma-separated commands.
        string message = "The following commands are available on this channel: " +
                         string.Join(", ", Enumerable.Range(0, 60).Select(i => $"!command{i}"));
        Assert.True(message.Length > ChatMessageSplitter.MaxLength);

        IReadOnlyList<string> chunks = ChatMessageSplitter.Split(message);

        Assert.True(chunks.Count > 1);
        Assert.All(chunks, c => Assert.True(c.Length <= ChatMessageSplitter.MaxLength, $"chunk was {c.Length} chars"));
    }

    [Fact]
    public void Split_LongMessage_LosesNoWords()
    {
        string message = string.Join(" ", Enumerable.Range(0, 200).Select(i => $"word{i}"));

        IReadOnlyList<string> chunks = ChatMessageSplitter.Split(message);

        Assert.Equal(message, string.Join(" ", chunks));
    }

    [Fact]
    public void Split_BreaksOnWordBoundaries_NotMidWord()
    {
        string message = string.Join(" ", Enumerable.Range(0, 200).Select(i => $"word{i}"));

        IReadOnlyList<string> chunks = ChatMessageSplitter.Split(message);

        Assert.All(chunks, c => Assert.DoesNotContain("  ", c));
        Assert.All(chunks, c => Assert.Equal(c.Trim(), c));
    }

    [Fact]
    public void Split_UnbrokenRunLongerThanLimit_IsHardSplit()
    {
        string message = new string('x', ChatMessageSplitter.MaxLength + 50);

        IReadOnlyList<string> chunks = ChatMessageSplitter.Split(message);

        Assert.Equal(2, chunks.Count);
        Assert.Equal(ChatMessageSplitter.MaxLength, chunks[0].Length);
        Assert.Equal(50, chunks[1].Length);
    }

    [Fact]
    public void Split_HardSplit_NeverCutsAnEmojiInHalf()
    {
        // One 'x' first puts a surrogate pair across the hard-split boundary.
        string message = "x" + string.Concat(Enumerable.Repeat("😀", ChatMessageSplitter.MaxLength));

        IReadOnlyList<string> chunks = ChatMessageSplitter.Split(message);

        Assert.Equal(message, string.Concat(chunks));
        Assert.All(chunks, c => Assert.False(char.IsHighSurrogate(c[^1]), "chunk ends on half an emoji"));
        Assert.All(chunks, c => Assert.True(c.Length <= ChatMessageSplitter.MaxLength));
    }

    [Fact]
    public void Split_EmptyMessage_ReturnsSingleEmptyChunk()
    {
        IReadOnlyList<string> chunks = ChatMessageSplitter.Split("");

        Assert.Equal([""], chunks);
    }
}
