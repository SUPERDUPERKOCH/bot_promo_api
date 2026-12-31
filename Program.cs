using Microsoft.AspNetCore.DataProtection;

using System.Security.Claims;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

using Npgsql;
using Ofertas;

var builder = WebApplication.CreateBuilder(args);
if (builder.Configuration.GetValue<bool>("MercadoLivre:CallbackRelay"))
{
    await MercadoLivreOAuth.RunRelay(builder);
    return;
}
builder.Logging.ClearProviders();
if (builder.Environment.IsDevelopment()) builder.Logging.AddSimpleConsole();
else builder.Logging.AddJsonConsole();
// ASP.NET request-start logs can include the OAuth callback query string.
builder.Logging.AddFilter("Microsoft.AspNetCore.Hosting.Diagnostics", LogLevel.Warning);
var configuration = builder.Configuration;
if (builder.Environment.IsDevelopment() && configuration.GetValue<bool>("Supabase:LoadLocalConfig"))
    LocalSupabaseConfiguration.Load(configuration, builder.Environment.ContentRootPath);
var authProvider = configuration["Auth:Provider"] ?? "Local";
var supabase = authProvider switch
{
    "Supabase" => new SupabaseSettings(configuration),
    "Local" => null,
    _ => throw new InvalidOperationException("Use Auth__Provider=Local ou Supabase.")
};
var authIssuer = supabase?.ProjectUrl.AbsoluteUri ?? "local";

var dataPath = Path.GetFullPath(configuration["DataPath"] ?? Path.Combine(builder.Environment.ContentRootPath, "App_Data"));
Directory.CreateDirectory(dataPath);
var postgres = supabase?.ConnectionString ?? configuration.GetConnectionString("Postgres");
if (supabase is null && postgres is not null && configuration["Database:Password"] is { } dbPassword)
    postgres = new NpgsqlConnectionStringBuilder(postgres) { Password = dbPassword }.ConnectionString;
if (postgres is null && !builder.Environment.IsDevelopment())
    throw new InvalidOperationException("Configure ConnectionStrings__Postgres para executar em produção.");
builder.Services.AddDbContext<Store>(options =>
{
    if (postgres is null)
        options.UseSqlite(new SqliteConnectionStringBuilder { DataSource = Path.Combine(dataPath, "ofertas.db"), ForeignKeys = true }.ToString());
    else options.UseNpgsql(postgres, pg =>
    {
        if (supabase is not null) pg.MigrationsHistoryTable("__EFMigrationsHistory", SupabaseSettings.Schema);
    });
});

var user = configuration["Admin:Username"] ?? "admin";
var hasher = new PasswordHasher<string>();
string? passwordHash = null;
if (supabase is null)
{
    var password = configuration["Admin:Password"];
    if (string.IsNullOrWhiteSpace(password) || password.Length < 16)
        throw new InvalidOperationException("Defina Admin__Password com ao menos 16 caracteres.");
    passwordHash = hasher.HashPassword(user, password);
}
else
{
    builder.Services.AddSingleton(supabase);
    builder.Services.AddHttpClient<SupabaseAuth>(http =>
    {
        http.BaseAddress = supabase.ProjectUrl;
        http.Timeout = TimeSpan.FromSeconds(10);
    }).ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false });
}
builder.Services.AddDataProtection().PersistKeysToFileSystem(new DirectoryInfo(Path.Combine(dataPath, "keys")))
    .SetApplicationName("OfertasFitness");
