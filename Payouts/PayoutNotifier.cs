using System.Text;
using GramWalletService.Configuration;
using GramWalletService.Services;
using GramWalletService.Ton;
using Telegram.Bot;
using Telegram.Bot.Types;
using Telegram.Bot.Types.Enums;
using Telegram.Bot.Types.ReplyMarkups;

namespace GramWalletService.Payouts;

internal sealed class TelegramPayoutNotifier : IPayoutNotifier
{
    private static readonly TimeSpan QuoteBudget = TimeSpan.FromSeconds(2);

    private readonly ITelegramBotClient _bot;
    private readonly GramUsdtQuote _quotes;
    private readonly AppOptions _options;
    private readonly ILogger<TelegramPayoutNotifier> _logger;

    public TelegramPayoutNotifier(
        ITelegramBotClient bot,
        GramUsdtQuote quotes,
        AppOptions options,
        ILogger<TelegramPayoutNotifier> logger)
    {
        _bot = bot;
        _quotes = quotes;
        _options = options;
        _logger = logger;
    }

    public async Task NotifyAsync(PayoutNotice notice, CancellationToken cancellationToken)
    {
        var usdt = await QuoteAsync(notice.Amount, cancellationToken).ConfigureAwait(false);
        await SendAsync(Text(notice, usdt), FailButton(notice), cancellationToken).ConfigureAwait(false);
    }

    public async Task NotifyDepositAsync(DepositNotice notice, CancellationToken cancellationToken)
    {
        var price = notice.Credits.Count == 0
            ? null
            : await TryPriceAsync(cancellationToken).ConfigureAwait(false);
        await SendAsync(TopUp(notice, price), keyboard: null, cancellationToken).ConfigureAwait(false);
    }

    private async Task SendAsync(string text, InlineKeyboardMarkup? keyboard, CancellationToken cancellationToken)
    {
        try
        {
            await _bot.SendMessage(
                chatId: _options.TelegramAdminId,
                text: text,
                parseMode: ParseMode.Html,
                replyMarkup: keyboard,
                linkPreviewOptions: new LinkPreviewOptions { IsDisabled = true },
                cancellationToken: cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning("Couldn't send a payout notice ({Type}).", ex.GetType().Name);
        }
    }

    private async Task<string?> QuoteAsync(string? gram, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(gram))
            return null;

        var price = await TryPriceAsync(cancellationToken).ConfigureAwait(false);
        return price is null ? null : GramUsdtQuote.Format(gram, price.Value);
    }

