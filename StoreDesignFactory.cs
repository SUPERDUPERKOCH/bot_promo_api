using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;

namespace Ofertas;

public sealed class StoreDesignFactory : IDesignTimeDbContextFactory<Store>
{
    public Store CreateDbContext(string[] args)
    {
        var options = new DbContextOptionsBuilder<Store>()
            .UseNpgsql("Host=localhost;Database=ofertas;Username=ofertas").Options;
        return new Store(options, new ConfigurationBuilder().Build());
    }
}
