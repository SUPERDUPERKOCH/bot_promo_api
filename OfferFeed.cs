using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;

namespace Ofertas;

public sealed class OfferFeed(HttpClient http, IConfiguration config, Store store, PublicationService publications)
{
    public const string Source = "mercadolivre-feed";
    public const int MaxAgeSeconds = 1800;
    private const int MaxItems = 200;
    private const int MaxScheduled = 20;
    public bool Enabled => config.GetValue<bool>("OfferFeed:Enabled");

    public async Task Run(CancellationToken ct)
    {
        var address = config["OfferFeed:Url"];
        if (!Rules.SafeUrl(address, _ => true) || new Uri(address!).Fragment.Length != 0)
            throw new DomainError("Configure a URL HTTPS do feed autorizado de ofertas.");

        var interval = Math.Clamp(config.GetValue("OfferFeed:PollMinutes", 10), 1, 30) * 60L;
        var now = Rules.Now();
        var settings = await store.Settings.AsNoTracking().SingleAsync(ct);
        if (settings.Mode != "semi" || settings.LastSearchAt > now - interval) return;
        var claimed = await store.Write(async () =>
        {
            var current = await store.GetSettings(ct);
            if (current.Mode != "semi" || current.LastSearchAt > now - interval) return false;
            current.LastSearchAt = now;
            return true;
        }, ct);
        store.ChangeTracker.Clear();
        if (!claimed) return;

        try
        {
            var incoming = await Read(ct);
            var categories = (await store.Categories.AsNoTracking().Where(x => x.Active).ToListAsync(ct))
                .Select(x => (Category: x, Terms: Rules.Terms(x.Keywords))).ToArray();
            var found = 0;
            var queued = 0;
            foreach (var candidate in incoming.GroupBy(x => x.Id).Select(group => group.MaxBy(x => x.ObservedAt)!)
                         .OrderByDescending(x => Rules.Discount(x) ?? 0))
            {
                var category = categories.SelectMany(x => x.Terms
                        .Where(term => Rules.Contains(candidate.Title, term))
                        .Select(term => (Category: x.Category, Length: term.Length)))
                    .OrderByDescending(x => x.Length).ThenBy(x => x.Category.Id).Select(x => x.Category).FirstOrDefault();
                if (category is not null) found++;
                if (category is null && !await store.Offers.AnyAsync(x => x.Id == candidate.Id && x.Source == Source, ct))
                    continue;
                queued += await Process(candidate, category, MaxScheduled - queued, ct);
                store.ChangeTracker.Clear();
            }

            await Log("Captação de ofertas", $"{found} correspondências por palavra-chave; {queued} agendamentos no Telegram.", ct);
        }
        catch (DomainError error)
        {
            await Log("Falha de captação", error.Message, ct);
            throw;
        }
    }

