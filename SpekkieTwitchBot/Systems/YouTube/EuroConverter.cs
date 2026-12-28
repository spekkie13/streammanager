using Newtonsoft.Json.Linq;
using SpekkieTwitchBot.General.FileHandling;

namespace SpekkieTwitchBot.Systems.YouTube;

/// <summary>Super Chats arrive in the viewer's own currency; the totals are kept in euros. Uses daily ECB rates.</summary>
public sealed class EuroConverter(HttpClient http, Logger log)
{
    private const string RatesUrl = "https://api.frankfurter.dev/v1/latest?base=EUR";
    private static readonly TimeSpan MaxAge = TimeSpan.FromHours(12);

    private readonly SemaphoreSlim _gate = new(1, 1);
    private Dictionary<string, decimal> _rates = new(StringComparer.OrdinalIgnoreCase);
    private DateTimeOffset _fetchedAt = DateTimeOffset.MinValue;

    /// <summary>The amount in euros, or null when no rate is known for the currency.</summary>
    public async Task<decimal?> ToEurosAsync(decimal amount, string currency, CancellationToken ct = default)
    {
        if (currency.Equals("EUR", StringComparison.OrdinalIgnoreCase)) return amount;

        await _gate.WaitAsync(ct);
        try
        {
            if (DateTimeOffset.UtcNow - _fetchedAt > MaxAge)
            {
                try
                {
                    JObject json = JObject.Parse(await http.GetStringAsync(RatesUrl, ct));
                    _rates = new Dictionary<string, decimal>(
                        json["rates"]!.ToObject<Dictionary<string, decimal>>()!, StringComparer.OrdinalIgnoreCase);
                    _fetchedAt = DateTimeOffset.UtcNow;
                }
                catch (Exception ex) when (!ct.IsCancellationRequested)
                {
                    // Slightly old rates beat dropping the donation, so keep whatever we had.
                    log.LogError($"[YouTube] Failed to fetch exchange rates: {ex.Message}");
                }
            }

            return _rates.TryGetValue(currency, out decimal rate) && rate > 0
                ? Math.Round(amount / rate, 2)
                : null;
        }
        finally
        {
            _gate.Release();
        }
    }
}
