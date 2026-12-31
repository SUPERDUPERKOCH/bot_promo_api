using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;

namespace Ofertas;

public interface IMarketplaceProvider
{
    bool Configured { get; }
    Task<Offer> Lookup(string id, CancellationToken ct, bool verifyVariants = false, long? variationId = null);
    Task<bool> TrustedSeller(string sellerId, CancellationToken ct);
    Task<string[]> Search(string sellerId, CancellationToken ct);
}

public interface IAffiliateLinkProvider
{
    string Validate(string? url, bool attested);
}

public sealed class PortalAffiliateLinkProvider : IAffiliateLinkProvider
{
    public string Validate(string? url, bool attested)
    {
        if (!attested || !Rules.AffiliateUrl(url))
            throw new DomainError("Informe um link do portal (meli.la ou /social/) e confirme o produto de destino.");
        return url!;
    }
}

public sealed class MercadoLivre(HttpClient http, IConfiguration configuration) : IMarketplaceProvider
{
    private readonly string? token = configuration["MercadoLivre:AccessToken"];
    public bool Configured => !string.IsNullOrWhiteSpace(token);
    private static long nextRequest;
    private static readonly SemaphoreSlim Gate = new(1);

    private async Task<JsonElement> Get(string path, CancellationToken ct)
    {
        if (!Configured) throw new DomainError("Configure o token autorizado do Mercado Livre.", 503);
        await Gate.WaitAsync(ct);
        try
        {
            var delay = nextRequest - Environment.TickCount64;
            if (delay > 0) await Task.Delay(TimeSpan.FromMilliseconds(delay), ct);
            nextRequest = Environment.TickCount64 + 250;
            using var request = new HttpRequestMessage(HttpMethod.Get, path);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            using var response = await http.SendAsync(request, ct);
            if (response.StatusCode == HttpStatusCode.TooManyRequests)
            {
                var retry = response.Headers.RetryAfter?.Delta ??
                    (response.Headers.RetryAfter?.Date - DateTimeOffset.UtcNow) ?? TimeSpan.FromMinutes(1);
                nextRequest = Environment.TickCount64 + (long)Math.Max(1000, retry.TotalMilliseconds);
                throw new DomainError("Limite do Mercado Livre atingido. Aguarde antes de tentar novamente.", 429);
            }
            if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
                throw new DomainError("A conta ou o token do Mercado Livre não tem acesso ao recurso.", 502);
            if (response.StatusCode == HttpStatusCode.NotFound)
                throw new DomainError("Anúncio indisponível na API do Mercado Livre.", 404);
            if (!response.IsSuccessStatusCode) throw new DomainError("A API do Mercado Livre retornou uma falha.", 502);
            using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
            return json.RootElement.Clone();
        }
        catch (Exception error) when (error is HttpRequestException or JsonException || error is OperationCanceledException && !ct.IsCancellationRequested)
        {
            throw new DomainError("Falha de comunicação com a API do Mercado Livre.", 502);
        }
        finally { Gate.Release(); }
    }

    public async Task<string[]> Search(string sellerId, CancellationToken ct)
    {
        if (!long.TryParse(sellerId, out var seller) || seller <= 0) throw new DomainError("Informe um ID numérico de vendedor.");
        var data = await Get($"sites/MLB/search?seller_id={seller}&limit=8", ct);
        return Array(data, "results").Select(item => Read(item, "id"))
            .Where(id => id is not null && id.StartsWith("MLB", StringComparison.Ordinal)).Select(id => id!).Distinct().Take(8).ToArray();
    }

    public async Task<bool> TrustedSeller(string sellerId, CancellationToken ct)
    {
        if (!long.TryParse(sellerId, out var seller) || seller <= 0) return false;
        var user = await Get($"users/{seller}?attributes=seller_reputation", ct);
        return user.ValueKind == JsonValueKind.Object && user.TryGetProperty("seller_reputation", out var reputation) &&
            Read(reputation, "level_id") == "5_green";
    }

