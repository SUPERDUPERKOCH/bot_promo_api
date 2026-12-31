using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.WebUtilities;

namespace Ofertas;

internal static class MercadoLivreOAuth
{
    private const string CallbackPath = "/api/mercado-livre/oauth/callback";
    internal const string StartPath = "/api/mercado-livre/oauth/start";
    private const string CookieName = "__Host-ofertas-ml-oauth";
    private static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(10);

    public static Task RunRelay(WebApplicationBuilder builder)
    {
        builder.Logging.AddFilter("Microsoft.AspNetCore.Hosting.Diagnostics", LogLevel.Warning);
        builder.WebHost.ConfigureKestrel(options => options.ListenLocalhost(53918));
        var relay = builder.Build();
        relay.MapGet(CallbackPath, (HttpContext context) =>
        {
            PrepareResponse(context);
            var query = context.Request.Query;
            if (query["state"].Count != 1 || query["state"].ToString().Length != 43)
                return Failure(context, 400, "A autorização não foi iniciada ou expirou.", relay: true);

            var code = query["code"].ToString();
            var error = query["error"].ToString();
            if ((query["code"].Count != 1 || string.IsNullOrWhiteSpace(code)) &&
                (query["error"].Count != 1 || string.IsNullOrWhiteSpace(error)))
                return Failure(context, 400, "O Mercado Livre não retornou o código de autorização.", relay: true);

            var parameters = new Dictionary<string, string?> { ["state"] = query["state"].ToString() };
            if (query["error"].Count == 1 && !string.IsNullOrWhiteSpace(error))
                parameters["error"] = "authorization_denied";
            else
                parameters["code"] = code;

            return Results.Redirect(QueryHelpers.AddQueryString("https://localhost:7031" + CallbackPath, parameters));
        });
        return relay.RunAsync();
    }

    public static void Map(WebApplication app, RouteGroupBuilder adminApi)
    {
        adminApi.MapGet("/mercado-livre/oauth/start", (
            HttpContext context, IConfiguration config, IDataProtectionProvider protection) =>
        {
            PrepareResponse(context);
            if (!context.Request.IsHttps || !TryConfigure(config, out var clientId, out _, out var redirectUri))
                return Failure(context, 503, "Confira as credenciais da integração e acesse o painel por HTTPS.");

            var state = RandomValue();
            var verifier = RandomValue();
            var payload = Protector(protection).Protect(state + "." + verifier, Lifetime);
            context.Response.Cookies.Append(CookieName, payload, CookieSettings());
            return Results.Redirect(QueryHelpers.AddQueryString("https://auth.mercadolivre.com.br/authorization",
                new Dictionary<string, string?>
                {
                    ["response_type"] = "code",
                    ["client_id"] = clientId,
                    ["redirect_uri"] = redirectUri,
                    ["state"] = state,
                    ["code_challenge"] = WebEncoders.Base64UrlEncode(SHA256.HashData(Encoding.ASCII.GetBytes(verifier))),
                    ["code_challenge_method"] = "S256"
                }));
        });

        app.MapGet(CallbackPath, Callback).AllowAnonymous().RequireRateLimiting("admin-api");
    }

