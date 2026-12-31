using Microsoft.EntityFrameworkCore;

namespace Ofertas;

public sealed class PublicationService(Store store, IMarketplaceProvider marketplace, IMessagingProvider messaging)
{
    private static readonly string[] OpenStates = ["scheduled", "released", "sending", "uncertain"];
    public Task<Publication> Schedule(string id, int destinationId, long? scheduledAt, CancellationToken ct) =>
        store.Write(async () =>
        {
            var offer = await store.GetOffer(id, ct);
            var destination = await GetDestination(destinationId, ct);
            var settings = await store.GetSettings(ct);
            return await ScheduleInTransaction(offer, destination, settings, scheduledAt, ct);
        }, ct);

    internal async Task<Publication> ScheduleInTransaction(Offer offer, Destination destination, Settings settings,
        long? scheduledAt, CancellationToken ct)
    {
        await CheckOffer(offer, destination, settings, ct);
        var now = Rules.Now();
        var due = Math.Max(now, scheduledAt ?? now);
        if (due > now + 30 * 86400) throw new DomainError("Agende para os próximos 30 dias.");
        var key = offer.CatalogId ?? offer.Id;
        if (await store.Publications.AnyAsync(x => x.DestinationId == destination.Id &&
            (x.ProductKey == key || x.OfferId == offer.Id) && OpenStates.Contains(x.State), ct))
            throw new DomainError("Já existe uma publicação em aberto para este produto e destino.", 409);
        var publication = new Publication
        {
            OfferId = offer.Id, OfferRevision = offer.Revision, DestinationId = destination.Id, ProductKey = key,
            TitleKey = CanonicalTitle(offer.Title), Price = offer.Price, ScheduledAt = due, CreatedAt = now,
            Template = offer.Template ?? settings.Template
        };
        await CheckDuplicate(publication, settings, now, ct);
        store.Publications.Add(publication);
        store.Log("Agendamento", $"{offer.Id} · {destination.Name}");
        return publication;
    }

