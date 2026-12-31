using System.Net;
using System.Text.Json;
using System.Text.Json.Serialization;
using Npgsql;

namespace Ofertas;

public sealed class SupabaseSettings
{
    public const string Schema = "pulso_ofertas";
    public Uri ProjectUrl { get; }
    public string PublishableKey { get; }
    public Guid AdminId { get; }
    public string ConnectionString { get; }

    public SupabaseSettings(IConfiguration config)
    {
        var url = config["Supabase:Url"];
        if (!Rules.SafeUrl(url, host => host.EndsWith(".supabase.co", StringComparison.Ordinal)) ||
            !Uri.TryCreate(url, UriKind.Absolute, out var project) ||
            project.PathAndQuery != "/" || project.Fragment.Length != 0)
            throw new InvalidOperationException("Configure Supabase__Url com a URL HTTPS do projeto.");
        ProjectUrl = project;
        var reference = project.Host[..^".supabase.co".Length];
        if (reference.Contains('.')) throw new InvalidOperationException("URL do projeto Supabase inválida.");
        PublishableKey = config["Supabase:PublishableKey"]?.Trim() ?? "";
        if (!PublishableKey.StartsWith("sb_publishable_", StringComparison.Ordinal) || PublishableKey.Any(char.IsWhiteSpace))
            throw new InvalidOperationException("Configure Supabase__PublishableKey com a chave publicável sb_publishable_ do projeto.");
        if (!Guid.TryParse(config["Supabase:AdminUserId"], out var admin) || admin == Guid.Empty)
            throw new InvalidOperationException("Configure Supabase__AdminUserId com o UUID em Authentication → Users.");
        AdminId = admin;

        var directHost = $"db.{project.Host}";
        var host = config["Supabase:DbHost"]?.Trim();
        host = string.IsNullOrEmpty(host) ? directHost : host;
        var direct = string.Equals(host, directHost, StringComparison.OrdinalIgnoreCase);
        if (!direct && (Uri.CheckHostName(host) != UriHostNameType.Dns || !host.EndsWith(".pooler.supabase.com", StringComparison.OrdinalIgnoreCase)))
            throw new InvalidOperationException("Use o hostname da conexão direta ou do Session pooler do Supabase.");
        var password = config["Supabase:DbPassword"];
        if (string.IsNullOrEmpty(password))
            throw new InvalidOperationException("Configure Supabase__DbPassword com a senha do banco.");
        var role = config["Supabase:DbRole"]?.Trim();
        role = string.IsNullOrEmpty(role) ? "postgres" : role;
        if (!role.All(c => char.IsAsciiLetterOrDigit(c) || c == '_'))
            throw new InvalidOperationException("Informe em Supabase__DbRole somente o nome da role, sem o sufixo do projeto.");
        ConnectionString = new NpgsqlConnectionStringBuilder
        {
            Host = host, Port = 5432, Database = "postgres", Username = direct ? role : $"{role}.{reference}",
            Password = password, SslMode = SslMode.VerifyFull, RootCertificate = config["Supabase:DbRootCertificate"],
            SearchPath = Schema, MaxPoolSize = 10, Timeout = 10
        }.ConnectionString;
    }
}

public sealed class SupabaseAuth(HttpClient http, SupabaseSettings settings)
{
    public async Task<(string Email, DateTimeOffset ExpiresAt)?> SignIn(string? email, string? password, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(email) || email.Length > 254 || !email.Contains('@') ||
            string.IsNullOrEmpty(password) || password.Length > 1024) return null;

        var started = DateTimeOffset.UtcNow;
        using var request = new HttpRequestMessage(HttpMethod.Post, "auth/v1/token?grant_type=password")
        {
            Content = JsonContent.Create(new { email = email.Trim(), password })
        };
        request.Headers.Add("apikey", settings.PublishableKey);
        try
        {
            using var response = await http.SendAsync(request, ct);
            if (response.StatusCode == HttpStatusCode.TooManyRequests)
                throw new DomainError("O Supabase limitou as tentativas. Aguarde antes de tentar novamente.", 429);
            if (response.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.UnprocessableEntity)
                return null;
            if (!response.IsSuccessStatusCode)
                throw new DomainError("O Supabase Auth está indisponível ou a chave do projeto está incorreta.", 502);
            var session = await response.Content.ReadFromJsonAsync<SupabaseSession>(cancellationToken: ct);
            if (session is not { ExpiresIn: > 0, User: { } user } ||
                user.Id != settings.AdminId || user.EmailConfirmedAt is null || string.IsNullOrWhiteSpace(user.Email))
                return null;
            if (user.Factors?.Any(factor => factor.Status == "verified") == true)
                throw new DomainError("Esta conta exige MFA. O painel precisa de uma etapa de segundo fator para autenticar essa conta.", 403);
            var expires = started.AddSeconds(Math.Min(session.ExpiresIn, 3600));
            return expires > DateTimeOffset.UtcNow ? (user.Email, expires) : null;
        }
        catch (Exception error) when (error is HttpRequestException or JsonException ||
            error is OperationCanceledException && !ct.IsCancellationRequested)
        {
            throw new DomainError("Falha de comunicação com o Supabase Auth.", 502);
        }
    }

    private sealed record SupabaseSession([property: JsonPropertyName("expires_in")] int ExpiresIn, SupabaseUser? User);
    private sealed record SupabaseUser(Guid Id, string? Email,
        [property: JsonPropertyName("email_confirmed_at")] DateTimeOffset? EmailConfirmedAt, SupabaseFactor[]? Factors);
    private sealed record SupabaseFactor(string? Status);
}