    private async Task<decimal?> TryPriceAsync(CancellationToken cancellationToken)
    {
        if (cancellationToken.IsCancellationRequested)
            return null;

        try
        {
            using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            budget.CancelAfter(QuoteBudget);
            return await _quotes.PriceAsync(budget.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            _logger.LogWarning("USDT quote for a notice timed out.");
            return null;
        }
    }

    private static InlineKeyboardMarkup? FailButton(PayoutNotice notice)
    {
        if (notice.Kind != PayoutNoticeKind.NeedsReview || notice.PayoutId is not Guid id)
            return null;

        return new InlineKeyboardMarkup(
            InlineKeyboardButton.WithCallbackData("Mark as Failed", "gw:pf:" + id.ToString("N")));
    }

    private static string Text(PayoutNotice notice, string? usdt)
    {
        var amount = Esc(notice.Amount ?? "?");
        var destination = Esc(notice.Destination is null ? "?" : TonAddress.Shorten(notice.Destination));
        var detail = string.IsNullOrWhiteSpace(notice.Detail) ? null : Esc(notice.Detail);
        var money = Money(amount, usdt, destination);
        return notice.Kind switch
        {
            PayoutNoticeKind.Confirmed => Confirmed(money, notice.ExplorerUrl),
            PayoutNoticeKind.Failed => "❌ <b>Payout failed</b>\n\n" + money
                + (detail is null ? "" : "\n" + detail),
            PayoutNoticeKind.NeedsReview => "👀 <b>A payout needs a look</b>\n\n" + money + "\n"
                + (detail ?? "I couldn't prove it landed, so I did not send it again."),
            PayoutNoticeKind.InsufficientBalance => "⚠️ <b>Not enough GRAM</b>\n\n" + money + "\nIt stays queued until the wallet can cover it.",
            PayoutNoticeKind.Queued => Queued(money, detail),
            _ => "⚠️ TON Center has been unreachable for a few minutes. Payouts are waiting."
        };
    }

    private static string Money(string amount, string? usdt, string destination)
    {
        var text = amount + " GRAM → <code>" + destination + "</code>";
        if (string.IsNullOrWhiteSpace(usdt))
            return text;

        return text + "\n≈ <b>" + Esc(usdt) + " USDT</b>";
    }

    private static string Queued(string money, string? comment)
    {
        var text = "⏳ <b>Payout queued</b>\n\n" + money;
        if (comment is not null)
            text += "\n<i>" + comment + "</i>";

        return text;
    }

    private static string TopUp(DepositNotice notice, decimal? price)
    {
        var text = new StringBuilder()
            .AppendLine("💰 <b>Balance topped up</b>")
            .AppendLine();

        foreach (var credit in notice.Credits)
        {
            text.Append('+').Append(Esc(credit.Amount)).Append(" GRAM");
            if (!string.IsNullOrWhiteSpace(credit.From))
                text.Append(" from <code>").Append(Esc(TonAddress.Shorten(credit.From))).Append("</code>");

            text.AppendLine();
            var usdt = price is null ? null : GramUsdtQuote.Format(credit.Amount, price.Value);
            if (!string.IsNullOrWhiteSpace(usdt))
                text.Append("≈ <b>").Append(Esc(usdt)).AppendLine(" USDT</b>");
        }

        if (!string.IsNullOrWhiteSpace(notice.Balance))
        {
            text.Append("Balance is <b>").Append(Esc(notice.Balance)).AppendLine(" GRAM</b> now");
            if (!string.IsNullOrWhiteSpace(notice.BalanceUsdt))
                text.Append("≈ <b>").Append(Esc(notice.BalanceUsdt)).AppendLine(" USDT</b>");
        }

        if (!string.IsNullOrWhiteSpace(notice.ExplorerUrl))
            text.Append("<a href=\"").Append(Attr(notice.ExplorerUrl)).Append("\">Tonviewer</a>");

        return text.ToString().TrimEnd();
    }

    private static string Confirmed(string money, string? explorerUrl)
    {
        var text = "✅ <b>Payout sent</b>\n\n" + money;
        if (!string.IsNullOrWhiteSpace(explorerUrl))
            text += "\n<a href=\"" + Esc(explorerUrl).Replace("\"", "&quot;", StringComparison.Ordinal) + "\">Tonviewer</a>";

        return text;
    }

    private static string Esc(string value)
    {
        return value
            .Replace("&", "&amp;", StringComparison.Ordinal)
            .Replace("<", "&lt;", StringComparison.Ordinal)
            .Replace(">", "&gt;", StringComparison.Ordinal);
    }

    private static string Attr(string value)
    {
        return Esc(value).Replace("\"", "&quot;", StringComparison.Ordinal);
    }
}

internal sealed class LogPayoutNotifier : IPayoutNotifier
{
    private readonly ILogger<LogPayoutNotifier> _logger;

    public LogPayoutNotifier(ILogger<LogPayoutNotifier> logger)
    {
        _logger = logger;
    }

    public Task NotifyAsync(PayoutNotice notice, CancellationToken cancellationToken)
    {
        _logger.LogInformation("Payout notice {Kind} for {PayoutId}.", notice.Kind, notice.PayoutId);
        return Task.CompletedTask;
    }

    public Task NotifyDepositAsync(DepositNotice notice, CancellationToken cancellationToken)
    {
        var amount = notice.Credits.Count == 0 ? "?" : notice.Credits[0].Amount;
        _logger.LogInformation("Deposit notice for {Amount} GRAM.", amount);
        return Task.CompletedTask;
    }
}
