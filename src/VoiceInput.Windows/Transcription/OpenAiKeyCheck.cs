using System.Net;
using System.Net.Http.Headers;

namespace VoiceInput.Windows.Transcription;

/// <summary>Asks OpenAI whether a key works, using a read-only request that does not bill anything.</summary>
public static class OpenAiKeyCheck
{
    public static readonly Uri DefaultEndpoint = new("https://api.openai.com/v1/models");

    public static async Task<ApiKeyCheckResult> CheckAsync(
        HttpClient httpClient,
        string apiKey,
        CancellationToken cancellationToken,
        Uri? endpoint = null)
    {
        ArgumentNullException.ThrowIfNull(httpClient);
        if (!DpapiOpenAiApiKeyProvider.LooksLikeApiKey(apiKey?.Trim()))
        {
            return new ApiKeyCheckResult(ApiKeyCheckStatus.Rejected, "Это не похоже на ключ OpenAI: он начинается с «sk-».");
        }

        var target = endpoint ?? DefaultEndpoint;
        if (!string.Equals(target.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException("The check endpoint must use HTTPS.", nameof(endpoint));
        }

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(15));
        using var request = new HttpRequestMessage(HttpMethod.Get, target);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey!.Trim());
        try
        {
            using var response = await httpClient
                .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token)
                .ConfigureAwait(false);
            return response.StatusCode switch
            {
                HttpStatusCode.OK => new ApiKeyCheckResult(ApiKeyCheckStatus.Accepted, "Ключ работает."),
                HttpStatusCode.Unauthorized => new ApiKeyCheckResult(
                    ApiKeyCheckStatus.Rejected,
                    "OpenAI отклонил ключ (HTTP 401). Проверьте, что он скопирован целиком и не отозван."),
                HttpStatusCode.Forbidden => new ApiKeyCheckResult(
                    ApiKeyCheckStatus.Restricted,
                    "Ключ принят, но у него ограниченные права, и проверка не смогла подтвердить доступ к распознаванию. Диктовка может работать."),
                HttpStatusCode.TooManyRequests => new ApiKeyCheckResult(
                    ApiKeyCheckStatus.Inconclusive,
                    "OpenAI ограничил частоту запросов (HTTP 429). Повторите проверку позже."),
                _ => new ApiKeyCheckResult(
                    ApiKeyCheckStatus.Inconclusive,
                    $"Проверка не завершилась: OpenAI ответил HTTP {(int)response.StatusCode}."),
            };
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return new ApiKeyCheckResult(ApiKeyCheckStatus.Inconclusive, "OpenAI не ответил вовремя. Проверьте подключение к интернету.");
        }
        catch (HttpRequestException)
        {
            return new ApiKeyCheckResult(ApiKeyCheckStatus.Inconclusive, "Не удалось связаться с OpenAI. Проверьте подключение к интернету.");
        }
    }
}