    public async Task<Publication> Release(long id, CancellationToken ct)
    {
        var original = await store.Publications.AsNoTracking().SingleOrDefaultAsync(x => x.Id == id, ct)
            ?? throw new DomainError("Publicação inexistente.", 404);
        var now = Rules.Now();
        var current = await store.Offers.AsNoTracking().SingleAsync(x => x.Id == original.OfferId, ct);
        var snapshot = await store.Settings.AsNoTracking().SingleAsync(ct);
        if (original.State != "scheduled" || original.ScheduledAt > now || current.Revision != original.OfferRevision || snapshot.Paused)
            throw new DomainError("Publicação pausada, fora do agendamento ou com oferta alterada.", 409);
        if (!messaging.Configured) throw new DomainError("Configure o token do bot do Telegram antes de enviar.", 503);
        var target = await store.Destinations.AsNoTracking().SingleAsync(x => x.Id == original.DestinationId, ct);
        CheckDestination(current, target);
        await CheckWindow(snapshot, now, ct);

        if (current.Source == "mercadolivre")
        {
            try
            {
                var query = Microsoft.AspNetCore.WebUtilities.QueryHelpers.ParseQuery(new Uri(current.Url).Query);
                var variationId = long.TryParse(query.GetValueOrDefault("variation"), out var variation) && variation > 0 ? variation : (long?)null;
                var checkedOffer = await marketplace.Lookup(current.Id, ct, variationId: variationId);
                await store.Write(() => store.Observe(checkedOffer, current.CategoryId, true, ct), ct);
                store.ChangeTracker.Clear();
            }
            catch (DomainError error)
            {
                await store.Write(() =>
                {
                    store.Log("Falha de revalidação", $"{current.Id} · {error.Message}");
                    return Task.FromResult(0);
                }, ct);
                throw;
            }
        }
        var claimed = await store.Write(async () =>
        {
            var publication = await Get(id, ct);
            var settings = await store.GetSettings(ct);
            var offer = await store.GetOffer(publication.OfferId, ct);
            var destination = await GetDestination(publication.DestinationId, ct);
            now = Rules.Now();
            if (settings.Paused || publication.State != "scheduled" || publication.ScheduledAt > now)
                throw new DomainError("A fila está pausada ou o agendamento ainda não pode ser preparado.", 409);
            if (publication.OfferRevision != offer.Revision)
                throw new DomainError("Os dados do produto mudaram. Revise a oferta e crie outro agendamento.", 409);
            await CheckOffer(offer, destination, settings, ct);
            var maxAge = offer.Source switch
            {
                OfferFeed.Source => OfferFeed.MaxAgeSeconds,
                "manual" => settings.ManualMaxMinutes * 60,
                _ => 60
            };
            if (now - offer.ObservedAt > maxAge)
                throw new DomainError("Confira novamente o preço e a disponibilidade antes de publicar.", 409);
            await CheckDuplicate(publication, settings, now, ct);
            await CheckWindow(settings, now, ct);
            var message = Rules.Message(offer, publication.Template);
            if (message.Length > 4096)
                throw new DomainError("Reduza o modelo de mensagem para até 4096 caracteres.");
            publication.ReleasedAt = now;
            publication.State = "sending";
            publication.Message = message;
            publication.Image = offer.Image;
            publication.DestinationUrl = Telegram.ChatId(destination.Url);
            publication.Note = null;
            store.Log("Envio iniciado no Telegram", $"{offer.Id} · {destination.Name}");
            return publication;
        }, ct);
        var delivery = await messaging.Send(claimed.DestinationUrl!, claimed.Message!, ct);

        // Record the outcome even if the initiating request or worker has been cancelled.
        using var finish = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        return await store.Write(() =>
        {
            claimed.State = delivery.State;
            claimed.Note = delivery.Note;
            if (delivery.State == "published") claimed.PublishedAt = Rules.Now();
            if (delivery.RetryAfter > 0)
            {
                claimed.ScheduledAt = Rules.Now() + delivery.RetryAfter;
                claimed.ReleasedAt = null;
            }
            store.Log("Resultado do Telegram", $"{claimed.OfferId} · {delivery.Note}");
            return Task.FromResult(claimed);
        }, finish.Token);
    }

    public async Task<Publication> Resolve(long id, string action, CancellationToken ct) => await store.Write(async () =>
    {
        var publication = await Get(id, ct);
        var canReconcile = publication.State is "released" or "uncertain" ||
            publication.State == "sending" && publication.ReleasedAt < Rules.Now() - 300;
        if (action == "cancel" && publication.State == "scheduled")
            publication.State = "cancelled";
        else if (action == "sent" && canReconcile)
        {
            publication.PublishedAt = Rules.Now();
            publication.State = "published";
            publication.Note = "Operador confirmou que a mensagem foi publicada.";
        }
        else if (action == "failed" && canReconcile)
        {
            publication.State = "failed";
            publication.Note = "Operador confirmou que a mensagem não foi publicada.";
        }
        else throw new DomainError("A ação não se aplica ao estado atual da publicação.", 409);
        store.Log("Resultado da publicação", $"{publication.OfferId} · {publication.State}");
        return publication;
    }, ct);

    private async Task CheckOffer(Offer offer, Destination destination, Settings settings, CancellationToken ct)
    {
        CheckDestination(offer, destination);
        if (offer.State != "approved" || !Rules.AffiliateUrl(offer.AffiliateUrl))
            throw new DomainError("Aprove a oferta com um link de afiliado antes de agendar.", 409);
        var category = await store.GetCategory(offer.CategoryId, ct);
        var (_, reasons) = Rules.Score(offer, category, settings, await store.PreviousPrices(offer, ct));
        if (reasons.Length > 0) throw new DomainError(string.Join(" ", reasons), 409);
    }

