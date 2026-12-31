using System.Globalization;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;

namespace Ofertas;

public sealed partial class OfferSearch(HttpClient http, IConfiguration config, Store store, IMarketplaceProvider marketplace)
{
    public const string Source = "mercadolivre-search";
    public bool Enabled => config.GetValue<bool>("OfferSearch:Enabled");

    public async Task Run(CancellationToken ct)
    {
        var showcase = config.GetValue<bool>("OfferSearch:ShowcaseOnly");
        var verify = marketplace.Configured;
        if (showcase && !verify)
        {
            await ReportMissingMarketplaceToken(ct);
            return;
        }
        var key = config["OfferSearch:ApiKey"]?.Trim();
        if (showcase && !Rules.SafeUrl(config["OfferSearch:ShowcaseUrl"], _ => true))
            throw new DomainError("Configure a URL HTTPS do feed autorizado da vitrine.", 503);
        if (!showcase && string.IsNullOrEmpty(key))
            throw new DomainError("Configure a chave gratuita do Firecrawl para a captação por busca.", 503);
        var categories = await store.Categories.AsNoTracking().Where(x => x.Active)
            .OrderBy(x => x.Id).ToArrayAsync(ct);
        if (categories.Length == 0) return;
        var now = Rules.Now();
        var interval = Math.Clamp(config.GetValue("OfferSearch:PollMinutes", 360), 60, 1440) * 60L;
        var snapshot = await store.Settings.AsNoTracking().SingleAsync(ct);
        if (snapshot.Mode != "semi" || snapshot.LastSearchAt > now - interval) return;
        var previous = await store.Write(async () =>
        {
            var settings = await store.GetSettings(ct);
            if (settings.Mode != "semi" || settings.LastSearchAt > now - interval) return (long?)null;
            var last = settings.LastSearchAt;
            settings.LastSearchAt = now;
            return last;
        }, ct);
        store.ChangeTracker.Clear();
        if (previous is null) return;

        var slots = categories.SelectMany(category => Rules.Terms(category.Keywords)
            .Select(term => (Category: category, Term: term))).ToArray();
        if (slots.Length == 0) return;
        var termIndex = previous == 0 ? 0 : (int)(now / interval % slots.Length);
        var selected = slots[termIndex];
        try
        {
            var hits = showcase ? [] : await Search(key!, selected.Term, verify, ct);
            var candidates = showcase ? await Showcase(ct) : verify
                ? hits.Select(hit => ListingId(hit, allowCatalog: false)).OfType<string>().Select(id => new ShowcaseItem(id, null)).ToArray()
                : [];
            var terms = Rules.Terms(selected.Category.Keywords);
            var matches = new Dictionary<string, (Offer Offer, int CategoryId)>();
            var sellerTrust = new Dictionary<string, bool>();
            if (!verify)
            {
                foreach (var offer in hits.Select(IndexedCandidate).OfType<Offer>())
                    if (terms.Any(term => Rules.Contains(offer.Title, term)))
                        matches.TryAdd(offer.Id, (offer, selected.Category.Id));
            }
            foreach (var candidate in candidates.Distinct())
            {
                var id = Rules.ItemId(candidate.Id);
                if (matches.ContainsKey(id)) continue;
                if (await store.Offers.AnyAsync(x => x.Id == id && x.Source != Source, ct)) continue;
                try
                {
                    var offer = await marketplace.Lookup(id, ct, verifyVariants: true, variationId: candidate.VariationId);
                    if (!offer.Available) continue;
                    if (!showcase)
                    {
                        if (terms.Any(term => Rules.Contains(offer.Title, term))) matches.Add(id, (offer, selected.Category.Id));
                        continue;
                    }
                    var category = slots.Where(slot => Rules.Contains(offer.Title, slot.Term))
                        .OrderByDescending(slot => slot.Term.Length).Select(slot => slot.Category).FirstOrDefault();
                    if (category is null || Rules.Discount(offer) is not > 0 || offer.SellerId is null) continue;
                    if (!sellerTrust.TryGetValue(offer.SellerId, out var trusted))
                    {
                        trusted = await marketplace.TrustedSeller(offer.SellerId, ct);
                        sellerTrust.Add(offer.SellerId, trusted);
                    }
                    if (trusted) matches.Add(id, (offer, category.Id));
                }
                catch (DomainError error) when (error.Status is 404 or 409) { }
            }
            await store.Write(async () =>
            {
                if ((await store.GetSettings(ct)).Mode != "semi") return 0;
                var added = 0;
                foreach (var (item, categoryId) in matches.Values)
                {
                    if (!(await store.GetCategory(categoryId, ct)).Active) continue;
                    var existing = await store.Offers.FindAsync([item.Id], ct);
                    if (existing is not null && (existing.Source != Source || existing.State != "pending" || existing.Blocked))
                        continue;
                    await store.Observe(item, categoryId, false, ct);
                    added++;
                }
                var origin = showcase ? "Vitrine de ofertas" : selected.Category.Name;
                var result = verify ? "verificados" : "com preço indexado e estoque a conferir";
                store.Log("Busca de candidatos", $"{origin} · {matches.Count} {result}; {added} pendentes gravados.");
                return added;
            }, ct);
        }
        catch (Exception error) when (error is DomainError or HttpRequestException or JsonException ||
                                       error is OperationCanceledException && !ct.IsCancellationRequested)
        {
            await store.Write(() =>
            {
                store.Log("Falha na busca de candidatos", error is DomainError
                    ? error.Message : "O índice de busca não retornou uma resposta utilizável.");
                return Task.FromResult(0);
            }, ct);
        }
    }

