using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.AniWorld.Extractors;

/// <summary>
/// Extracts direct HLS streams (and matching audio/subtitle tracks) from MegaPlay embeds
/// used by AnimeKai (e.g. https://megaplay.buzz/stream/mal/{id}/{ep}/{sub|dub}).
/// </summary>
public class MegaPlayExtractor : IRichStreamExtractor
{
    private const string BrowserUserAgent =
        "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36";

    private const string DecApiUrl = "https://enc-dec.app/api/dec-megaplay";

    private static readonly Regex PlayerIdPattern = new(
        @"data-id=""(?<id>\d+)""",
        RegexOptions.Compiled);

    private static readonly Regex TitleIdPattern = new(
        @"<title>\s*File\s+(?<id>\d+)\s*-\s*MegaPlay",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex BandwidthPattern = new(
        @"BANDWIDTH=(\d+)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex MediaAttributePattern = new(
        @"(?<key>[A-Z0-9\-]+)=(?:""(?<quoted>[^""]*)""|(?<bare>[^,\s]+))",
        RegexOptions.Compiled);

    private readonly HttpClient _httpClient;
    private readonly ILogger<MegaPlayExtractor> _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="MegaPlayExtractor"/> class.
    /// </summary>
    public MegaPlayExtractor(IHttpClientFactory httpClientFactory, ILogger<MegaPlayExtractor> logger)
    {
        _httpClient = httpClientFactory.CreateClient("AniWorld");
        _httpClient.DefaultRequestHeaders.UserAgent.ParseAdd(BrowserUserAgent);
        _logger = logger;
    }

    /// <inheritdoc />
    public string ProviderName => "MegaPlay";

    /// <inheritdoc />
    public async Task<string?> GetDirectLinkAsync(string embedUrl, CancellationToken cancellationToken = default)
    {
        var result = await ExtractStreamAsync(embedUrl, cancellationToken).ConfigureAwait(false);
        return result?.StreamUrl;
    }

    /// <inheritdoc />
    public async Task<StreamExtractionResult?> ExtractStreamAsync(string embedUrl, CancellationToken cancellationToken = default)
    {
        try
        {
            if (!Uri.TryCreate(embedUrl, UriKind.Absolute, out var embedUri) ||
                embedUri.Scheme != Uri.UriSchemeHttps ||
                !embedUri.Host.Contains("megaplay", StringComparison.OrdinalIgnoreCase))
            {
                _logger.LogWarning("MegaPlay: unsupported embed URL: {Url}", embedUrl);
                return null;
            }

            var embedOrigin = $"{embedUri.Scheme}://{embedUri.Authority}";
            var embedReferer = $"{embedOrigin}/";
            var isDub = embedUri.AbsolutePath.TrimEnd('/').EndsWith("/dub", StringComparison.OrdinalIgnoreCase);

            _logger.LogDebug("Extracting MegaPlay stream from: {Url}", embedUrl);

            // 1. Fetch embed page to get the internal numeric file ID
            using var pageReq = new HttpRequestMessage(HttpMethod.Get, embedUrl);
            pageReq.Headers.Add("Referer", embedReferer);
            using var pageResp = await _httpClient.SendAsync(pageReq, cancellationToken).ConfigureAwait(false);
            pageResp.EnsureSuccessStatusCode();
            var html = await pageResp.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);

            var idMatch = PlayerIdPattern.Match(html);
            if (!idMatch.Success)
            {
                idMatch = TitleIdPattern.Match(html);
            }

            if (!idMatch.Success)
            {
                _logger.LogWarning("MegaPlay: could not find player file ID in {Url}", embedUrl);
                return null;
            }

            var fileId = idMatch.Groups["id"].Value;

            // 2. Fetch getSources JSON
            var sourcesUrl = $"{embedOrigin}/stream/getSources?id={Uri.EscapeDataString(fileId)}&platform=OTHER";
            using var srcReq = new HttpRequestMessage(HttpMethod.Get, sourcesUrl);
            srcReq.Headers.Add("Referer", embedUrl);
            srcReq.Headers.Add("Origin", embedOrigin);
            srcReq.Headers.Add("X-Requested-With", "XMLHttpRequest");
            srcReq.Headers.Accept.ParseAdd("application/json");

            using var srcResp = await _httpClient.SendAsync(srcReq, cancellationToken).ConfigureAwait(false);
            srcResp.EnsureSuccessStatusCode();
            var srcBody = await srcResp.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);

            using var srcDoc = JsonDocument.Parse(srcBody);
            var root = srcDoc.RootElement;

            var masterPlaylistUrl = await ResolveMasterPlaylistUrlAsync(root, cancellationToken).ConfigureAwait(false);
            if (string.IsNullOrEmpty(masterPlaylistUrl))
            {
                _logger.LogWarning("MegaPlay: failed to resolve master playlist URL from getSources");
                return null;
            }

            var subtitleUrl = isDub ? null : SelectEnglishSubtitleUrl(root);

            // 3. Inspect the master playlist to pick the highest-quality video and matching language audio
            var (videoUrl, audioUrl) = await ResolveVariantAndAudioAsync(
                masterPlaylistUrl, embedReferer, embedOrigin, isDub, cancellationToken).ConfigureAwait(false);

            return new StreamExtractionResult
            {
                StreamUrl = videoUrl,
                AudioUrl = audioUrl,
                SubtitleUrl = subtitleUrl,
                AudioLanguage = isDub ? "eng" : "jpn",
                SubtitleLanguage = subtitleUrl != null ? "eng" : null,
                Referer = embedReferer,
                Origin = embedOrigin,
                UserAgent = BrowserUserAgent,
                AllowAllHlsExtensions = true,
            };
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to extract MegaPlay direct link from {Url}", embedUrl);
            return null;
        }
    }

    private async Task<string?> ResolveMasterPlaylistUrlAsync(JsonElement root, CancellationToken cancellationToken)
    {
        if (root.TryGetProperty("enc", out var encEl) && encEl.ValueKind == JsonValueKind.String)
        {
            var encrypted = encEl.GetString();
            if (!string.IsNullOrWhiteSpace(encrypted))
            {
                var payload = JsonSerializer.Serialize(new { text = encrypted });
                using var decReq = new HttpRequestMessage(HttpMethod.Post, DecApiUrl)
                {
                    Content = new StringContent(payload, Encoding.UTF8, "application/json"),
                };
                decReq.Headers.Accept.ParseAdd("application/json");

                using var decResp = await _httpClient.SendAsync(decReq, cancellationToken).ConfigureAwait(false);
                decResp.EnsureSuccessStatusCode();
                var decBody = await decResp.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);

                using var decDoc = JsonDocument.Parse(decBody);
                var decRoot = decDoc.RootElement;
                if (decRoot.TryGetProperty("status", out var statusEl) &&
                    statusEl.ValueKind == JsonValueKind.Number &&
                    statusEl.GetInt32() != 200)
                {
                    var err = decRoot.TryGetProperty("error", out var errEl) ? errEl.GetString() : "unknown";
                    _logger.LogWarning("MegaPlay decrypt API returned non-200 status: {Error}", err);
                    return null;
                }

                if (decRoot.TryGetProperty("result", out var resEl))
                {
                    if (resEl.ValueKind == JsonValueKind.Object &&
                        resEl.TryGetProperty("file", out var fileEl) &&
                        fileEl.ValueKind == JsonValueKind.String)
                    {
                        return fileEl.GetString();
                    }

                    if (resEl.ValueKind == JsonValueKind.String)
                    {
                        return resEl.GetString();
                    }
                }
            }
        }

        if (root.TryGetProperty("sources", out var sourcesEl) && sourcesEl.ValueKind == JsonValueKind.Array)
        {
            foreach (var src in sourcesEl.EnumerateArray())
            {
                if (src.TryGetProperty("file", out var f) && f.ValueKind == JsonValueKind.String)
                {
                    return f.GetString();
                }
            }
        }

        if (root.TryGetProperty("file", out var directFile) && directFile.ValueKind == JsonValueKind.String)
        {
            return directFile.GetString();
        }

        return null;
    }

    private async Task<(string VideoUrl, string? AudioUrl)> ResolveVariantAndAudioAsync(
        string masterPlaylistUrl,
        string referer,
        string origin,
        bool isDub,
        CancellationToken cancellationToken)
    {
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, masterPlaylistUrl);
            req.Headers.Add("Referer", referer);
            req.Headers.Add("Origin", origin);

            using var resp = await _httpClient.SendAsync(req, cancellationToken).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
            {
                return (masterPlaylistUrl, null);
            }

            var playlist = await resp.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            if (!playlist.Contains("#EXT-X-STREAM-INF", StringComparison.OrdinalIgnoreCase))
            {
                return (masterPlaylistUrl, null);
            }

            var baseUri = new Uri(masterPlaylistUrl);
            var lines = playlist.Split(new[] { "\r\n", "\n" }, StringSplitOptions.RemoveEmptyEntries);

            // Pick highest bandwidth video variant
            string? bestVideoUri = null;
            long bestBandwidth = -1;

            // Collect demuxed audio tracks (#EXT-X-MEDIA:TYPE=AUDIO)
            var audioTracks = new List<(string Lang, string Name, bool IsDefault, string Uri)>();

            for (int i = 0; i < lines.Length; i++)
            {
                var line = lines[i].Trim();

                if (line.StartsWith("#EXT-X-MEDIA:", StringComparison.OrdinalIgnoreCase))
                {
                    var attrs = ParseHlsAttributes(line["#EXT-X-MEDIA:".Length..]);
                    if (string.Equals(attrs.GetValueOrDefault("TYPE"), "AUDIO", StringComparison.OrdinalIgnoreCase) &&
                        attrs.TryGetValue("URI", out var audioUri) &&
                        !string.IsNullOrWhiteSpace(audioUri))
                    {
                        var lang = attrs.GetValueOrDefault("LANGUAGE") ?? string.Empty;
                        var name = attrs.GetValueOrDefault("NAME") ?? string.Empty;
                        var isDef = string.Equals(attrs.GetValueOrDefault("DEFAULT"), "YES", StringComparison.OrdinalIgnoreCase);
                        audioTracks.Add((lang, name, isDef, new Uri(baseUri, audioUri).ToString()));
                    }
                }
                else if (line.StartsWith("#EXT-X-STREAM-INF:", StringComparison.OrdinalIgnoreCase) && i + 1 < lines.Length)
                {
                    var nextLine = lines[i + 1].Trim();
                    if (nextLine.StartsWith("#", StringComparison.Ordinal))
                    {
                        continue;
                    }

                    var bwMatch = BandwidthPattern.Match(line);
                    var bw = bwMatch.Success && long.TryParse(bwMatch.Groups[1].Value, out var parsedBw) ? parsedBw : 0;
                    if (bw > bestBandwidth || bestVideoUri == null)
                    {
                        bestBandwidth = bw;
                        bestVideoUri = new Uri(baseUri, nextLine).ToString();
                    }
                }
            }

            var chosenVideo = bestVideoUri ?? masterPlaylistUrl;
            if (audioTracks.Count == 0)
            {
                return (chosenVideo, null);
            }

            var chosenAudio = SelectAudioTrack(audioTracks, isDub);
            return (chosenVideo, chosenAudio);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "MegaPlay: could not inspect master playlist {Url}; using directly", masterPlaylistUrl);
            return (masterPlaylistUrl, null);
        }
    }

    private static string SelectAudioTrack(
        List<(string Lang, string Name, bool IsDefault, string Uri)> tracks,
        bool isDub)
    {
        if (isDub)
        {
            var eng = tracks.FirstOrDefault(t =>
                t.Lang.StartsWith("en", StringComparison.OrdinalIgnoreCase) ||
                t.Name.Contains("english", StringComparison.OrdinalIgnoreCase));
            if (!string.IsNullOrEmpty(eng.Uri))
            {
                return eng.Uri;
            }
        }
        else
        {
            var jpn = tracks.FirstOrDefault(t =>
                t.Lang.StartsWith("ja", StringComparison.OrdinalIgnoreCase) ||
                t.Lang.StartsWith("jp", StringComparison.OrdinalIgnoreCase) ||
                t.Name.Contains("japanese", StringComparison.OrdinalIgnoreCase));
            if (!string.IsNullOrEmpty(jpn.Uri))
            {
                return jpn.Uri;
            }
        }

        var def = tracks.FirstOrDefault(t => t.IsDefault);
        return !string.IsNullOrEmpty(def.Uri) ? def.Uri : tracks[0].Uri;
    }

    private static string? SelectEnglishSubtitleUrl(JsonElement root)
    {
        if (!root.TryGetProperty("tracks", out var tracksEl) || tracksEl.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        string? fallbackEng = null;
        string? defaultCaption = null;

        foreach (var track in tracksEl.EnumerateArray())
        {
            if (track.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            var kind = track.TryGetProperty("kind", out var kEl) ? kEl.GetString() : null;
            if (!string.Equals(kind, "captions", StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(kind, "subtitles", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var file = track.TryGetProperty("file", out var fEl) ? fEl.GetString() : null;
            if (string.IsNullOrWhiteSpace(file) ||
                !Uri.TryCreate(file, UriKind.Absolute, out var uri) ||
                (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp))
            {
                continue;
            }

            var label = track.TryGetProperty("label", out var lEl) ? lEl.GetString() ?? string.Empty : string.Empty;
            var isDefault = track.TryGetProperty("default", out var dEl) && dEl.ValueKind == JsonValueKind.True;
            var isEnglish = label.Contains("english", StringComparison.OrdinalIgnoreCase);
            var isSignsOnly = label.Contains("signs", StringComparison.OrdinalIgnoreCase) &&
                              !label.Contains("full", StringComparison.OrdinalIgnoreCase) &&
                              !label.Contains("dialogue", StringComparison.OrdinalIgnoreCase);

            if (isEnglish && !isSignsOnly && isDefault)
            {
                return file;
            }

            if (isEnglish && !isSignsOnly)
            {
                fallbackEng ??= file;
            }
            else if (isEnglish)
            {
                fallbackEng ??= file;
            }

            if (isDefault)
            {
                defaultCaption ??= file;
            }
        }

        return fallbackEng ?? defaultCaption;
    }

    private static Dictionary<string, string> ParseHlsAttributes(string input)
    {
        var dict = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (Match match in MediaAttributePattern.Matches(input))
        {
            var key = match.Groups["key"].Value;
            var val = match.Groups["quoted"].Success ? match.Groups["quoted"].Value : match.Groups["bare"].Value;
            dict[key] = val;
        }

        return dict;
    }
}