    public async Task<Offer> Lookup(string id, CancellationToken ct, bool verifyVariants = false, long? variationId = null)
    {
        id = Rules.ItemId(id);
        var item = await Get($"items/{id}", ct);
        if (item.ValueKind != JsonValueKind.Object)
            throw new DomainError("A API do Mercado Livre não retornou um anúncio válido.", 502);
        var available = Read(item, "status") == "active" && Read(item, "condition") == "new" &&
            Number(item, "available_quantity") > 0;
        var variation = variationId is null ? default : Array(item, "variations")
            .FirstOrDefault(x => Number(x, "id") == variationId);
        if (variationId is not null && (!available || Number(variation, "available_quantity") is not > 0))
            throw new DomainError("A variante indicada não tem estoque confirmado.", 409);
        if (variationId is null && verifyVariants && (!available ||
            !item.TryGetProperty("variations", out var variants) || variants.ValueKind != JsonValueKind.Array ||
            variants.EnumerateArray().Any(x => Number(x, "available_quantity") is not > 0)))
            throw new DomainError("O anúncio não tem estoque confirmado para todas as variantes.", 409);
        var price = await Get($"items/{id}/sale_price?context=channel_marketplace", ct);
        var title = Read(item, "title");
        var url = Read(item, "permalink")?.Replace("http://", "https://", StringComparison.Ordinal);
        var image = Array(item, "pictures").Select(picture => Read(picture, "secure_url")).FirstOrDefault(Rules.ImageUrl);
        var amount = Number(price, "amount");
        var previous = Number(price, "regular_amount");
        if (Read(price, "currency_id") != "BRL" || amount is null or <= 0 or > 1000000 ||
            string.IsNullOrWhiteSpace(title) || !Rules.SafeUrl(url, Rules.MarketplaceHost))
            throw new DomainError("A fonte não informou preço BRL, título ou endereço válido.", 502);
        if (verifyVariants && variationId is null && Array(item, "variations").Any(x => Number(x, "price") != amount))
            throw new DomainError("Há variantes sem preço atual confirmado.", 409);
        if (variationId is not null)
        {
            if (Number(variation, "price") != amount)
                throw new DomainError("O preço atual da variante não pôde ser confirmado.", 409);
            var permalink = new UriBuilder(url!) { Query = $"variation={variationId.Value}", Fragment = "" };
            url = permalink.Uri.AbsoluteUri;
        }
        return new Offer
        {
            Id = id, Title = title, Url = url!, Image = image, Price = amount.Value,
            Previous = previous > amount ? previous : null,
            SellerId = Number(item, "seller_id")?.ToString(System.Globalization.CultureInfo.InvariantCulture),
            CatalogId = Read(item, "catalog_product_id"),
            Brand = Array(item, "attributes").Where(x => Read(x, "id") == "BRAND").Select(x => Read(x, "value_name")).FirstOrDefault(),
            Available = available,
            ObservedAt = Rules.Now(), Source = "mercadolivre"
        };
    }

    private static string? Read(JsonElement item, string key) => item.ValueKind == JsonValueKind.Object &&
        item.TryGetProperty(key, out var prop) && prop.ValueKind == JsonValueKind.String ? prop.GetString() : null;
    private static decimal? Number(JsonElement item, string key) => item.ValueKind == JsonValueKind.Object &&
        item.TryGetProperty(key, out var prop) && prop.ValueKind == JsonValueKind.Number && prop.TryGetDecimal(out var value) ? value : null;
    private static IEnumerable<JsonElement> Array(JsonElement item, string key) => item.ValueKind == JsonValueKind.Object &&
        item.TryGetProperty(key, out var prop) && prop.ValueKind == JsonValueKind.Array ? prop.EnumerateArray() : [];
}

public sealed class Discovery(Store store, IMarketplaceProvider marketplace)
{
    public async Task<int> Run(int categoryId, CancellationToken ct)
    {
        var category = await store.Categories.AsNoTracking().SingleOrDefaultAsync(x => x.Id == categoryId, ct);
        if (category is not { Active: true, SellerId: not null })
            throw new DomainError("Ative a categoria e configure um vendedor autorizado.");
        try
        {
            var ids = await marketplace.Search(category.SellerId, ct);
            var offers = new List<Offer>();
            foreach (var id in ids)
            {
                try
                {
                    var offer = await marketplace.Lookup(id, ct);
                    if (Rules.Terms(category.Keywords).Any(term => Rules.Contains(offer.Title, term))) offers.Add(offer);
                }
                catch (DomainError error) when (error.Status == 404) { }
            }
            return await store.Write(async () =>
            {
                foreach (var offer in offers) await store.Observe(offer, categoryId, true, ct);
                store.Log("Busca", $"{category.Name}: {offers.Count} anúncios correspondentes.");
                return offers.Count;
            }, ct);
        }
        catch (DomainError error)
        {
            await store.Write(() =>
            {
                store.Log("Falha de captação", error.Message);
                return Task.FromResult(0);
            }, ct);
            throw;
        }
    }
}
