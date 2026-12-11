using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.AniWorld.Extractors;

/// <summary>
/// Extracts direct video stream URLs (and optional subtitle tracks) from the
/// NineAnimeZ embed player (<c>https://cdn.9animez.to/v/...</c>) used by <c>9anime.mov</c>.
/// The embed HTML exposes <c>var qualities = [...]</c> and <c>var subtitles = [...]</c>.
/// </summary>
public class NineAnimeZExtractor : IStreamExtractor
{
    /// <summary>
    /// Referer header expected when fetching embeds or CDN streams from cdn.9animez.to.
    /// </summary>
    public const string RequiredReferer = "https://cdn.9animez.to/";

    /// <summary>
    /// Origin header paired with <see cref="RequiredReferer"/> for ffmpeg requests.
    /// </summary>
    public const string RequiredOrigin = "https://cdn.9animez.to";

    private const string NineAnimeWatchReferer = "https://9anime.mov/";

    private const string BrowserUserAgent =
        "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/134.0.0.0 Safari/537.36";

    private static readonly Regex QualitiesPattern = new(
        @"var\s+qualities\s*=\s*(?<json>\[[^\r\n;]*\])\s*;",
        RegexOptions.Singleline | RegexOptions.Compiled);

    private static readonly Regex SubtitlesPattern = new(
        @"var\s+subtitles\s*=\s*(?<json>\[[^\r\n;]*\])\s*;",
        RegexOptions.Singleline | RegexOptions.Compiled);

    private static readonly Regex ResolutionNumberPattern = new(
        @"(\d+)",
        RegexOptions.Compiled);

    private readonly HttpClient _httpClient;
    private readonly ILogger<NineAnimeZExtractor> _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="NineAnimeZExtractor"/> class.
    /// </summary>
    public NineAnimeZExtractor(IHttpClientFactory httpClientFactory, ILogger<NineAnimeZExtractor> logger)
    {
        _httpClient = httpClientFactory.CreateClient("NineAnime");
        _httpClient.DefaultRequestHeaders.UserAgent.ParseAdd(BrowserUserAgent);
        _logger = logger;
    }

    /// <inheritdoc />
    public string ProviderName => "NineAnimeZ";

    /// <inheritdoc />
    public async Task<string?> GetDirectLinkAsync(string embedUrl, CancellationToken cancellationToken = default)
    {
        var result = await ExtractWithSubtitlesAsync(embedUrl, cancellationToken).ConfigureAwait(false);
        return result?.StreamUrl;
    }

