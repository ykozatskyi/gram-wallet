using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace GramWalletService.Services;

internal sealed class GramUsdtQuote
{
    public const string HttpClientName = "binance";
    public const string Symbol = "GRAMUSDT";

    private const string TickerPath = "api/v3/ticker/price?symbol=" + Symbol;
    private static readonly TimeSpan FreshFor = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan KeepFor = TimeSpan.FromMinutes(5);

    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNameCaseInsensitive = true
    };

    private readonly IHttpClientFactory _httpClientFactory;
    private readonly TimeProvider _time;
    private readonly ILogger<GramUsdtQuote> _logger;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly object _cache = new();
    private decimal? _price;
    private DateTimeOffset _pricedAt;
    private DateTimeOffset _failedAt;

    public GramUsdtQuote(IHttpClientFactory httpClientFactory, TimeProvider time, ILogger<GramUsdtQuote> logger)
    {
        _httpClientFactory = httpClientFactory;
        _time = time;
        _logger = logger;
    }

    public static void SelfCheck()
    {
        var parsed = Parse("{\"symbol\":\"GRAMUSDT\",\"price\":\"1.25000000\"}");
        var renamed = Parse("{\"symbol\":\"TONUSDT\",\"price\":\"9.99\"}");
        var zero = Parse("{\"symbol\":\"GRAMUSDT\",\"price\":\"0\"}");
        if (parsed != 1.25m || renamed is not null || zero is not null)
            throw new InvalidOperationException("GRAM/USDT price parser self-check failed.");

        if (Format("0", 1.25m) != "0.00"
            || Format("1", 1.25m) != "1.25"
            || Format("12.5", 1.234m) != "15.43"
            || Format("0.001", 2m) != "0.002"
            || Format("nope", 1m) is not null
            || Format("1", 0m) is not null
            || Format("-1", 2m) is not null)
        {
            throw new InvalidOperationException("GRAM/USDT formatting self-check failed.");
        }
    }

    public async Task<string?> QuoteAsync(string? gram, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(gram))
            return null;

        var price = await GetPriceAsync(cancellationToken).ConfigureAwait(false);
        return price is null ? null : Format(gram, price.Value);
    }

    public Task<decimal?> PriceAsync(CancellationToken cancellationToken)
    {
        return GetPriceAsync(cancellationToken);
    }

    internal static string? Format(string gramText, decimal pricePerGram)
    {
        if (pricePerGram <= 0)
            return null;

        if (!decimal.TryParse(gramText, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var gram)
            || gram < 0)
        {
            return null;
        }

        var usdt = gram * pricePerGram;
        if (usdt >= 0.01m)
            return decimal.Round(usdt, 2, MidpointRounding.AwayFromZero).ToString("0.00", CultureInfo.InvariantCulture);

        if (usdt == 0)
            return "0.00";

        return decimal.Round(usdt, 6, MidpointRounding.AwayFromZero).ToString("0.######", CultureInfo.InvariantCulture);
    }

    private async Task<decimal?> GetPriceAsync(CancellationToken cancellationToken)
    {
        var now = _time.GetUtcNow();
        if (TryFresh(now, out var fresh))
            return fresh;

        if (CoolingDown(now))
            return Stale(now);

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            now = _time.GetUtcNow();
            if (TryFresh(now, out fresh))
                return fresh;

            if (CoolingDown(now))
                return Stale(now);

            try
            {
                var price = await FetchAsync(cancellationToken).ConfigureAwait(false);
                if (price is null)
                {
                    MarkFailed(now);
                    return Stale(now);
                }

                Store(price.Value, now);
                return price;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException)
            {
                _logger.LogWarning("GRAM/USDT price could not be read ({Type}).", ex.GetType().Name);
                MarkFailed(_time.GetUtcNow());
                return Stale(_time.GetUtcNow());
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<decimal?> FetchAsync(CancellationToken cancellationToken)
    {
        var client = _httpClientFactory.CreateClient(HttpClientName);
        using var response = await client.GetAsync(TickerPath, cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            _logger.LogWarning("Binance price request returned {StatusCode}.", (int)response.StatusCode);
            return null;
        }

        var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        var price = Parse(body);
        if (price is null)
            _logger.LogWarning("Binance price response was unreadable.");

        return price;
    }

    private bool TryFresh(DateTimeOffset now, out decimal price)
    {
        lock (_cache)
        {
            if (_price is decimal cached && now - _pricedAt <= FreshFor)
            {
                price = cached;
                return true;
            }
        }

        price = 0;
        return false;
    }

    private bool CoolingDown(DateTimeOffset now)
    {
        lock (_cache)
            return _failedAt != default && now - _failedAt < FreshFor;
    }

    private decimal? Stale(DateTimeOffset now)
    {
        lock (_cache)
        {
            if (_price is decimal cached && now - _pricedAt <= KeepFor)
                return cached;
        }

        return null;
    }

    private void Store(decimal price, DateTimeOffset at)
    {
        lock (_cache)
        {
            _price = price;
            _pricedAt = at;
            _failedAt = default;
        }
    }

    private void MarkFailed(DateTimeOffset at)
    {
        lock (_cache)
            _failedAt = at;
    }

    private static decimal? Parse(string json)
    {
        try
        {
            var ticker = JsonSerializer.Deserialize<PriceTicker>(json, Json);
            if (ticker is null || !string.Equals(ticker.Symbol, Symbol, StringComparison.Ordinal))
                return null;

            if (!decimal.TryParse(ticker.Price, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var price))
                return null;

            if (price <= 0 || price > 1_000_000m)
                return null;

            return price;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private sealed record PriceTicker(
        [property: JsonPropertyName("symbol")] string? Symbol,
        [property: JsonPropertyName("price")] string? Price);
}