    private async Task<Offer[]> Read(CancellationToken ct)
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, config["OfferFeed:Url"]);
            if (config["OfferFeed:BearerToken"]?.Trim() is { Length: > 0 } token)
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            using var response = await http.SendAsync(request, ct);
            if (!response.IsSuccessStatusCode)
                throw new DomainError($"O feed autorizado respondeu HTTP {(int)response.StatusCode}.", 502);

            var rows = await response.Content.ReadFromJsonAsync<FeedItem?[]>(cancellationToken: ct);
            if (rows is null || rows.Length > MaxItems)
                throw new DomainError($"O feed precisa fornecer uma lista de até {MaxItems} ofertas.", 502);

            var now = Rules.Now();
            return rows.OfType<FeedItem>().Select(x => Normalize(x, now)).OfType<Offer>().ToArray();
        }
        catch (Exception error) when (error is HttpRequestException or JsonException or FormatException ||
                                       error is OperationCanceledException && !ct.IsCancellationRequested)
        {
            throw new DomainError("Falha ao consultar o feed autorizado de ofertas.", 502);
        }
    }

    private static Offer? Normalize(FeedItem item, long now)
    {
        var seen = item.ObservedAt.ToUnixTimeSeconds();
        if (item.Id is null or { Length: > 22 } || string.IsNullOrWhiteSpace(item.Title) || item.Title.Length > 200 ||
            item.Currency != "BRL" || item.Price is < 0.01m or > 1_000_000m ||
            !Rules.SafeUrl(item.Url, Rules.MarketplaceHost) || seen < now - MaxAgeSeconds || seen > now + 60)
            return null;
        string id;
        try { id = Rules.ItemId(item.Id); }
        catch (DomainError) { return null; }

        return new Offer
        {
            Id = id, Title = item.Title.Trim(), Url = item.Url!, Price = decimal.Round(item.Price, 2),
            Previous = item.PreviousPrice > item.Price && item.PreviousPrice <= 1_000_000m ? decimal.Round(item.PreviousPrice.Value, 2) : null,
            Source = Source, Available = item.Available, ObservedAt = Math.Min(seen, now),
            AffiliateUrl = Rules.AffiliateUrl(item.AffiliateUrl) ? item.AffiliateUrl : null
        };
    }

    private Task<int> Process(Offer item, Category? category, int remaining, CancellationToken ct) => store.Write(async () =>
    {
        var settings = await store.GetSettings(ct);
        if (settings.Mode != "semi") return 0;
        var current = await store.Offers.FindAsync([item.Id], ct);
        if (current is not null && (current.Source != Source || current.Blocked || current.State == "rejected" ||
                                    current.ObservedAt > item.ObservedAt))
            return 0;
        if (current is null && (category is null || !item.Available || Rules.Discount(item) is not > 0)) return 0;

        var categoryId = category?.Id ?? current!.CategoryId;
        var currentCategory = await store.GetCategory(categoryId, ct);
        if (!currentCategory.Active) return 0;
        var offer = await store.Observe(item, categoryId, false, ct);
        if (offer.AffiliateUrl != item.AffiliateUrl)
        {
            offer.AffiliateUrl = item.AffiliateUrl;
            offer.Revision++;
        }

        var (_, reasons) = Rules.Score(offer, currentCategory, settings, await store.PreviousPrices(offer, ct));
        var eligible = category is not null && offer.AffiliateUrl is not null &&
            Rules.Discount(offer) is > 0 && reasons.Length == 0;
        offer.State = eligible ? "approved" : "pending";

        var obsolete = await store.Publications.Where(x => x.OfferId == offer.Id && x.State == "scheduled" &&
            (!eligible || x.OfferRevision != offer.Revision)).ToListAsync(ct);
        foreach (var publication in obsolete)
        {
            publication.State = "cancelled";
            publication.Note = "A oferta mudou ou deixou de atender às regras do feed.";
        }
        if (obsolete.Count > 0) await store.SaveChangesAsync(ct);
        if (!eligible || remaining <= 0) return 0;

        var destinations = await store.Destinations.AsNoTracking()
            .Where(x => x.Active && x.Authorized && (x.CategoryId == null || x.CategoryId == offer.CategoryId))
            .OrderBy(x => x.Id).ToListAsync(ct);
        var queued = 0;
        foreach (var destination in destinations.Where(x => Telegram.ChatId(x.Url) is not null))
        {
            try
            {
                await publications.ScheduleInTransaction(offer, destination, settings, null, ct);
                if (++queued == remaining) break;
            }
            catch (DomainError error) when (error.Status == 409) { }
        }
        return queued;
    }, ct);

    private Task<int> Log(string action, string detail, CancellationToken ct) => store.Write(() =>
    {
        store.Log(action, detail);
        return Task.FromResult(0);
    }, ct);

    private sealed record FeedItem(string? Id, string? Title, string? Url, string? AffiliateUrl, string? Currency,
        decimal Price, decimal? PreviousPrice, bool Available, DateTimeOffset ObservedAt);
}
