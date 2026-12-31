namespace Ofertas;

internal static class LocalSupabaseConfiguration
{
    public static void Load(ConfigurationManager configuration, string contentRoot)
    {
        var projectRoot = Path.GetFullPath(Path.Combine(contentRoot, ".."));
        var configFile = Path.Combine(projectRoot, ".env.supabase");
        if (!File.Exists(configFile))
            throw new InvalidOperationException("Crie .env.supabase na raiz do projeto usando .env.supabase.example.");

        var values = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        foreach (var rawLine in File.ReadLines(configFile))
        {
            var line = rawLine.Trim();
            var separator = line.IndexOf('=');
            if (separator <= 0 || line.StartsWith('#')) continue;

            var key = line[..separator].Trim().Replace("__", ":", StringComparison.Ordinal);
            if (!(key.StartsWith("Supabase:", StringComparison.OrdinalIgnoreCase) ||
                key.StartsWith("Admin:", StringComparison.OrdinalIgnoreCase) ||
                key.StartsWith("MercadoLivre:", StringComparison.OrdinalIgnoreCase) ||
                key.StartsWith("OfferFeed:", StringComparison.OrdinalIgnoreCase) ||
                key.StartsWith("OfferSearch:", StringComparison.OrdinalIgnoreCase) ||
                key.StartsWith("Telegram:", StringComparison.OrdinalIgnoreCase)) ||
                configuration[key] is not null)
                continue;

            var value = line[(separator + 1)..].Trim();
            if (value.Length >= 2 && value[0] is ('\'' or '"') && value[^1] == value[0])
                value = value[1..^1];
            values[key] = value;
        }

        const string certificateKey = "Supabase:DbRootCertificate";
        if (configuration[certificateKey] is null)
        {
            var certificate = values.GetValueOrDefault(certificateKey);
            var localPath = string.IsNullOrWhiteSpace(certificate) || certificate == "/run/supabase/ca.crt"
                ? ".local/supabase/ca.crt"
                : certificate;
            values[certificateKey] = Path.GetFullPath(localPath, projectRoot);
            if (!File.Exists(values[certificateKey]))
                throw new InvalidOperationException("Salve o certificado do Supabase em .local/supabase/ca.crt ou ajuste Supabase__DbRootCertificate.");
        }

        configuration.AddInMemoryCollection(values);
    }
}