    /// <summary>
    /// Extracts the highest-resolution stream URL and any declared subtitle tracks
    /// from a <c>cdn.9animez.to</c> embed page.
    /// </summary>
    public async Task<NineAnimeZExtractionResult?> ExtractWithSubtitlesAsync(
        string embedUrl,
        CancellationToken cancellationToken = default)
    {
        try
        {
            if (!Uri.TryCreate(embedUrl, UriKind.Absolute, out var embedUri)
                || (embedUri.Scheme != Uri.UriSchemeHttp && embedUri.Scheme != Uri.UriSchemeHttps)
                || !embedUri.Host.Contains("9animez", StringComparison.OrdinalIgnoreCase))
            {
                _logger.LogWarning("NineAnimeZ: unsupported embed URL: {Url}", embedUrl);
                return null;
            }

            _logger.LogDebug("Extracting NineAnimeZ direct link from: {Url}", embedUrl);

            using var req = new HttpRequestMessage(HttpMethod.Get, embedUri);
            req.Headers.TryAddWithoutValidation("Referer", NineAnimeWatchReferer);
            using var resp = await _httpClient.SendAsync(req, cancellationToken).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
            {
                _logger.LogWarning("NineAnimeZ: embed page returned HTTP {Status} for {Url}", (int)resp.StatusCode, embedUrl);
                return null;
            }

            var html = await resp.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            var streamUrl = ExtractBestQualityUrl(html, embedUri);
            if (string.IsNullOrEmpty(streamUrl))
            {
                _logger.LogWarning("NineAnimeZ: no playable stream URL found in {Url}", embedUrl);
                return null;
            }

            var subtitles = ExtractSubtitles(html, embedUri);
            _logger.LogDebug("NineAnimeZ: extracted stream {StreamUrl} ({SubCount} subtitle tracks)", streamUrl, subtitles.Count);

            return new NineAnimeZExtractionResult
            {
                StreamUrl = streamUrl,
                Subtitles = subtitles,
            };
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "NineAnimeZ: error extracting from {Url}", embedUrl);
            return null;
        }
    }

    private string? ExtractBestQualityUrl(string html, Uri baseUri)
    {
        var match = QualitiesPattern.Match(html);
        if (!match.Success)
        {
            return null;
        }

        try
        {
            using var doc = JsonDocument.Parse(match.Groups["json"].Value);
            if (doc.RootElement.ValueKind != JsonValueKind.Array)
            {
                return null;
            }

            string? bestUrl = null;
            var bestScore = -1;

            foreach (var entry in doc.RootElement.EnumerateArray())
            {
                if (!entry.TryGetProperty("url", out var urlProp) || urlProp.ValueKind != JsonValueKind.String)
                {
                    continue;
                }

                var rawUrl = urlProp.GetString();
                if (string.IsNullOrWhiteSpace(rawUrl))
                {
                    continue;
                }

                var resolvedUrl = Uri.TryCreate(baseUri, rawUrl, out var resolved)
                    ? resolved.ToString()
                    : rawUrl;

                var score = 0;
                if (entry.TryGetProperty("name", out var nameProp) && nameProp.ValueKind == JsonValueKind.String)
                {
                    var name = nameProp.GetString() ?? string.Empty;
                    var numMatch = ResolutionNumberPattern.Match(name);
                    if (numMatch.Success && int.TryParse(numMatch.Groups[1].Value, out var parsed))
                    {
                        score = parsed;
                    }
                }

                if (bestUrl == null || score > bestScore)
                {
                    bestUrl = resolvedUrl;
                    bestScore = score;
                }
            }

            return bestUrl;
        }
        catch (JsonException ex)
        {
            _logger.LogDebug(ex, "NineAnimeZ: failed to parse qualities JSON");
            return null;
        }
    }

    private List<MegaPlaySubtitleTrack> ExtractSubtitles(string html, Uri baseUri)
    {
        var result = new List<MegaPlaySubtitleTrack>();
        var match = SubtitlesPattern.Match(html);
        if (!match.Success)
        {
            return result;
        }

        try
        {
            using var doc = JsonDocument.Parse(match.Groups["json"].Value);
            if (doc.RootElement.ValueKind != JsonValueKind.Array)
            {
                return result;
            }

            foreach (var entry in doc.RootElement.EnumerateArray())
            {
                if (entry.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }

                string? rawUrl = null;
                if (entry.TryGetProperty("src", out var srcProp) && srcProp.ValueKind == JsonValueKind.String)
                {
                    rawUrl = srcProp.GetString();
                }
                else if (entry.TryGetProperty("url", out var urlProp) && urlProp.ValueKind == JsonValueKind.String)
                {
                    rawUrl = urlProp.GetString();
                }
                else if (entry.TryGetProperty("file", out var fileProp) && fileProp.ValueKind == JsonValueKind.String)
                {
                    rawUrl = fileProp.GetString();
                }

                if (string.IsNullOrWhiteSpace(rawUrl))
                {
                    continue;
                }

                var resolvedUrl = Uri.TryCreate(baseUri, rawUrl, out var resolved)
                    ? resolved.ToString()
                    : rawUrl;

                var label = "Unknown";
                if (entry.TryGetProperty("name", out var nameProp) && nameProp.ValueKind == JsonValueKind.String)
                {
                    label = nameProp.GetString() ?? label;
                }
                else if (entry.TryGetProperty("label", out var labelProp) && labelProp.ValueKind == JsonValueKind.String)
                {
                    label = labelProp.GetString() ?? label;
                }

                result.Add(new MegaPlaySubtitleTrack
                {
                    Label = label,
                    Url = resolvedUrl,
                });
            }
        }
        catch (JsonException ex)
        {
            _logger.LogDebug(ex, "NineAnimeZ: failed to parse subtitles JSON");
        }

        return result;
    }
}

/// <summary>
/// Result of a NineAnimeZ extraction including optional subtitle tracks.
/// </summary>
public class NineAnimeZExtractionResult
{
    /// <summary>Gets or sets the direct stream URL.</summary>
    public string StreamUrl { get; set; } = string.Empty;

    /// <summary>Gets or sets any available subtitle tracks.</summary>
    public List<MegaPlaySubtitleTrack> Subtitles { get; set; } = new();
}
