using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using DiskIoStats.Helpers;
using DiskIoStats.Localization;

namespace DiskIoStats.Support;

/// <summary>
/// 仅访问 Origin。禁止自动跟随跨站重定向;响应体流式限读。
/// 项目内首个 HttpClient,通过注入 HttpMessageHandler 测试。
/// </summary>
internal sealed class SupportClient : IDisposable
{
    private readonly HttpClient _http;
    private readonly string _origin;
    private readonly bool _enforceGitHubHost;

    public SupportClient(string origin, HttpMessageHandler handler, bool disposeHandler = true, bool enforceGitHubHost = true)
    {
        if (!SupportEndpoints.IsHttpsOrigin(origin))
        {
            throw new ArgumentException("Origin 必须是 https:// 地址。", nameof(origin));
        }

        _origin = origin.TrimEnd('/');
        _enforceGitHubHost = enforceGitHubHost;
        _http = new HttpClient(handler, disposeHandler)
        {
            Timeout = SupportEndpoints.HttpTimeout
        };
        _http.DefaultRequestHeaders.UserAgent.ParseAdd($"DiskIoStats/{AppVersionInfo.InformationalVersion}");
        _http.DefaultRequestHeaders.CacheControl = new System.Net.Http.Headers.CacheControlHeaderValue { NoCache = true };
    }

    public static HttpClientHandler CreateProductionHandler()
    {
        return new HttpClientHandler
        {
            AllowAutoRedirect = false,
            UseProxy = true,
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate
        };
    }

    public static SupportClient? TryCreateProduction()
    {
        if (!SupportEndpoints.IsHttpsOrigin(SupportEndpoints.Origin))
        {
            return null;
        }

        return new SupportClient(SupportEndpoints.Origin, CreateProductionHandler());
    }

    public async Task<LatestCheckOutcome> GetLatestAsync(string channel, CancellationToken cancellationToken)
    {
        var url = $"{_origin}{SupportEndpoints.LatestPathPrefix}{channel}/latest.json";
        try
        {
            using var response = await _http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
                .ConfigureAwait(false);
            if ((int)response.StatusCode is >= 300 and < 400)
            {
                return LatestCheckOutcome.Fail(L.Get("Support.Update.CheckFailed"));
            }

            if (!response.IsSuccessStatusCode)
            {
                return LatestCheckOutcome.Fail(L.Get("Support.Update.CheckFailed"));
            }

            var body = await ReadLimitedStringAsync(response, SupportEndpoints.LatestMaxBytes, cancellationToken)
                .ConfigureAwait(false);
            if (body is null)
            {
                return LatestCheckOutcome.Fail(L.Get("Support.Update.CheckFailed"));
            }

            if (!LatestManifestParser.TryParse(body, _enforceGitHubHost, out var manifest, out _)
                || manifest is null)
            {
                return LatestCheckOutcome.Fail(L.Get("Support.Update.CheckFailed"));
            }

            return LatestCheckOutcome.Ok(manifest);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            ErrorLogger.Log(new TimeoutException("SupportClient.GetLatest timed out"), "SupportClient.GetLatest");
            return LatestCheckOutcome.Fail(L.Get("Support.Update.CheckFailed"));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            ErrorLogger.Log(ex, "SupportClient.GetLatest");
            return LatestCheckOutcome.Fail(L.Get("Support.Update.CheckFailed"));
        }
    }

    public async Task<FeedbackSendOutcome> SendFeedbackAsync(FeedbackRequest request, CancellationToken cancellationToken)
    {
        try
        {
            var json = JsonSerializer.Serialize(request, FeedbackJson.Options);
            var bytes = Encoding.UTF8.GetByteCount(json);
            if (bytes > SupportEndpoints.FeedbackMaxBytes)
            {
                return FeedbackSendOutcome.Fail(L.Get("Support.Feedback.SendFailed"));
            }

            using var content = new StringContent(json, Encoding.UTF8, "application/json");
            using var response = await _http.PostAsync($"{_origin}{SupportEndpoints.FeedbackPath}", content, cancellationToken)
                .ConfigureAwait(false);
            if ((int)response.StatusCode is >= 300 and < 400)
            {
                return FeedbackSendOutcome.Fail(L.Get("Support.Feedback.SendFailed"));
            }

            if ((int)response.StatusCode == 429)
            {
                return FeedbackSendOutcome.Fail(L.Get("Support.Feedback.TooFrequent"));
            }

            if ((int)response.StatusCode == 204)
            {
                return FeedbackSendOutcome.Ok();
            }

            if ((int)response.StatusCode == 200)
            {
                var body = await ReadLimitedStringAsync(response, 4096, cancellationToken)
                    .ConfigureAwait(false);
                if (IsFeedbackOkBody(body))
                {
                    return FeedbackSendOutcome.Ok();
                }
            }

            return FeedbackSendOutcome.Fail(L.Get("Support.Feedback.SendFailed"));
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            ErrorLogger.Log(new TimeoutException("SupportClient.SendFeedback timed out"), "SupportClient.SendFeedback");
            return FeedbackSendOutcome.Fail(L.Get("Support.Feedback.SendFailed"));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            ErrorLogger.Log(ex, "SupportClient.SendFeedback");
            return FeedbackSendOutcome.Fail(L.Get("Support.Feedback.SendFailed"));
        }
    }

    public void Dispose() => _http.Dispose();

    internal static bool IsFeedbackOkBody(string? body)
    {
        if (string.IsNullOrWhiteSpace(body))
        {
            return false;
        }

        try
        {
            using var doc = JsonDocument.Parse(body);
            return doc.RootElement.ValueKind == JsonValueKind.Object
                   && doc.RootElement.TryGetProperty("ok", out var ok)
                   && ok.ValueKind == JsonValueKind.True;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    internal static async Task<string?> ReadLimitedStringAsync(
        HttpResponseMessage response,
        int maxBytes,
        CancellationToken cancellationToken)
    {
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using var ms = new MemoryStream(Math.Min(maxBytes, 4096));
        var buffer = new byte[8192];
        while (true)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(0, buffer.Length), cancellationToken).ConfigureAwait(false);
            if (read == 0)
            {
                break;
            }

            if (ms.Length + read > maxBytes)
            {
                return null;
            }

            ms.Write(buffer, 0, read);
        }

        return Encoding.UTF8.GetString(ms.ToArray());
    }
}

internal sealed record LatestCheckOutcome(bool Succeeded, LatestManifest? Manifest, string StatusText, bool WasSkipped = false)
{
    public static LatestCheckOutcome Ok(LatestManifest manifest) => new(true, manifest, "");
    public static LatestCheckOutcome Fail(string status) => new(false, null, status);
    public static LatestCheckOutcome Skipped() => new(false, null, L.Get("Support.Update.Skipped"), true);
}

internal sealed record FeedbackSendOutcome(bool Succeeded, string Message)
{
    public static FeedbackSendOutcome Ok() => new(true, L.Get("Support.Feedback.Sent"));
    public static FeedbackSendOutcome Fail(string message) => new(false, message);
}

internal static class FeedbackJson
{
    public static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };
}
