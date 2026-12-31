using System.Globalization;
using System.Text.RegularExpressions;

namespace Ofertas;

public sealed class Category
{
    public int Id { get; set; }
    public string Name { get; set; } = "";
    public string Keywords { get; set; } = "";
    public string? SellerId { get; set; }
    public bool Active { get; set; } = true;
}

public sealed class Offer
{
    public string Id { get; set; } = "";
    public int CategoryId { get; set; }
    public string Title { get; set; } = "";
    public string Url { get; set; } = "";
    public string? Image { get; set; }
    public string? Brand { get; set; }
    public string? SellerId { get; set; }
    public string? CatalogId { get; set; }
    public decimal Price { get; set; }
    public decimal? Previous { get; set; }
    public decimal? Rating { get; set; }
    public bool Available { get; set; }
    public string Source { get; set; } = "manual";
    public string? AffiliateUrl { get; set; }
    public string? Template { get; set; }
    public string State { get; set; } = "pending";
    public bool Blocked { get; set; }
    public long ObservedAt { get; set; }
    public long CreatedAt { get; set; }
    public long Revision { get; set; }
}

public sealed class PriceObservation
{
    public long Id { get; set; }
    public string OfferId { get; set; } = "";
    public decimal Price { get; set; }
    public decimal? Previous { get; set; }
    public long ObservedAt { get; set; }
}

public sealed class Destination
{
    public int Id { get; set; }
    public string Name { get; set; } = "";
    public string Url { get; set; } = "";
    public int? CategoryId { get; set; }
    public bool Active { get; set; } = true;
    public bool Authorized { get; set; }
}

public sealed class Publication
{
    public long Id { get; set; }
    public string OfferId { get; set; } = "";
    public int DestinationId { get; set; }
    public long OfferRevision { get; set; }
    public long ScheduledAt { get; set; }
    public long CreatedAt { get; set; }
    public long? ReleasedAt { get; set; }
    public long? PublishedAt { get; set; }
    public string State { get; set; } = "scheduled";
    public decimal Price { get; set; }
    public string ProductKey { get; set; } = "";
    public string TitleKey { get; set; } = "";
    public string Template { get; set; } = "";
    public string? Message { get; set; }
    public string? Image { get; set; }
    public string? DestinationUrl { get; set; }
    public string? Note { get; set; }
}

public sealed class Settings
{
    public int Id { get; set; } = 1;
    public int Version { get; set; }
    public long WriteSequence { get; set; }
    public bool Paused { get; set; } = true;
    public string Mode { get; set; } = "semi";
    public decimal MinPrice { get; set; } = 0;
    public decimal MaxPrice { get; set; } = 100000;
    public int MinDiscount { get; set; } = 0;
    public int MinScore { get; set; } = 0;
    public decimal MinRating { get; set; }
    public int DiscountWeight { get; set; } = 50;
    public int HistoryWeight { get; set; } = 25;
    public int RelevanceWeight { get; set; } = 15;
    public int RatingWeight { get; set; } = 10;
    public string RequiredWords { get; set; } = "";
    public string ForbiddenWords { get; set; } = "";
    public string AllowedBrands { get; set; } = "";
    public string BlockedBrands { get; set; } = "";
    public string BlockedSellers { get; set; } = "";
    public string Zone { get; set; } = "America/Sao_Paulo";
    public string Days { get; set; } = "0123456";
    public int StartHour { get; set; } = 8;
    public int EndHour { get; set; } = 22;
    public int PerHour { get; set; } = 4;
    public int PerDay { get; set; } = 15;
    public int IntervalMinutes { get; set; } = 15;
    public int RepeatHours { get; set; } = 24;
    public int RepeatDrop { get; set; } = 10;
    public int ManualMaxMinutes { get; set; } = 30;
    public int SearchMinutes { get; set; } = 120;
    public long LastSearchAt { get; set; }
    public string Template { get; set; } = "🔥 *{titulo}*\n\n{anterior}\n🏷️ *Por {preco}*\n{desconto}\n\n🛒 {link}";
}