    private async Task ReportMissingMarketplaceToken(CancellationToken ct)
    {
        const string action = "Busca de candidatos bloqueada";
        const string detail = "Configure o Access Token do Mercado Livre para verificar preço e estoque.";
        var last = store.Audits.AsNoTracking()
            .Where(x => x.Action == action || x.Action == "Busca de candidatos" || x.Action == "Falha na busca de candidatos")
            .OrderByDescending(x => x.Id);
        if ((await last.Select(x => x.Action).FirstOrDefaultAsync(ct)) == action) return;
        await store.Write(async () =>
        {
            if ((await last.Select(x => x.Action).FirstOrDefaultAsync(ct)) != action)
                store.Log(action, detail);
            return 0;
        }, ct);
    }

    private async Task<ShowcaseItem[]> Showcase(CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, config["OfferSearch:ShowcaseUrl"]);
        if (config["OfferSearch:ShowcaseBearerToken"]?.Trim() is { Length: > 0 } token)
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        using var response = await http.SendAsync(request, ct);
        if (!response.IsSuccessStatusCode)
            throw new DomainError($"O feed autorizado da vitrine respondeu HTTP {(int)response.StatusCode}.");
        var rows = await response.Content.ReadFromJsonAsync<ShowcaseItem?[]>(cancellationToken: ct);
        if (rows is null || rows.Length > 50)
            throw new DomainError("O feed da vitrine deve retornar um array de até 50 ofertas.");
        return rows.OfType<ShowcaseItem>().Where(x => x.Id is { } id && ShowcaseId().IsMatch(id) &&
            (x.VariationId is null or > 0)).ToArray();
    }

    private async Task<SearchHit[]> Search(string key, string term, bool verify, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "https://api.firecrawl.dev/v2/search");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
        request.Content = JsonContent.Create(new
        {
            query = verify
                ? $"(site:produto.mercadolivre.com.br OR site:www.mercadolivre.com.br) {term} oferta preço"
                : $"site:www.mercadolivre.com.br inurl:/p/ {term} oferta preço",
            location = "Brazil",
            limit = 10,
            sources = new[] { "web" },
            highlights = false
        });
        using var response = await http.SendAsync(request, ct);
        if (!response.IsSuccessStatusCode) throw new DomainError($"O índice de busca respondeu HTTP {(int)response.StatusCode}.");
        var result = await response.Content.ReadFromJsonAsync<SearchResponse>(cancellationToken: ct);
        if (result is not { Success: true }) throw new DomainError("O índice de busca não retornou resultados válidos.");
        return (result.Data?.Web ?? []).OfType<SearchHit>().ToArray();
    }

    private static string? ListingId(SearchHit hit, bool allowCatalog)
    {
        if (!Rules.SafeUrl(hit.Url, Rules.MarketplaceHost) || string.IsNullOrWhiteSpace(hit.Title)) return null;
        var url = new Uri(hit.Url!);
        if (Unavailable().IsMatch(hit.Title) || Unavailable().IsMatch(hit.Description ?? "")) return null;
        var parameters = QueryHelpers.ParseQuery(url.Query);
        var match = url.IdnHost == "produto.mercadolivre.com.br"
            ? ListingPath().Match(url.AbsolutePath)
            : ListingFilter().Match(parameters.GetValueOrDefault("pdp_filters").ToString());
        if (!match.Success && allowCatalog) match = CatalogPath().Match(url.AbsolutePath);
        return match.Success ? Rules.ItemId(match.Groups[1].Value) : null;
    }

    private static Offer? IndexedCandidate(SearchHit hit)
    {
        var id = ListingId(hit, allowCatalog: true);
        if (id is null) return null;
        var description = hit.Description ?? "";
        var prices = Price().Matches(description)
            .Where(match => !UnitOrInstallment().IsMatch(description[..match.Index]))
            .Select(match => match.Groups[1].Value).Distinct().ToArray();
        if (prices.Length != 1 || !decimal.TryParse(prices[0], NumberStyles.Number,
                CultureInfo.GetCultureInfo("pt-BR"), out var price) || price is < 0.01m or > 1_000_000m)
            return null;

        var url = new Uri(hit.Url!);
        var parameters = QueryHelpers.ParseQuery(url.Query);
        var selection = new Dictionary<string, string?>();
        if (long.TryParse(parameters.GetValueOrDefault("variation").ToString(), out var variation) && variation > 0)
            selection["variation"] = variation.ToString(CultureInfo.InvariantCulture);
        var item = ListingFilter().Match(parameters.GetValueOrDefault("pdp_filters").ToString());
        if (item.Success) selection["pdp_filters"] = $"item_id:{Rules.ItemId(item.Groups[1].Value)}";
        var title = hit.Title!.Trim();
        return new Offer
        {
            Id = id, Title = title[..Math.Min(200, title.Length)],
            Url = QueryHelpers.AddQueryString(url.GetLeftPart(UriPartial.Path), selection),
            Price = price, Available = false, Source = Source, ObservedAt = Rules.Now()
        };
    }

    private sealed record SearchResponse(bool Success, SearchData? Data);
    private sealed record SearchData(SearchHit?[]? Web);
    private sealed record SearchHit(string? Title, string? Url, string? Description);
    private sealed record ShowcaseItem(string Id, long? VariationId);

    [GeneratedRegex(@"\AMLB-?\d{5,16}\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ShowcaseId();

    [GeneratedRegex(@"\A/(MLB-?\d{5,16})(?=[/\-]|$)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ListingPath();

    [GeneratedRegex(@"/p/(MLB\d{5,16})/?$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex CatalogPath();

    [GeneratedRegex(@"(?:^|\|)item_id:(MLB-?\d{5,16})(?=\||$)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ListingFilter();

    [GeneratedRegex(@"R\$\s*((?:[0-9]{1,3}(?:\.[0-9]{3})+|[0-9]+),[0-9]{2})(?![0-9])")]
    private static partial Regex Price();

    [GeneratedRegex(@"(?:\d+\s*x|(?:preço\s+)?por\s+(?:quilo|litro|unidade|kg|grama|dose)\s*:?)\s*$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex UnitOrInstallment();

    [GeneratedRegex(@"\b(?:indispon[ií]vel|esgotad[oa]|sem\s+estoque|fora\s+de\s+estoque|n[aã]o\s+(?:est[aá]\s+)?dispon[ií]vel)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Unavailable();
}