builder.Services.AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme).AddCookie(options =>
{
    options.Cookie.Name = "ofertas.session";
    options.Cookie.HttpOnly = true;
    options.Cookie.SameSite = SameSiteMode.Strict;
    options.Cookie.SecurePolicy = configuration.GetValue<bool>("Admin:AllowHttp") || builder.Environment.IsDevelopment()
        ? CookieSecurePolicy.SameAsRequest : CookieSecurePolicy.Always;
    options.ExpireTimeSpan = TimeSpan.FromHours(8);
    options.SlidingExpiration = false;
    options.Events.OnValidatePrincipal = async context =>
    {
        var issuer = context.Principal?.FindFirstValue("ofertas_auth");
        if ((issuer ?? "local") == authIssuer &&
            (supabase is null || context.Principal?.FindFirstValue(ClaimTypes.NameIdentifier) == supabase.AdminId.ToString()))
            return;

        context.RejectPrincipal();
        await context.HttpContext.SignOutAsync();
    };
    options.Events.OnRedirectToLogin = ctx => ctx.Request.Path == MercadoLivreOAuth.StartPath
        ? MercadoLivreOAuth.Failure(ctx.HttpContext, 401, "Entre no painel para conectar sua conta do Mercado Livre.").ExecuteAsync(ctx.HttpContext)
        : Results.Unauthorized().ExecuteAsync(ctx.HttpContext);
    options.Events.OnRedirectToAccessDenied = ctx => ctx.Request.Path == MercadoLivreOAuth.StartPath
        ? MercadoLivreOAuth.Failure(ctx.HttpContext, 403, "Use uma conta administrativa para iniciar a autorização.").ExecuteAsync(ctx.HttpContext)
        : Results.StatusCode(403).ExecuteAsync(ctx.HttpContext);
});
builder.Services.AddAuthorization(options => options.AddPolicy("admin", policy => policy.RequireRole("admin")));
builder.Services.AddRateLimiter(options =>
{
    options.RejectionStatusCode = 429;
    options.AddPolicy("login", _ => RateLimitPartition.GetFixedWindowLimiter("admin-login", _ => new()
    {
        PermitLimit = 8, Window = TimeSpan.FromMinutes(1), QueueLimit = 0
    }));
    options.AddPolicy("admin-api", _ => RateLimitPartition.GetFixedWindowLimiter("admin", _ => new()
    {
        PermitLimit = 120, Window = TimeSpan.FromMinutes(1), QueueLimit = 0
    }));
});
builder.Services.AddHttpClient<IMarketplaceProvider, MercadoLivre>(http =>
{
    http.BaseAddress = new Uri("https://api.mercadolibre.com/");
    http.Timeout = TimeSpan.FromSeconds(8);
}).ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false });
builder.Services.AddHttpClient("mercado-livre-oauth", http => http.Timeout = TimeSpan.FromSeconds(10))
    .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false });
builder.Services.AddHttpClient<OfferFeed>(http =>
{
    http.Timeout = TimeSpan.FromSeconds(15);
    http.MaxResponseContentBufferSize = 1_048_576;
}).ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false })
    .RemoveAllLoggers();
builder.Services.AddHttpClient<OfferSearch>(http =>
{
    http.Timeout = TimeSpan.FromSeconds(20);
    http.MaxResponseContentBufferSize = 1_048_576;
}).ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false })
    .RemoveAllLoggers();
builder.Services.AddHttpClient<IMessagingProvider, Telegram>(http =>
{
    http.BaseAddress = new Uri("https://api.telegram.org/");
    http.Timeout = TimeSpan.FromSeconds(25);
    http.DefaultRequestHeaders.UserAgent.ParseAdd("PulsoOfertas/1.0");
    http.DefaultRequestHeaders.Accept.ParseAdd("application/json");
}).ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler
{
    AllowAutoRedirect = false,
    UseProxy = configuration.GetValue("Telegram:UseProxy", true),
    // On Windows, Telegram's endpoint times out with the default TLS negotiation.
    SslProtocols = OperatingSystem.IsWindows()
        ? System.Security.Authentication.SslProtocols.Tls12
        : System.Security.Authentication.SslProtocols.None
})
    .RemoveAllLoggers();
builder.Services.AddSingleton<IAffiliateLinkProvider, PortalAffiliateLinkProvider>();
builder.Services.AddScoped<PublicationService>();
builder.Services.AddScoped<Discovery>();
builder.Services.AddHostedService<DiscoveryWorker>();
builder.Services.AddHostedService<TelegramWorker>();
builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen();

var app = builder.Build();
await using (var scope = app.Services.CreateAsyncScope())
{
    var store = scope.ServiceProvider.GetRequiredService<Store>();
    if (supabase is not null)
    {
        if (configuration.GetValue("Supabase:ApplyMigrations", true))
            await SupabaseDatabase.Migrate(store);
        else if ((await store.Database.GetPendingMigrationsAsync()).Any())
            throw new InvalidOperationException("Aplique as migrações pendentes do Pulso Ofertas no Supabase antes de iniciar a API.");
    }
    else if (store.Database.IsNpgsql()) await store.Database.MigrateAsync();
    else await store.Database.EnsureCreatedAsync();
}