public sealed class Audit
{
    public long Id { get; set; }
    public long At { get; set; }
    public string Action { get; set; } = "";
    public string Detail { get; set; } = "";
}

public sealed class DomainError(string message, int status = 400) : Exception(message)
{
    public int Status { get; } = status;
}

public static partial class Rules
{
    public const string Disclosure = "Publicidade — link de afiliado. Preço e disponibilidade sujeitos a alteração.";
    public static long Now() => DateTimeOffset.UtcNow.ToUnixTimeSeconds();
    public static string[] Terms(string? value) => (value ?? "").Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
    public static bool Contains(string value, string term) => CultureInfo.GetCultureInfo("pt-BR").CompareInfo.IndexOf(value, term, CompareOptions.IgnoreCase | CompareOptions.IgnoreNonSpace) >= 0;
    public static decimal? Discount(Offer offer) => offer.Previous is > 0 && offer.Previous > offer.Price
        ? Math.Floor(100 * (offer.Previous.Value - offer.Price) / offer.Previous.Value) : null;

    public static (int Score, string[] Reasons) Score(Offer offer, Category category, Settings settings, IReadOnlyList<decimal> prior)
    {
        var reasons = new List<string>();
        var discount = Discount(offer);
        var relevant = Terms(category.Keywords).Any(term => Contains(offer.Title, term));
        var average = prior.Count >= 3 ? prior.Average() : 0;
        var drop = average > 0 ? Math.Max(0, (average - offer.Price) / average) : 0;
        var totalWeight = settings.DiscountWeight + settings.HistoryWeight + settings.RelevanceWeight + settings.RatingWeight;
        var raw = settings.DiscountWeight * Math.Min(1, (discount ?? 0) / 40)
            + settings.HistoryWeight * Math.Min(1, drop / 0.3m)
            + settings.RelevanceWeight * (relevant ? 1 : 0)
            + settings.RatingWeight * (offer.Rating ?? 0) / 5;
        var score = totalWeight > 0 ? (int)Math.Round(100 * raw / totalWeight) : 0;
        if (!category.Active || offer.Blocked) reasons.Add("Produto bloqueado ou categoria inativa.");
        if (!offer.Available)
            reasons.Add(offer.Source == OfferSearch.Source ? "Confira o preço e a disponibilidade no anúncio para liberar a aprovação." : "Produto indisponível.");
        if (offer.Price < settings.MinPrice || offer.Price > settings.MaxPrice) reasons.Add("Preço fora da faixa configurada.");
        if (settings.MinDiscount > 0 && (discount ?? 0) < settings.MinDiscount) reasons.Add("Desconto verificável abaixo do mínimo.");
        if (settings.MinRating > 0 && (offer.Rating ?? 0) < settings.MinRating) reasons.Add("Avaliação ausente ou abaixo do mínimo.");
        if (score < settings.MinScore) reasons.Add("Pontuação abaixo do mínimo.");
        if (Terms(settings.RequiredWords).Any(term => !Contains(offer.Title, term)) || Terms(settings.ForbiddenWords).Any(term => Contains(offer.Title, term)))
            reasons.Add("Título fora das regras de palavras-chave.");
        var allowed = Terms(settings.AllowedBrands);
        if ((allowed.Length > 0 && !allowed.Contains(offer.Brand, StringComparer.OrdinalIgnoreCase)) || Terms(settings.BlockedBrands).Contains(offer.Brand, StringComparer.OrdinalIgnoreCase))
            reasons.Add("Marca fora das regras.");
        if (Terms(settings.BlockedSellers).Contains(offer.SellerId, StringComparer.OrdinalIgnoreCase)) reasons.Add("Vendedor bloqueado.");
        return (score, reasons.ToArray());
    }

