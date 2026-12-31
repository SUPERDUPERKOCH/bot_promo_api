using Microsoft.EntityFrameworkCore;

namespace Ofertas;

public static class AdminApi
{
    public static void Map(RouteGroupBuilder api)
    {
        api.MapGet("/dashboard", async (Store db, IMarketplaceProvider marketplace, IMessagingProvider messaging, OfferFeed feed, CancellationToken ct) =>
        {
            var offers = await db.Offers.GroupBy(x => x.State).Select(group => new { State = group.Key, Count = group.Count() }).ToListAsync(ct);
            var publications = await db.Publications.GroupBy(x => x.State).Select(group => new { State = group.Key, Count = group.Count() }).ToListAsync(ct);
            var settings = await db.GetSettings(ct);
            return Results.Ok(new { offers, publications, settings.Paused, settings.Mode, mercadoLivre = marketplace.Configured,
                messaging = messaging.Name, messagingConfigured = messaging.Configured, automaticOfferFeed = feed.Enabled });
        });
        api.MapGet("/categories", (Store db, CancellationToken ct) => db.Categories.OrderBy(x => x.Name).ToListAsync(ct));
        api.MapPut("/categories/{id:int}", (int id, Category input, Store db, CancellationToken ct) => db.Write(async () =>
        {
            Required(input.Name, 80, "nome da categoria");
            Required(input.Keywords, 500, "palavras-chave");
            if (Rules.Terms(input.Keywords).Length == 0) throw new DomainError("Cadastre ao menos uma palavra-chave.");
            var seller = input.SellerId?.Trim();
            if (!string.IsNullOrEmpty(seller) && (!long.TryParse(seller, out var number) || number <= 0))
                throw new DomainError("ID do vendedor inválido.");
            var category = id == 0 ? new Category() : await db.GetCategory(id, ct);
            category.Name = input.Name.Trim();
            category.Keywords = input.Keywords.Trim();
            category.SellerId = string.IsNullOrEmpty(seller) ? null : seller;
            category.Active = input.Active;
            if (id == 0) db.Categories.Add(category);
            db.Log("Categoria", category.Name);
            return category;
        }, ct));
        api.MapDelete("/categories/{id:int}", (int id, Store db, CancellationToken ct) => db.Write(async () =>
        {
            var category = await db.GetCategory(id, ct);
            if (await db.Offers.AnyAsync(x => x.CategoryId == id, ct) || await db.Destinations.AnyAsync(x => x.CategoryId == id, ct))
                throw new DomainError("A categoria possui vínculos. Desative-a para preservar o histórico.", 409);
            db.Categories.Remove(category);
            db.Log("Categoria removida", category.Name);
            return Results.NoContent();
        }, ct));

        api.MapPost("/categories/{id:int}/search", async (int id, Discovery discovery, CancellationToken ct) =>
            Results.Ok(new { found = await discovery.Run(id, ct) }));
        api.MapGet("/offers", async (string? q, int? categoryId, string? state, Store db, CancellationToken ct) =>
        {
            var query = db.Offers.AsNoTracking();
            if (!string.IsNullOrWhiteSpace(q))
            {
                Required(q, 120, "busca");
                var value = q.Trim().ToUpperInvariant();
                query = query.Where(x => x.Title.ToUpper().Contains(value) || x.Id.Contains(value));
            }
            if (categoryId is not null) query = query.Where(x => x.CategoryId == categoryId);
            if (!string.IsNullOrWhiteSpace(state)) query = query.Where(x => x.State == state);
            return await query.OrderByDescending(x => x.ObservedAt).ThenBy(x => x.Id).Take(100).ToListAsync(ct);
        });
        api.MapGet("/offers/{id}", async (string id, Store db, CancellationToken ct) =>
        {
            var offer = await db.GetOffer(Rules.OfferId(id), ct);
            var settings = await db.GetSettings(ct);
            var category = await db.GetCategory(offer.CategoryId, ct);
            var history = await db.Prices.Where(x => x.OfferId == offer.Id).OrderByDescending(x => x.ObservedAt).Take(100).ToListAsync(ct);
            var (score, reasons) = Rules.Score(offer, category, settings, await db.PreviousPrices(offer, ct));
            return Results.Ok(new { offer, score, reasons, history, preview = Rules.Message(offer, offer.Template ?? settings.Template) });
        });
        api.MapPost("/offers/manual", (ManualInput input, Store db, CancellationToken ct) =>
        {
            Required(input.Title, 200, "título");
            var id = Rules.OfferId(input.Id);
            var validUrl = Rules.SafeUrl(input.Url, Rules.MarketplaceHost) ||
                Rules.IsSearchCode(id) && Rules.AffiliateUrl(input.Url);
            if (!input.Checked || !validUrl || input.Price is <= 0 or > 1000000 ||
                input.Previous is <= 0 or > 1000000 || input.Previous <= input.Price ||
                input.Rating is < 1 or > 5 || input.Image is { Length: > 0 } && !Rules.ImageUrl(input.Image))
                throw new DomainError("Confira o anúncio e informe URL, preço, avaliação e imagem válidos.");
            Optional(input.Brand, 100, "marca");
            Optional(input.SellerId, 30, "vendedor");
            return db.Write(async () =>
            {
                var offer = await db.Observe(new Offer
                {
                    Id = id, Title = input.Title.Trim(), Url = input.Url, Price = decimal.Round(input.Price, 2),
                    Previous = input.Previous is { } value ? decimal.Round(value, 2) : null, Rating = input.Rating,
                    Image = string.IsNullOrWhiteSpace(input.Image) ? null : input.Image,
                    Brand = input.Brand?.Trim(), SellerId = input.SellerId?.Trim(), Available = input.Available,
                    ObservedAt = Rules.Now(), Source = "manual"
                }, input.CategoryId, false, ct);
                db.Log("Observação manual", offer.Id);
                return offer;
            }, ct);
        });
        api.MapPost("/offers/lookup", async (LookupInput input, IMarketplaceProvider provider, Store db, CancellationToken ct) =>
        {
            var found = await provider.Lookup(input.Id, ct);
            return await db.Write(async () =>
            {
                var offer = await db.Observe(found, input.CategoryId, false, ct);
                db.Log("Consulta Mercado Livre", offer.Id);
                return offer;
            }, ct);
        });
        api.MapPost("/offers/{id}/confirm-listing", (string id, ConfirmListingInput input, Store db, CancellationToken ct) =>
            db.Write(async () =>
            {
                if (!input.Confirmed || input.Price is < 0.01m or > 1_000_000m)
                    throw new DomainError("Confira a disponibilidade e informe o preço atual do anúncio.");
                var current = await db.GetOffer(Rules.OfferId(id), ct);
                if (current.Source != OfferSearch.Source || current.State != "pending" || current.Blocked)
                    throw new DomainError("Somente candidatos da busca em revisão podem ter o anúncio confirmado aqui.", 409);

                var verified = await db.Observe(new Offer
                {
                    Id = current.Id, Title = current.Title, Url = current.Url, Image = current.Image,
                    Price = decimal.Round(input.Price, 2), Rating = current.Rating, Brand = current.Brand,
                    SellerId = current.SellerId, CatalogId = current.CatalogId, Available = true,
                    ObservedAt = Rules.Now(), Source = "manual"
                }, current.CategoryId, true, ct);
                db.Log("Anúncio conferido", verified.Id);
                return verified;
            }, ct));
        api.MapPut("/offers/{id}/affiliate", (string id, AffiliateInput input, IAffiliateLinkProvider links, Store db, CancellationToken ct) =>
        {
            var link = links.Validate(input.Url?.Trim(), input.Confirmed);
            return db.Write(async () =>
            {
                var offer = await db.GetOffer(Rules.OfferId(id), ct);
                if (offer.AffiliateUrl != link)
                {
                    offer.AffiliateUrl = link;
                    offer.State = "pending";
                    offer.Revision++;
                    db.Log("Link de afiliado vinculado", offer.Id);
                }
                return offer;
            }, ct);
        });
        api.MapPut("/offers/{id}/template", (string id, TemplateInput input, Store db, CancellationToken ct) => db.Write(async () =>
        {
            var template = string.IsNullOrWhiteSpace(input.Template) ? null : input.Template.Trim();
            if (template is not null) Rules.ValidateTemplate(template);
            var offer = await db.GetOffer(Rules.OfferId(id), ct);
            if (offer.Template != template)
            {
                offer.Template = template;
                offer.State = "pending";
                offer.Revision++;
                db.Log("Template da oferta", offer.Id);
            }
            return offer;
        }, ct));
        api.MapPost("/offers/{id}/review", (string id, ReviewInput input, Store db, CancellationToken ct) => db.Write(async () =>
        {
            var offer = await db.GetOffer(Rules.OfferId(id), ct);
            if (input.Action == "approve")
            {
                if (!Rules.AffiliateUrl(offer.AffiliateUrl)) throw new DomainError("Associe e confirme o link de afiliado primeiro.");
                var (_, reasons) = Rules.Score(offer, await db.GetCategory(offer.CategoryId, ct),
                    await db.GetSettings(ct), await db.PreviousPrices(offer, ct));
                if (reasons.Length > 0) throw new DomainError(string.Join(" ", reasons));
                offer.State = "approved";
            }
            else if (input.Action is "reject" or "block" or "unblock")
            {
                offer.Blocked = input.Action == "block" || offer.Blocked && input.Action != "unblock";
                offer.State = input.Action == "unblock" ? "pending" : "rejected";
                offer.Revision++;
            }
            else throw new DomainError("Ação inválida.");
            db.Log("Revisão", $"{offer.Id} · {input.Action}");
            return offer;
        }, ct));

        api.MapGet("/destinations", async (Store db, CancellationToken ct) =>
        {
            var destinations = await db.Destinations.AsNoTracking().OrderBy(x => x.Name).ToListAsync(ct);
            foreach (var destination in destinations)
            {
                if (Telegram.ChatId(destination.Url) is not null) continue;
                destination.Url = "";
                destination.Active = destination.Authorized = false;
            }
            return destinations;
        });
        api.MapPut("/destinations/{id:int}", (int id, Destination input, Store db, CancellationToken ct) =>
            db.Write(async () =>
            {
                Required(input.Name, 80, "nome do destino");
                var url = Telegram.ChatId(input.Url)
                    ?? throw new DomainError("Informe o @canal público ou o ID negativo do chat do Telegram.");
                if (input.Active && !input.Authorized) throw new DomainError("Confirme a autorização para ativar o destino.");
                if (input.CategoryId is { } category) await db.GetCategory(category, ct);
                if (await db.Destinations.AnyAsync(x => x.Id != id && x.Url == url, ct))
                    throw new DomainError("Este destino já está cadastrado.", 409);
                var destination = id == 0 ? new Destination() : await db.Destinations.FindAsync([id], ct)
                    ?? throw new DomainError("Destino inexistente.", 404);
                if (id != 0 && destination.Url != url)
                    throw new DomainError("Cadastre o novo endereço como outro destino para preservar seu histórico.");
                destination.Name = input.Name.Trim();
                destination.Url = url;
                destination.Active = input.Active;
                destination.Authorized = input.Authorized;
                destination.CategoryId = input.CategoryId;
                if (id == 0) db.Destinations.Add(destination);
                db.Log("Destino", destination.Name);
                return destination;
            }, ct));

        api.MapGet("/publications", async (Store db, CancellationToken ct) =>
        {
            var publications = await db.Publications.AsNoTracking()
                .OrderBy(x => x.State == "released" || x.State == "uncertain" || x.State == "sending" ? 0 : x.State == "scheduled" ? 1 : 2)
                .ThenBy(x => x.State == "scheduled" ? x.ScheduledAt : 0).ThenByDescending(x => x.Id).Take(150).ToListAsync(ct);
            foreach (var publication in publications)
                publication.DestinationUrl = Telegram.ChatId(publication.DestinationUrl);
            return publications;
        });
        api.MapPost("/publications", (ScheduleInput input, PublicationService service, CancellationToken ct) =>
            service.Schedule(Rules.OfferId(input.OfferId), input.DestinationId, input.ScheduledAt, ct));
        api.MapPost("/publications/{id:long}/release", (long id, PublicationService service, CancellationToken ct) => service.Release(id, ct));
        api.MapPost("/publications/{id:long}/resolve", (long id, ReviewInput input, PublicationService service, CancellationToken ct) =>
            service.Resolve(id, input.Action, ct));

        api.MapGet("/settings", (Store db, CancellationToken ct) => db.GetSettings(ct));
        api.MapPut("/settings", (Settings input, Store db, CancellationToken ct) => db.Write(async () =>
        {
            ValidateSettings(input);
            var current = await db.GetSettings(ct);
            if (input.Version != current.Version) throw new DomainError("As configurações mudaram. Recarregue o painel.", 409);
            input.Id = 1;
            input.Version = current.Version + 1;
            input.WriteSequence = current.WriteSequence;
            input.LastSearchAt = current.LastSearchAt;
            db.Entry(current).CurrentValues.SetValues(input);
            db.Log("Configurações", "Regras de curadoria ou publicação atualizadas.");
            return current;
        }, ct));
        api.MapPost("/pause", (PauseInput input, Store db, CancellationToken ct) => db.Write(async () =>
        {
            var settings = await db.GetSettings(ct);
            settings.Paused = input.Paused;
            settings.Version++;
            db.Log("Fila", settings.Paused ? "Pausada." : "Retomada.");
            return settings;
        }, ct));
        api.MapGet("/audit", (Store db, CancellationToken ct) => db.Audits.OrderByDescending(x => x.Id).Take(150).ToListAsync(ct));
    }

