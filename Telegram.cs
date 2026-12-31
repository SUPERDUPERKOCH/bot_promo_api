using System.Globalization;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Ofertas;

public interface IMessagingProvider
{
    string Name { get; }
    bool Configured { get; }
    Task<TelegramDelivery> Send(string destination, string message, CancellationToken ct);
}

public sealed record TelegramDelivery(string State, string Note, int RetryAfter = 0);

public sealed partial class Telegram(HttpClient http, IConfiguration configuration, ILogger<Telegram> logger) : IMessagingProvider
{
    private readonly string token = configuration["Telegram:BotToken"]?.Trim() ?? "";
    public string Name => "Telegram";
    public bool Configured => BotToken().IsMatch(token);

    public static string? ChatId(string? value)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length > 150) return null;
        value = value.Trim().TrimEnd('/');
        const string prefix = "https://t.me/";
        if (value.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            value = "@" + value[prefix.Length..];
        if (Username().IsMatch(value)) return value.ToLowerInvariant();
        return long.TryParse(value, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var id) && id < 0
            ? id.ToString(CultureInfo.InvariantCulture) : null;
    }

    public async Task<TelegramDelivery> Send(string destination, string message, CancellationToken ct)
    {
        try
        {
            object chatId = long.TryParse(destination, CultureInfo.InvariantCulture, out var number)
                ? number : destination;
            var payload = JsonSerializer.Serialize(new { chat_id = chatId, text = message });
            using var content = new StringContent(payload, Encoding.UTF8, "application/json");
            using var response = await http.PostAsync($"/bot{token}/sendMessage", content, ct);
            var result = await response.Content.ReadFromJsonAsync<JsonElement>(cancellationToken: ct);
            if (response.IsSuccessStatusCode && result.TryGetProperty("ok", out var ok) &&
                ok.ValueKind == JsonValueKind.True && result.TryGetProperty("result", out var sent) &&
                sent.TryGetProperty("message_id", out var id) && id.TryGetInt64(out var messageId))
                return new("published", $"Telegram confirmou a mensagem {messageId}.");

            var status = (int)response.StatusCode;
            if (status == 429)
            {
                var delay = result.TryGetProperty("parameters", out var parameters) &&
                    parameters.TryGetProperty("retry_after", out var retry) && retry.TryGetInt32(out var seconds)
                    ? Math.Max(1, seconds) : 60;
                return new("scheduled", "Limite do Telegram atingido. Nova tentativa agendada.", delay);
            }
            if (status is >= 400 and < 500 && result.TryGetProperty("ok", out var rejected) && rejected.ValueKind == JsonValueKind.False)
                return new("failed", $"O Telegram rejeitou o envio (HTTP {status}). Confira o token, o destino e as permissões do bot.");
        }
        catch (Exception error) when (error is HttpRequestException or OperationCanceledException or JsonException or InvalidOperationException)
        {
            // A resposta pode ter sido perdida depois que o Telegram aceitou a mensagem.
            logger.LogWarning("O envio ao Telegram ficou sem confirmação. Tipo {ErrorType}", error.GetType().Name);
        }
        return new("uncertain", "O Telegram não confirmou o envio. Confira o destino antes de reenviar.");
    }

    [GeneratedRegex(@"\A@[a-zA-Z][a-zA-Z0-9_]{3,30}[a-zA-Z0-9]\z")]
    private static partial Regex Username();

    [GeneratedRegex(@"\A[0-9]+:[a-zA-Z0-9_-]{20,}\z")]
    private static partial Regex BotToken();
}