    public static string Message(Offer offer, string template)
    {
        var br = CultureInfo.GetCultureInfo("pt-BR");
        var discount = Discount(offer);
        var values = new Dictionary<string, string?>
        {
            ["titulo"] = offer.Title, ["preco"] = offer.Price.ToString("C2", br),
            ["anterior"] = discount is > 0 ? $"De {offer.Previous!.Value.ToString("C2", br)}" : null,
            ["desconto"] = discount is > 0 ? $"{discount:0}% de desconto" : null, ["link"] = offer.AffiliateUrl
        };
        var lines = template.Replace("\r", "").Split('\n');
        return string.Join('\n', lines.Where(line => Tokens().Matches(line).All(m => values.GetValueOrDefault(m.Groups[1].Value) is not null))
            .Select(line => Tokens().Replace(line, m => values.GetValueOrDefault(m.Groups[1].Value) ?? ""))).Trim() + "\n\n" + Disclosure;
    }

    public static void ValidateTemplate(string template)
    {
        var tags = Tokens().Matches(template).Select(m => m.Groups[1].Value).ToArray();
        string[] valid = ["titulo", "preco", "anterior", "desconto", "link"];
        if (template.Length is 0 or > 1500 || tags.Except(valid).Any() || !new[] { "titulo", "preco", "link" }.All(tags.Contains) ||
            template.Split('\n').Any(line => (line.Contains("{anterior}") || line.Contains("{desconto}")) &&
                (line.Contains("{titulo}") || line.Contains("{preco}") || line.Contains("{link}"))))
            throw new DomainError("Use {titulo}, {preco} e {link}. Coloque {anterior} e {desconto} em linhas próprias.");
    }

    public static bool MarketplaceHost(string host) => host == "mercadolivre.com.br" || host.EndsWith(".mercadolivre.com.br", StringComparison.Ordinal);
    public static bool SafeUrl(string? value, Func<string, bool> host) => value is { Length: > 0 and <= 2048 }
        && Uri.TryCreate(value, UriKind.Absolute, out var url) && url.Scheme == "https" && url.IsDefaultPort
        && url.UserInfo.Length == 0 && host(url.IdnHost);
    public static bool ImageUrl(string? value) => SafeUrl(value, host => host == "mlstatic.com" || host.EndsWith(".mlstatic.com", StringComparison.Ordinal));
    public static bool AffiliateUrl(string? value) => SafeUrl(value, host => host is "meli.la" or "mercadolivre.com.br" or "www.mercadolivre.com.br")
        && (new Uri(value!).Host == "meli.la" ? ShortLink().IsMatch(new Uri(value!).AbsolutePath) : new Uri(value!).AbsolutePath.StartsWith("/social/", StringComparison.Ordinal));
    public static string ItemId(string? id)
    {
        var clean = (id ?? "").Trim().ToUpperInvariant().Replace("-", "");
        return ItemPattern().IsMatch(clean) ? clean : throw new DomainError("Informe um código de anúncio MLB válido.");
    }

    public static string OfferId(string? id)
    {
        var code = (id ?? "").Trim().ToUpperInvariant();
        return IsSearchCode(code) ? code : ItemId(code);
    }

    public static bool IsSearchCode(string code) => SearchCodePattern().IsMatch(code);

    public static TimeZoneInfo TimeZone(string value)
    {
        try { return TimeZoneInfo.FindSystemTimeZoneById(value); }
        catch (Exception e) when (e is TimeZoneNotFoundException or InvalidTimeZoneException)
        { throw new DomainError("Fuso horário inválido."); }
    }

    [GeneratedRegex(@"\{([a-z]+)\}")] private static partial Regex Tokens();
    [GeneratedRegex(@"^MLB[0-9]{5,16}$")] private static partial Regex ItemPattern();
    [GeneratedRegex(@"\A[A-Z0-9]{6}-[A-Z0-9]{4}\z")] private static partial Regex SearchCodePattern();
    [GeneratedRegex(@"^/[a-zA-Z0-9_-]{2,50}/?$")] private static partial Regex ShortLink();
}