    private static void Required(string? value, int max, string name)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length > max)
            throw new DomainError($"Informe {name} com até {max} caracteres.");
    }

    private static void Optional(string? value, int max, string name)
    {
        if (value?.Length > max) throw new DomainError($"Use até {max} caracteres para {name}.");
    }

    private static void ValidateSettings(Settings x)
    {
        if (x.Mode is not ("manual" or "semi") || x.MinPrice < 0 || x.MaxPrice < x.MinPrice || x.MaxPrice > 1000000 ||
            x.MinDiscount is < 0 or > 100 || x.MinScore is < 0 or > 100 || x.MinRating is < 0 or > 5 ||
            new[] { x.DiscountWeight, x.HistoryWeight, x.RelevanceWeight, x.RatingWeight }.Any(weight => weight is < 0 or > 100) ||
            x.DiscountWeight + x.HistoryWeight + x.RelevanceWeight + x.RatingWeight == 0 ||
            x.StartHour is < 0 or > 23 || x.EndHour <= x.StartHour || x.EndHour > 24 ||
            x.PerHour is < 1 or > 100 || x.PerDay is < 1 or > 1000 || x.IntervalMinutes is < 0 or > 1440 ||
            x.RepeatHours is < 1 or > 720 || x.RepeatDrop is < 1 or > 100 || x.ManualMaxMinutes is < 1 or > 1440 ||
            x.SearchMinutes is < 30 or > 1440 || string.IsNullOrWhiteSpace(x.Days) ||
            x.Days.Length > 7 || x.Days.Any(day => day is < '0' or > '6'))
            throw new DomainError("Confira os limites, pesos e horários.");
        Required(x.Zone, 80, "fuso horário");
        Rules.TimeZone(x.Zone);
        Required(x.Template, 1500, "template");
        Rules.ValidateTemplate(x.Template);
        foreach (var list in new[] { x.RequiredWords, x.ForbiddenWords, x.AllowedBrands, x.BlockedBrands, x.BlockedSellers })
            Optional(list, 1000, "lista de filtros");
    }
}

public sealed record ManualInput(string Id, int CategoryId, string Title, string Url, decimal Price, decimal? Previous,
    decimal? Rating, string? Brand, string? SellerId, string? Image, bool Available, bool Checked);
public sealed record LookupInput(string Id, int CategoryId);
public sealed record ConfirmListingInput(decimal Price, bool Confirmed);
public sealed record AffiliateInput(string? Url, bool Confirmed);
public sealed record ReviewInput(string Action);
public sealed record ScheduleInput(string OfferId, int DestinationId, long? ScheduledAt);
public sealed record PauseInput(bool Paused);
public sealed record TemplateInput(string? Template);
