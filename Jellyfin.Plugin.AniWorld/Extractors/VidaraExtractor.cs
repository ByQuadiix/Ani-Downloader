using System;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.AniWorld.Extractors;

/// <summary>
/// Extracts direct HLS stream URLs from Vidara embeds (e.g. <c>vidaraa.cc</c>, <c>vidara.so</c>,
/// and mirror hosts such as <c>vjobaio.com</c>) via their <c>POST /api/stream</c> endpoint.
/// </summary>
public class VidaraExtractor : IStreamExtractor
{
    private const string BrowserUserAgent =
        "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/134.0.0.0 Safari/537.36";

    private static readonly Regex FilecodePathPattern = new(
        @"/(?:e|v)/(?<id>[a-zA-Z0-9_-]+)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex MirrorUrlPattern = new(
        @"var\s+MIRROR\s*=\s*['""](?<url>https?://[^'""]+)['""]",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private readonly HttpClient _httpClient;
    private readonly ILogger<VidaraExtractor> _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="VidaraExtractor"/> class.
    /// </summary>
    /// <param name="httpClientFactory">HTTP client factory.</param>
    /// <param name="logger">Logger instance.</param>
    public VidaraExtractor(IHttpClientFactory httpClientFactory, ILogger<VidaraExtractor> logger)
    {
        _httpClient = httpClientFactory.CreateClient("FilmPalast");
        _httpClient.DefaultRequestHeaders.UserAgent.ParseAdd(BrowserUserAgent);
        _logger = logger;
    }

    /// <inheritdoc />
    public string ProviderName => "Vidara";

    /// <inheritdoc />
    public async Task<string?> GetDirectLinkAsync(string embedUrl, CancellationToken cancellationToken = default)
    {
        try
        {
            if (!Uri.TryCreate(embedUrl, UriKind.Absolute, out var embedUri)
                || (embedUri.Scheme != Uri.UriSchemeHttp && embedUri.Scheme != Uri.UriSchemeHttps))
            {
                _logger.LogWarning("Vidara: invalid embed URL: {Url}", embedUrl);
                return null;
            }

            var filecode = ExtractFilecode(embedUri);
            if (string.IsNullOrEmpty(filecode))
            {
                _logger.LogWarning("Vidara: could not determine filecode from {Url}", embedUrl);
                return null;
            }

            _logger.LogDebug("Extracting Vidara direct link from {Url} (filecode: {Filecode})", embedUrl, filecode);

            var streamUrl = await RequestStreamUrlAsync(embedUri, filecode, cancellationToken).ConfigureAwait(false);
            if (!string.IsNullOrEmpty(streamUrl))
            {
                return streamUrl;
            }

            // Vidara pages declare a mirror domain in `var MIRROR = 'https://.../e/{filecode}'`.
            // Try that mirror once if the primary host did not return a playable URL.
            var mirrorUri = await TryFindMirrorUriAsync(embedUri, cancellationToken).ConfigureAwait(false);
            if (mirrorUri != null && !string.Equals(mirrorUri.Host, embedUri.Host, StringComparison.OrdinalIgnoreCase))
            {
                var mirrorFilecode = ExtractFilecode(mirrorUri) ?? filecode;
                _logger.LogDebug("Vidara: retrying via mirror {Mirror}", mirrorUri);
                streamUrl = await RequestStreamUrlAsync(mirrorUri, mirrorFilecode, cancellationToken).ConfigureAwait(false);
                if (!string.IsNullOrEmpty(streamUrl))
                {
                    return streamUrl;
                }
            }

            _logger.LogWarning("Vidara: no streaming_url returned for {Url}", embedUrl);
            return null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError(ex, "Failed to extract Vidara direct link from {Url}", embedUrl);
            return null;
        }
    }

    private async Task<string?> RequestStreamUrlAsync(Uri pageUri, string filecode, CancellationToken cancellationToken)
    {
        var origin = pageUri.GetLeftPart(UriPartial.Authority);
        var apiUrl = $"{origin}/api/stream";
        var payload = JsonSerializer.Serialize(new { filecode, device = "desktop" });

        using var request = new HttpRequestMessage(HttpMethod.Post, apiUrl);
        request.Content = new StringContent(payload, Encoding.UTF8);
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        request.Headers.TryAddWithoutValidation("Referer", pageUri.ToString());
        request.Headers.TryAddWithoutValidation("Origin", origin);

        using var response = await _httpClient.SendAsync(request, cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            _logger.LogWarning("Vidara: {ApiUrl} returned HTTP {Status}", apiUrl, (int)response.StatusCode);
            return null;
        }

        var json = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        using var doc = JsonDocument.Parse(json);
        if (doc.RootElement.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        if (!doc.RootElement.TryGetProperty("streaming_url", out var urlProp) ||
            urlProp.ValueKind != JsonValueKind.String)
        {
            return null;
        }

        var streamUrl = urlProp.GetString();
        if (Uri.TryCreate(streamUrl, UriKind.Absolute, out var streamUri) &&
            (streamUri.Scheme == Uri.UriSchemeHttp || streamUri.Scheme == Uri.UriSchemeHttps))
        {
            return streamUrl;
        }

        return null;
    }

    private async Task<Uri?> TryFindMirrorUriAsync(Uri embedUri, CancellationToken cancellationToken)
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, embedUri);
            request.Headers.TryAddWithoutValidation("Referer", "https://filmpalast.to/");
            using var response = await _httpClient.SendAsync(request, cancellationToken).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                return null;
            }

            var html = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            var match = MirrorUrlPattern.Match(html);
            if (match.Success &&
                Uri.TryCreate(match.Groups["url"].Value, UriKind.Absolute, out var mirrorUri) &&
                (mirrorUri.Scheme == Uri.UriSchemeHttp || mirrorUri.Scheme == Uri.UriSchemeHttps))
            {
                return mirrorUri;
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogDebug(ex, "Vidara: mirror lookup failed for {Url}", embedUri);
        }

        return null;
    }

    private static string? ExtractFilecode(Uri uri)
    {
        var pathMatch = FilecodePathPattern.Match(uri.AbsolutePath);
        if (pathMatch.Success)
        {
            return pathMatch.Groups["id"].Value;
        }

        var query = uri.Query;
        if (!string.IsNullOrEmpty(query))
        {
            var queryMatch = Regex.Match(query, @"[?&]filecode=([^&]+)", RegexOptions.IgnoreCase);
            if (queryMatch.Success)
            {
                return Uri.UnescapeDataString(queryMatch.Groups[1].Value);
            }
        }

        var trimmed = uri.AbsolutePath.Trim('/');
        if (!string.IsNullOrEmpty(trimmed) && !trimmed.Contains('/'))
        {
            return trimmed;
        }

        return null;
    }
}
