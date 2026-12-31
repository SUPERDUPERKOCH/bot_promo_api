using Microsoft.EntityFrameworkCore;

namespace Ofertas;

public static class SupabaseDatabase
{
    public static async Task Migrate(Store store, CancellationToken ct = default)
    {
        await store.Database.OpenConnectionAsync(ct);
        try
        {
            await store.Database.ExecuteSqlRawAsync("SELECT pg_advisory_lock(hashtext('pulso_ofertas_migrations'))", ct);
            try
            {
                await store.Database.ExecuteSqlRawAsync("""
                    DO $$
                    BEGIN
                        IF NOT EXISTS (SELECT 1 FROM pg_catalog.pg_namespace WHERE nspname = 'pulso_ofertas') THEN
                            CREATE SCHEMA pulso_ofertas;
                        END IF;
                    END $$;
                    """, ct);
                await store.Database.MigrateAsync(ct);
            }
            finally
            {
                await store.Database.ExecuteSqlRawAsync("SELECT pg_advisory_unlock(hashtext('pulso_ofertas_migrations'))");
            }
        }
        finally
        {
            await store.Database.CloseConnectionAsync();
        }
    }
}