    private static void CheckDestination(Offer offer, Destination destination)
    {
        if (!destination.Active || !destination.Authorized || Telegram.ChatId(destination.Url) is null ||
            (destination.CategoryId is not null && destination.CategoryId != offer.CategoryId))
            throw new DomainError("Use um destino ativo e autorizado no Telegram que aceite esta categoria.", 409);
    }

    private async Task CheckDuplicate(Publication publication, Settings settings, long now, CancellationToken ct)
    {
        var related = store.Publications.Where(x => x.DestinationId == publication.DestinationId && x.Id != publication.Id &&
            (x.OfferId == publication.OfferId || x.ProductKey == publication.ProductKey));
        if (await related.AnyAsync(x => x.State == "released" || x.State == "sending" || x.State == "uncertain", ct))
            throw new DomainError("Há um envio aguardando confirmação para este produto.", 409);
        var previous = await related.Where(x => x.State == "published" &&
            x.PublishedAt > now - settings.RepeatHours * 3600L).OrderByDescending(x => x.PublishedAt).FirstOrDefaultAsync(ct);
        if (previous is not null && (publication.Price >= previous.Price ||
            100 * (previous.Price - publication.Price) / previous.Price < settings.RepeatDrop))
            throw new DomainError("Produto já publicado neste destino durante o intervalo de duplicidade.", 409);
        if (publication.TitleKey.Length < 5) return;
        var last = await store.Publications.Where(x => x.DestinationId == publication.DestinationId &&
            (x.State == "released" || x.State == "sending" || x.State == "uncertain" || x.State == "published") &&
            x.ReleasedAt > now - settings.RepeatHours * 3600L)
            .OrderByDescending(x => x.ReleasedAt).FirstOrDefaultAsync(ct);
        if (last is not null && last.TitleKey == publication.TitleKey && last.ProductKey != publication.ProductKey)
            throw new DomainError("A publicação anterior neste destino tem um título equivalente.", 409);
    }

    private async Task CheckWindow(Settings settings, long now, CancellationToken ct)
    {
        var zone = Rules.TimeZone(settings.Zone);
        var local = TimeZoneInfo.ConvertTime(DateTimeOffset.FromUnixTimeSeconds(now), zone);
        if (!settings.Days.Contains((char)('0' + (int)local.DayOfWeek)) ||
            local.Hour < settings.StartHour || local.Hour >= settings.EndHour)
            throw new DomainError("Fora da janela de publicações configurada.", 409);
        var midnight = TimeZoneInfo.ConvertTimeToUtc(DateTime.SpecifyKind(local.Date, DateTimeKind.Unspecified), zone);
        var dayStart = new DateTimeOffset(midnight).ToUnixTimeSeconds();
        var reservations = store.Publications.Where(x => x.ReleasedAt != null);
        if (await reservations.CountAsync(x => x.ReleasedAt >= now - 3600, ct) >= settings.PerHour ||
            await reservations.CountAsync(x => x.ReleasedAt >= dayStart, ct) >= settings.PerDay ||
            await reservations.AnyAsync(x => x.ReleasedAt > now - settings.IntervalMinutes * 60L, ct))
            throw new DomainError("Limite de publicações ou intervalo mínimo atingido.", 429);
    }

    private static string CanonicalTitle(string title) => new(title.Normalize(System.Text.NormalizationForm.FormD)
        .Where(char.IsLetterOrDigit).Select(char.ToUpperInvariant).ToArray());

    private async Task<Destination> GetDestination(int id, CancellationToken ct) =>
        await store.Destinations.FindAsync([id], ct) ?? throw new DomainError("Destino inexistente.", 404);

    private async Task<Publication> Get(long id, CancellationToken ct) =>
        await store.Publications.FindAsync([id], ct) ?? throw new DomainError("Publicação inexistente.", 404);
}

