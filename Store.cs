using Microsoft.EntityFrameworkCore;

namespace Ofertas;

public sealed class Store(DbContextOptions<Store> options, IConfiguration configuration) : DbContext(options)
{
    public DbSet<Category> Categories => Set<Category>();
    public DbSet<Offer> Offers => Set<Offer>();
    public DbSet<PriceObservation> Prices => Set<PriceObservation>();
    public DbSet<Destination> Destinations => Set<Destination>();
    public DbSet<Publication> Publications => Set<Publication>();
    public DbSet<Settings> Settings => Set<Settings>();
    public DbSet<Audit> Audits => Set<Audit>();

    protected override void OnModelCreating(ModelBuilder model)
    {
        model.Entity<Offer>().HasOne<Category>().WithMany().HasForeignKey(x => x.CategoryId).OnDelete(DeleteBehavior.Restrict);
        model.Entity<Destination>().HasOne<Category>().WithMany().HasForeignKey(x => x.CategoryId).OnDelete(DeleteBehavior.Restrict);
        model.Entity<PriceObservation>().HasOne<Offer>().WithMany().HasForeignKey(x => x.OfferId);
        model.Entity<PriceObservation>().HasIndex(x => new { x.OfferId, x.ObservedAt });
        model.Entity<Publication>().HasOne<Offer>().WithMany().HasForeignKey(x => x.OfferId).OnDelete(DeleteBehavior.Restrict);
        model.Entity<Publication>().HasOne<Destination>().WithMany().HasForeignKey(x => x.DestinationId).OnDelete(DeleteBehavior.Restrict);
        model.Entity<Publication>().HasIndex(x => new { x.State, x.ScheduledAt });
        model.Entity<Publication>().HasIndex(x => new { x.DestinationId, x.ProductKey, x.ReleasedAt });
        model.Entity<Destination>().HasIndex(x => x.Url).IsUnique();
        model.Entity<Settings>().HasData(new Settings());
        var categories = new (string Name, string Keywords)[]
        {
            ("Whey protein", "whey, proteína do soro"), ("Creatina", "creatina"),
            ("Pré-treinos", "pré-treino, pré treino"), ("Suplementos alimentares", "suplemento, caseína, glutamina"),
            ("Tênis de corrida", "tênis corrida, tênis running"),
            ("Relógios esportivos", "relógio esportivo, smartwatch, gps esportivo"),
            ("Roupas de academia", "academia, legging, camiseta treino"),
            ("Equipamentos de musculação", "musculação, banco supino, barra olímpica"),
            ("Halteres e anilhas", "halter, anilha, dumbbell"),
            ("Acessórios de corrida", "corrida, porta celular corrida, pochete corrida"),
            ("Garrafas e coqueteleiras", "coqueteleira, shaker, garrafa esportiva"),
            ("Mochilas esportivas", "mochila esportiva, mochila academia"),
            ("Equipamentos para treinar em casa", "treino em casa, elástico, colchonete"),
            ("Fones de ouvido esportivos", "fone esportivo, fone corrida")
        };
        model.Entity<Category>().HasData(categories.Select((category, index) => new Category
        {
            Id = index + 1, Name = category.Name, Keywords = category.Keywords
        }));
    }

    public void Log(string action, string detail) =>
        Audits.Add(new Audit { At = Rules.Now(), Action = action, Detail = detail });

    public async Task<T> Write<T>(Func<Task<T>> change, CancellationToken ct)
    {
        await using var tx = await Database.BeginTransactionAsync(ct);
        // All writes take the singleton row first, serializing queue and destination changes.
        await Settings.Where(x => x.Id == 1).ExecuteUpdateAsync(
            setters => setters.SetProperty(x => x.WriteSequence, x => x.WriteSequence + 1), ct);
        var result = await change();
        await SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return result;
    }

    public async Task<decimal[]> PreviousPrices(Offer offer, CancellationToken ct) => await Prices
        .Where(x => x.OfferId == offer.Id && x.ObservedAt < offer.ObservedAt)
        .OrderByDescending(x => x.ObservedAt).Take(30).Select(x => x.Price).ToArrayAsync(ct);

    public async Task<Offer> GetOffer(string id, CancellationToken ct) =>
        await Offers.FindAsync([id], ct) ?? throw new DomainError("Oferta inexistente.", 404);

    public async Task<Category> GetCategory(int id, CancellationToken ct) =>
        await Categories.FindAsync([id], ct) ?? throw new DomainError("Categoria inexistente.", 404);

    public async Task<Settings> GetSettings(CancellationToken ct) => await Settings.SingleAsync(ct);

    public async Task<Offer> Observe(Offer incoming, int categoryId, bool keepCategory, CancellationToken ct)
    {
        var category = await GetCategory(categoryId, ct);
        if (!category.Active) throw new DomainError("Categoria inativa.");
        var offer = await Offers.FindAsync([incoming.Id], ct);
        if (offer is not null && offer.ObservedAt > incoming.ObservedAt) return offer;
        var changed = offer is null || offer.Price != incoming.Price || offer.Previous != incoming.Previous
            || offer.Available != incoming.Available || offer.Title != incoming.Title || offer.Source != incoming.Source
            || offer.Url != incoming.Url || offer.Image != incoming.Image || offer.Brand != incoming.Brand
            || offer.SellerId != incoming.SellerId || offer.CatalogId != incoming.CatalogId || offer.Rating != incoming.Rating
            || (!keepCategory && offer.CategoryId != categoryId);
        if (offer is null)
        {
            offer = new Offer { Id = incoming.Id, CreatedAt = Rules.Now(), CategoryId = categoryId };
            Offers.Add(offer);
        }
        if (changed)
        {
            if (offer.Url.Length > 0 && offer.Url != incoming.Url) offer.AffiliateUrl = null;
            offer.Revision++;
            offer.State = "pending";
        }
        offer.Title = incoming.Title;
        offer.Url = incoming.Url;
        offer.Image = incoming.Image;
        offer.Price = incoming.Price;
        offer.Previous = incoming.Previous;
        offer.Available = incoming.Available;
        offer.Source = incoming.Source;
        offer.Brand = incoming.Brand;
        offer.SellerId = incoming.SellerId;
        offer.CatalogId = incoming.CatalogId;
        offer.Rating = incoming.Rating;
        offer.ObservedAt = incoming.ObservedAt;
        if (!keepCategory) offer.CategoryId = categoryId;
        var latest = await Prices.Where(x => x.OfferId == offer.Id)
            .OrderByDescending(x => x.ObservedAt).FirstOrDefaultAsync(ct);
        if ((offer.Source == "manual" || configuration.GetValue<bool>("MercadoLivre:StorePriceHistory")) &&
            (latest is null || latest.Price != offer.Price || latest.Previous != offer.Previous || latest.ObservedAt <= offer.ObservedAt - 3600))
            Prices.Add(new PriceObservation { OfferId = offer.Id, Price = offer.Price, Previous = offer.Previous, ObservedAt = offer.ObservedAt });
        return offer;
    }
}