    private static async Task<IResult> Callback(HttpContext context, IConfiguration config,
        IDataProtectionProvider protection, IHttpClientFactory clients, CancellationToken ct)
    {
        PrepareResponse(context);
        if (!context.Request.IsHttps)
            return Failure(context, 400, "Abra o painel por HTTPS e reinicie a autorização.");

        var query = context.Request.Query;
        if (query["state"].Count != 1 || !context.Request.Cookies.TryGetValue(CookieName, out var payload))
            return Failure(context, 400, "Inicie a autorização novamente no painel administrativo.");

        string[] flow;
        try
        {
            flow = Protector(protection).Unprotect(payload).Split('.', 2);
        }
        catch (CryptographicException)
        {
            return Failure(context, 400, "A autorização expirou ou é inválida. Inicie novamente pelo painel.");
        }

        if (flow.Length != 2 || !CryptographicOperations.FixedTimeEquals(
            Encoding.UTF8.GetBytes(flow[0]), Encoding.UTF8.GetBytes(query["state"].ToString())))
            return Failure(context, 400, "O retorno não corresponde à autorização iniciada. Inicie novamente pelo painel.");

        var cookie = CookieSettings();
        cookie.MaxAge = null;
        context.Response.Cookies.Delete(CookieName, cookie);
        if (query.ContainsKey("error"))
            return Failure(context, 400, "O Mercado Livre não concedeu a autorização. Você pode iniciá-la novamente pelo painel.");
        if (query["code"].Count != 1 || string.IsNullOrWhiteSpace(query["code"].ToString()))
            return Failure(context, 400, "O Mercado Livre não retornou um código de autorização.");
        if (!TryConfigure(config, out var clientId, out var secret, out var redirectUri))
            return Failure(context, 503, "As credenciais do Mercado Livre estão indisponíveis.");

        using var body = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["grant_type"] = "authorization_code",
            ["client_id"] = clientId,
            ["client_secret"] = secret,
            ["code"] = query["code"].ToString(),
            ["redirect_uri"] = redirectUri,
            ["code_verifier"] = flow[1]
        });
        try
        {
            using var client = clients.CreateClient("mercado-livre-oauth");
            using var response = await client.PostAsync("https://api.mercadolibre.com/oauth/token", body, ct);
            if (response.IsSuccessStatusCode)
            {
                var token = await response.Content.ReadFromJsonAsync<JsonElement>(cancellationToken: ct);
                if (token.ValueKind == JsonValueKind.Object &&
                    token.TryGetProperty("access_token", out var accessToken) &&
                    accessToken.ValueKind == JsonValueKind.String &&
                    !string.IsNullOrWhiteSpace(accessToken.GetString()))
                    return Results.Text("Autorização validada. O token desta prova de conexão não foi armazenado.");
            }
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException ||
                                   ex is OperationCanceledException && !ct.IsCancellationRequested)
        {
            return Failure(context, 502, "Não foi possível validar o retorno do Mercado Livre. Tente novamente pelo painel.");
        }
        return Failure(context, 502, "O Mercado Livre não retornou uma autorização válida. Tente novamente pelo painel.");
    }

    internal static IResult Failure(HttpContext context, int status, string message, bool relay = false)
    {
        PrepareResponse(context);
        context.Response.Headers["Content-Security-Policy"] = "default-src 'none'; style-src 'unsafe-inline'; base-uri 'none'; frame-ancestors 'none'";
        var panel = relay ? "https://localhost:7031/" : "/";
        return Results.Content($$"""
            <!doctype html>
            <html lang="pt-BR">
            <meta charset="utf-8">
            <meta name="viewport" content="width=device-width, initial-scale=1">
            <title>Autorização do Mercado Livre · Pulso Ofertas</title>
            <style>
              body { margin:0; min-height:100vh; display:grid; place-items:center; background:#f0f5ee; color:#192d24; font:1rem system-ui,sans-serif; }
              main { box-sizing:border-box; width:min( calc(100% - 2rem), 30rem ); padding:2rem; background:#fff; border:1px solid #d5e1d5; border-radius:1rem; }
              h1 { font-size:1.6rem; }
              a { display:inline-block; margin-top:1rem; padding:.65rem 1rem; border-radius:.5rem; color:#142517; background:#c8f59d; font-weight:650; }
            </style>
            <main>
              <p>Pulso Ofertas</p>
              <h1>Não foi possível conectar ao Mercado Livre</h1>
              <p>{{HtmlEncoder.Default.Encode(message)}}</p>
              <a href="{{panel}}">Voltar ao painel</a>
            </main>
            </html>
            """, "text/html", Encoding.UTF8, status);
    }

    private static bool TryConfigure(IConfiguration config, out string clientId, out string secret, out string redirectUri)
    {
        clientId = config["MercadoLivre:ClientId"] ?? "";
        secret = config["MercadoLivre:ClientSecret"] ?? "";
        redirectUri = config["MercadoLivre:RedirectUri"] ?? "https://localhost:7031" + CallbackPath;
        return !string.IsNullOrWhiteSpace(clientId) && !string.IsNullOrWhiteSpace(secret) &&
            Uri.TryCreate(redirectUri, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps &&
            uri.AbsolutePath == CallbackPath && uri.Query == "" && uri.Fragment == "" && uri.UserInfo == "";
    }

    private static string RandomValue() => WebEncoders.Base64UrlEncode(RandomNumberGenerator.GetBytes(32));

    private static ITimeLimitedDataProtector Protector(IDataProtectionProvider provider) =>
        provider.CreateProtector("MercadoLivre.OAuth.Correlation.v1").ToTimeLimitedDataProtector();

    private static CookieOptions CookieSettings() => new()
    {
        Path = "/", Secure = true, HttpOnly = true, SameSite = SameSiteMode.Lax, MaxAge = Lifetime
    };

    private static void PrepareResponse(HttpContext context)
    {
        context.Response.Headers.CacheControl = "no-store";
        context.Response.Headers["Referrer-Policy"] = "no-referrer";
    }
}
