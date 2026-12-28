using SpekkieTwitchBot.General.FileHandling;
using SpekkieTwitchBot.Systems.Chat;
using SpekkieTwitchBot.Systems.Overlay;
using SpekkieTwitchBot.Systems.Twitch.Abstractions.Models;
using SpekkieTwitchBot.Systems.Twitch.Application.Features;
using SpekkieTwitchBot.Systems.Twitch.Application.Features.Marathon;
using SpekkieTwitchBot.Systems.Twitch.Models.Events;
using SpekkieTwitchBot.Systems.YouTube.Grpc;

namespace SpekkieTwitchBot.Systems.YouTube;

/// <summary>Hands YouTube chat items to the same features Twitch uses.</summary>
public sealed class YouTubeEventRouter(
    ChatCommandFeature commands,
    ChatOverlayService overlay,
    FollowSubFeature subs,
    MarathonTimerFeature marathon,
    SupportTotalsFeature supportTotals,
    EuroConverter euros,
    YouTubeChatSender sender,
    WatchTimeTracker watchTime,
    Logger log)
{
    /// <summary>Returns immediately; slow commands must not hold up reading the chat.</summary>
    public void Dispatch(LiveChatMessage m, CancellationToken ct)
    {
        if (m.Snippet == null || m.AuthorDetails == null) return;

        if (YouTubeMessageMapper.ToChatMessage(m) is { } chat)
        {
            if (m.AuthorDetails.IsChatOwner && sender.IsOwnEcho(chat.Text)) return;
            watchTime.Seen(chat.UserId, YouTubeMessageMapper.PublishedAt(m));
            overlay.Append(chat);
        }

        if (YouTubeMessageMapper.ToCommand(m) is { } command)
            Run(() => commands.OnCommandAsync(command, ct));

        if (YouTubeMessageMapper.ToSub(m) is { } sub)
        {
            Run(() => subs.HandleSubAsync(sub, ct));
            Run(() => marathon.HandleSubAsync(sub, ct));
        }

        if (YouTubeMessageMapper.ToDonation(m) is { } donation)
            Run(() => HandleDonationAsync(donation, ct));
    }

    private async Task HandleDonationAsync(DonationHappened e, CancellationToken ct)
    {
        decimal? amount = await euros.ToEurosAsync(e.Amount, e.Currency, ct);
        if (amount == null)
        {
            log.LogError($"[YouTube] Super Chat of {e.Amount} {e.Currency} by {e.UserName} NOT counted: no exchange rate.");
            return;
        }

        log.LogInfo($"[YouTube] Super Chat: {e.Amount} {e.Currency} (EUR {amount}) from {e.UserName}");
        await Task.WhenAll(
            supportTotals.HandleDonationAsync(amount.Value, ct),
            marathon.HandleDonationAsync(e.UserName, amount.Value, ct, ChatPlatform.YouTube));
    }

    private void Run(Func<Task> handler) => _ = Task.Run(async () =>
    {
        try { await handler().ConfigureAwait(false); }
        catch (OperationCanceledException) { }
        catch (Exception ex) { log.LogError($"[YouTube] Handler error: {ex.Message}"); }
    });
}
