namespace SpekkieTwitchBot.Systems.Twitch.Infrastructure.Chat;

/// <summary>
/// Twitch silently drops any PRIVMSG whose text exceeds 500 characters: no NOTICE, no error,
/// the message simply never reaches the room. Splitting long replies keeps them visible instead
/// of making the bot look like it stopped responding.
/// </summary>
public static class ChatMessageSplitter
{
    /// <summary>Twitch's hard limit is 500; the margin covers tag overhead and multi-byte text.</summary>
    public const int MaxLength = 480;

    public static IReadOnlyList<string> Split(string message, int maxLength = MaxLength)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxLength);

        if (string.IsNullOrEmpty(message) || message.Length <= maxLength)
            return [message];

        List<string> chunks = [];
        ReadOnlySpan<char> rest = message.AsSpan();

        while (rest.Length > maxLength)
        {
            // Look one past the limit so a space sitting exactly on it still counts as a break.
            int cut = rest[..(maxLength + 1)].LastIndexOf(' ');
            if (cut <= 0)
            {
                cut = maxLength; // a single unbroken run (a long URL): split it hard
                // Don't cut an emoji's surrogate pair in half, or both halves render as U+FFFD.
                if (cut > 1 && char.IsHighSurrogate(rest[cut - 1])) cut--;
            }

            chunks.Add(rest[..cut].TrimEnd().ToString());
            rest = rest[cut..].TrimStart();
        }

        if (!rest.IsEmpty)
            chunks.Add(rest.ToString());

        return chunks;
    }
}