public sealed class TelegramWorker(IServiceScopeFactory scopes, ILogger<TelegramWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(30));
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try { await Run(stoppingToken); }
            catch (Exception error) when (!stoppingToken.IsCancellationRequested)
            {
                logger.LogError("Falha no ciclo de publicação no Telegram. Tipo {ErrorType}", error.GetType().Name);
            }
        }
    }

    private async Task Run(CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var services = scope.ServiceProvider;
        if (!services.GetRequiredService<IMessagingProvider>().Configured) return;
        var store = services.GetRequiredService<Store>();
        var settings = await store.Settings.AsNoTracking().SingleAsync(ct);
        if (settings.Paused) return;
        var now = Rules.Now();
        var due = await (from publication in store.Publications
                         join destination in store.Destinations on publication.DestinationId equals destination.Id
                         join offer in store.Offers on publication.OfferId equals offer.Id
                         where publication.State == "scheduled" && publication.ScheduledAt <= now
                            && destination.Active && destination.Authorized
                            && (destination.Url.StartsWith("@") || destination.Url.StartsWith("-"))
                            && offer.State == "approved" && publication.OfferRevision == offer.Revision
                            && (offer.Source != "manual" || offer.ObservedAt >= now - settings.ManualMaxMinutes * 60L)
                            && (offer.Source != OfferFeed.Source || offer.ObservedAt >= now - OfferFeed.MaxAgeSeconds)
                         orderby publication.ScheduledAt, publication.Id
                         select publication.Id).Take(20).ToArrayAsync(ct);
        foreach (var id in due)
        {
            await using var sendScope = scopes.CreateAsyncScope();
            try
            {
                await sendScope.ServiceProvider.GetRequiredService<PublicationService>().Release(id, ct);
                break;
            }
            catch (DomainError error) when (error.Status != 429)
            {
                logger.LogDebug("Envio {PublicationId} indisponível no ciclo do Telegram. {Reason}", id, error.Message);
            }
            catch (DomainError) { break; }
        }
    }
}

public sealed class DiscoveryWorker(IServiceScopeFactory scopes, ILogger<DiscoveryWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(60));
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try { await Run(stoppingToken); }
            catch (DomainError error) { logger.LogWarning("Captação interrompida. {Reason}", error.Message); }
            catch (Exception error) when (!stoppingToken.IsCancellationRequested)
            { logger.LogError(error, "Falha no ciclo de captação."); }
        }
    }

    private async Task Run(CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var search = services.GetRequiredService<OfferSearch>();
        if (search.Enabled)
        {
            await search.Run(ct);
            return;
        }
        var feed = services.GetRequiredService<OfferFeed>();
        if (feed.Enabled)
        {
            await feed.Run(ct);
            return;
        }
        if (!services.GetRequiredService<IMarketplaceProvider>().Configured) return;
        var store = services.GetRequiredService<Store>();
        var now = Rules.Now();
        var categoryIds = await store.Categories.AsNoTracking().Where(x => x.Active && x.SellerId != null)
            .OrderBy(x => x.Id).Select(x => x.Id).ToArrayAsync(ct);
        if (categoryIds.Length == 0) return;
        var snapshot = await store.Settings.AsNoTracking().SingleAsync(ct);
        if (snapshot.Mode != "semi" || snapshot.LastSearchAt > now - snapshot.SearchMinutes * 60L) return;
        var claimed = await store.Write(async () =>
        {
            var settings = await store.GetSettings(ct);
            if (settings.Mode != "semi" || settings.LastSearchAt > now - settings.SearchMinutes * 60L) return false;
            settings.LastSearchAt = now;
            return true;
        }, ct);
        if (!claimed) return;
        foreach (var categoryId in categoryIds)
        {
            await using var categoryScope = scopes.CreateAsyncScope();
            await categoryScope.ServiceProvider.GetRequiredService<Discovery>().Run(categoryId, ct);
        }
    }
}