app.Use(async (context, next) =>
{
    context.Response.Headers["X-Content-Type-Options"] = "nosniff";
    context.Response.Headers["Referrer-Policy"] = "no-referrer";
    if (!context.Request.Path.StartsWithSegments("/swagger"))
        context.Response.Headers["Content-Security-Policy"] =
            "default-src 'self'; img-src 'self' https://*.mlstatic.com; style-src 'self' 'unsafe-inline'; base-uri 'self'; frame-ancestors 'none'; form-action 'self'";
    try { await next(); }
    catch (DomainError error)
    {
        await Results.Problem(detail: error.Message, statusCode: error.Status).ExecuteAsync(context);
    }
    catch (BadHttpRequestException error)
    {
        await Results.Problem(detail: "Dados da solicitação inválidos.", statusCode: error.StatusCode).ExecuteAsync(context);
    }
    catch (Exception error) when (error is DbUpdateException or PostgresException or SqliteException)
    {
        app.Logger.LogWarning("Falha no banco durante {Path}. Tipo {ErrorType}", context.Request.Path, error.GetType().Name);
        await Results.Problem(detail: "Não foi possível salvar a operação. Verifique o estado atual e tente novamente.", statusCode: 409).ExecuteAsync(context);
    }
    catch (Exception error) when (!context.Response.HasStarted && !context.RequestAborted.IsCancellationRequested)
    {
        app.Logger.LogError("Erro em {Path}. Tipo {ErrorType}", context.Request.Path, error.GetType().Name);
        await Results.Problem(detail: "Falha interna. Consulte os logs da aplicação.", statusCode: 500).ExecuteAsync(context);
    }
});
app.UseRateLimiter();
app.UseAuthentication();
app.UseAuthorization();
app.Use(async (context, next) =>
{
    if (context.Request.Path.StartsWithSegments("/api"))
    {
        context.Response.Headers.CacheControl = "no-store";
        if (!HttpMethods.IsGet(context.Request.Method) && !HttpMethods.IsHead(context.Request.Method) &&
            (!context.Request.Headers.TryGetValue("X-Ofertas-Request", out var value) || value != "1"))
        {
            await Results.Problem(detail: "Cabeçalho obrigatório ausente.", statusCode: 403).ExecuteAsync(context);
            return;
        }
    }
    await next();
});
if (app.Environment.IsDevelopment())
{
    app.UseSwagger();
    app.UseSwaggerUI(options => options.UseRequestInterceptor(
        "(request) => { request.headers['X-Ofertas-Request'] = '1'; return request; }"));
}


app.MapGet("/health", async (Store db, CancellationToken ct) =>
    await db.Database.CanConnectAsync(ct) ? Results.Ok(new { status = "ok" }) : Results.StatusCode(503));
app.MapPost("/api/login", async (Login input, HttpContext ctx) =>
{
    string username;
    var properties = new AuthenticationProperties();
    if (supabase is not null)
    {
        var auth = ctx.RequestServices.GetRequiredService<SupabaseAuth>();
        var session = await auth.SignIn(input.Username, input.Password, ctx.RequestAborted);
        if (session is null) return Denied();
        username = session.Value.Email;
        properties.ExpiresUtc = session.Value.ExpiresAt;
    }
    else
    {
        var valid = hasher.VerifyHashedPassword(user, passwordHash!, input.Password ?? "") != PasswordVerificationResult.Failed;
        if (!valid || !string.Equals(user, input.Username, StringComparison.Ordinal)) return Denied();
        username = user;
    }

    var identity = new ClaimsIdentity([
        new Claim(ClaimTypes.Name, username), new Claim(ClaimTypes.Role, "admin"),
        new Claim("ofertas_auth", authIssuer), new Claim(ClaimTypes.NameIdentifier, supabase?.AdminId.ToString() ?? user)
    ], CookieAuthenticationDefaults.AuthenticationScheme);
    await ctx.SignInAsync(new ClaimsPrincipal(identity), properties);
    return Results.Ok(new { username });

    static IResult Denied() => Results.Problem(detail: "Credenciais inválidas ou conta sem acesso administrativo.", statusCode: 401);
}).RequireRateLimiting("login");
var api = app.MapGroup("/api").RequireAuthorization("admin").RequireRateLimiting("admin-api");
api.MapGet("/session", (ClaimsPrincipal identity) => Results.Ok(new { username = identity.Identity?.Name }));
api.MapPost("/logout", async (HttpContext ctx) => { await ctx.SignOutAsync(); return Results.NoContent(); });
AdminApi.Map(api);
MercadoLivreOAuth.Map(app, api);
app.MapFallback("/api/{**path}", () => Results.NotFound());
if (app.Environment.WebRootFileProvider.GetFileInfo("index.html").Exists)
{
    app.UseDefaultFiles();
    app.UseStaticFiles();
    app.MapFallbackToFile("index.html");
}
await app.RunAsync();

public sealed record Login(string? Username, string? Password);
