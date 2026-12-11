using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.AniWorld.Extractors;

/// <summary>
/// Extracts direct HLS playlists (and optional VTT subtitle tracks) from the
/// MegaPlay embed player used by animekai.be (<c>https://megaplay.buzz/stream/mal/...</c>).
/// The embed page exposes a numeric <c>data-id</c>; <c>/stream/getSources?id={id}</c>
/// returns an AES-256-CBC encrypted <c>enc</c> payload containing the master HLS URL.
/// </summary>
public class MegaPlayExtractor : IStreamExtractor
{
    /// <summary>
    /// Referer header required by MegaPlay's HLS CDN (returns 403 without it).
    /// </summary>
    public const string RequiredReferer = "https://megaplay.buzz/";

    /// <summary>
    /// Origin header paired with <see cref="RequiredReferer"/> for ffmpeg requests.
    /// </summary>
    public const string RequiredOrigin = "https://megaplay.buzz";

    /// <summary>
    /// User-Agent header paired with <see cref="RequiredReferer"/> for CDN requests.
    /// </summary>
    public const string BrowserUserAgent =
        "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36";

    private const string DefaultEncKey = "i?LMTAx0Q6,:}50U";
    private const string DefaultEncIv = "W0;27ToaUpl_P%'c";

    private static readonly Regex BandwidthPattern = new(
        @"BANDWIDTH=(\d+)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex MediaAttributePattern = new(
        @"(?<key>[A-Z0-9\-]+)=(?:""(?<quoted>[^""]*)""|(?<bare>[^,\s]+))",
        RegexOptions.Compiled);

    private static readonly Regex PlayerDataIdPattern = new(
        @"id=""megaplay-player""[^>]*\bdata-id=""(?<id>\d+)""",
        RegexOptions.Singleline | RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex FallbackDataIdPattern = new(
        @"\bdata-id=""(?<id>\d+)""[^>]*\bdata-realid=""",
        RegexOptions.Singleline | RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex PlayerScriptPattern = new(
        @"<script[^>]+src=""(?<src>[^""]*e1-player\.min\.js[^""]*)""",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex EncKeyPattern = new(
        @"SOURCE_ENC_KEY\s*=\s*""(?<key>[^""]+)""",
        RegexOptions.Compiled);

    private static readonly Regex EncIvPattern = new(
        @"SOURCE_ENC_IV\s*=\s*""(?<iv>[^""]+)""",
        RegexOptions.Compiled);

    private readonly HttpClient _httpClient;
    private readonly ILogger<MegaPlayExtractor> _logger;
    private readonly SemaphoreSlim _keyLock = new(1, 1);
    private string _encKey = DefaultEncKey;
    private string _encIv = DefaultEncIv;

    /// <summary>
    /// Initializes a new instance of the <see cref="MegaPlayExtractor"/> class.
    /// </summary>
    public MegaPlayExtractor(IHttpClientFactory httpClientFactory, ILogger<MegaPlayExtractor> logger)
    {
        _httpClient = httpClientFactory.CreateClient("AnimeKai");
        _httpClient.DefaultRequestHeaders.UserAgent.ParseAdd(
            "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36");
        _logger = logger;
    }

    /// <inheritdoc />
    public string ProviderName => "MegaPlay";

    /// <inheritdoc />
    public async Task<string?> GetDirectLinkAsync(string embedUrl, CancellationToken cancellationToken = default)
    {
        var result = await ExtractWithSubtitlesAsync(embedUrl, cancellationToken).ConfigureAwait(false);
        return result?.StreamUrl;
    }

    /// <summary>
    /// Extracts the direct HLS stream URL along with any available caption subtitle tracks.
    /// </summary>
    public async Task<MegaPlayExtractionResult?> ExtractWithSubtitlesAsync(string embedUrl, CancellationToken cancellationToken = default)
    {
        try
        {
            if (!Uri.TryCreate(embedUrl, UriKind.Absolute, out var embedUri)
                || embedUri.Scheme != Uri.UriSchemeHttps
                || !embedUri.Host.EndsWith("megaplay.buzz", StringComparison.OrdinalIgnoreCase))
            {
                _logger.LogWarning("MegaPlay: unsupported embed URL: {Url}", embedUrl);
                return null;
            }

            _logger.LogDebug("Extracting MegaPlay direct link from: {Url}", embedUrl);

            var cleanEmbedUrl = new UriBuilder(embedUri) { Fragment = string.Empty }.Uri.ToString();

            // 1. Fetch embed page to get the numeric data-id
            using var embedReq = new HttpRequestMessage(HttpMethod.Get, cleanEmbedUrl);
            embedReq.Headers.Add("Referer", "https://animekai.be/");
            using var embedResp = await _httpClient.SendAsync(embedReq, cancellationToken).ConfigureAwait(false);
            embedResp.EnsureSuccessStatusCode();
            var html = await embedResp.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);

            var idMatch = PlayerDataIdPattern.Match(html);
            if (!idMatch.Success)
            {
                idMatch = FallbackDataIdPattern.Match(html);
            }

            if (!idMatch.Success)
            {
                _logger.LogWarning("MegaPlay: player data-id not found on {Url}", embedUrl);
                return null;
            }

            var dataId = idMatch.Groups["id"].Value;
            var origin = $"{embedUri.Scheme}://{embedUri.Host}";
            var sourcesUrl = $"{origin}/stream/getSources?id={Uri.EscapeDataString(dataId)}";

            // 2. Call getSources API
            using var sourcesReq = new HttpRequestMessage(HttpMethod.Get, sourcesUrl);
            sourcesReq.Headers.Add("Referer", cleanEmbedUrl);
            sourcesReq.Headers.Add("X-Requested-With", "XMLHttpRequest");
            sourcesReq.Headers.Accept.ParseAdd("application/json");

            using var sourcesResp = await _httpClient.SendAsync(sourcesReq, cancellationToken).ConfigureAwait(false);
            sourcesResp.EnsureSuccessStatusCode();
            var json = await sourcesResp.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);

            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;

            string? streamUrl = null;
            if (root.TryGetProperty("enc", out var encEl) && encEl.ValueKind == JsonValueKind.String)
            {
                var enc = encEl.GetString();
                if (!string.IsNullOrEmpty(enc))
                {
                    streamUrl = TryDecryptFileUrl(enc, _encKey, _encIv);
                    if (string.IsNullOrEmpty(streamUrl))
                    {
                        // Key/IV may have rotated; refresh from e1-player.min.js and retry once.
                        var scriptMatch = PlayerScriptPattern.Match(html);
                        var scriptUrl = scriptMatch.Success
                            ? scriptMatch.Groups["src"].Value
                            : $"{origin}/lib/e1-player.min.js";
                        if (await RefreshKeysFromScriptAsync(scriptUrl, cancellationToken).ConfigureAwait(false))
                        {
                            streamUrl = TryDecryptFileUrl(enc, _encKey, _encIv);
                        }
                    }
                }
            }
            else if (root.TryGetProperty("sources", out var sourcesEl))
            {
                if (sourcesEl.ValueKind == JsonValueKind.Object &&
                    sourcesEl.TryGetProperty("file", out var f) && f.ValueKind == JsonValueKind.String)
                {
                    streamUrl = f.GetString();
                }
                else if (sourcesEl.ValueKind == JsonValueKind.Array)
                {
                    foreach (var item in sourcesEl.EnumerateArray())
                    {
                        if (item.ValueKind == JsonValueKind.Object &&
                            item.TryGetProperty("file", out var f2) && f2.ValueKind == JsonValueKind.String)
                        {
                            streamUrl = f2.GetString();
                            break;
                        }
                    }
                }
            }

            if (string.IsNullOrWhiteSpace(streamUrl))
            {
                _logger.LogWarning("MegaPlay: failed to obtain stream URL from getSources for id={Id}", dataId);
                return null;
            }

            var subtitles = new List<MegaPlaySubtitleTrack>();
            if (root.TryGetProperty("tracks", out var tracksEl) && tracksEl.ValueKind == JsonValueKind.Array)
            {
                foreach (var track in tracksEl.EnumerateArray())
                {
                    if (track.ValueKind != JsonValueKind.Object)
                    {
                        continue;
                    }

                    var kind = track.TryGetProperty("kind", out var k) ? k.GetString() : null;
                    if (!string.Equals(kind, "captions", StringComparison.OrdinalIgnoreCase)
                        && !string.Equals(kind, "subtitles", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    var file = track.TryGetProperty("file", out var tf) ? tf.GetString() : null;
                    var label = track.TryGetProperty("label", out var tl) ? tl.GetString() ?? string.Empty : string.Empty;
                    if (!string.IsNullOrWhiteSpace(file))
                    {
                        subtitles.Add(new MegaPlaySubtitleTrack
                        {
                            Label = label,
                            Url = file,
                        });
                    }
                }
            }

            var isDub = embedUri.AbsolutePath.TrimEnd('/').EndsWith("/dub", StringComparison.OrdinalIgnoreCase)
                || string.Equals(embedUri.Fragment, "#audio=eng", StringComparison.OrdinalIgnoreCase);
            var (videoUrl, audioUrl, hasEnglishAudio) = await ResolveVariantAndAudioAsync(
                streamUrl, RequiredReferer, RequiredOrigin, isDub, cancellationToken).ConfigureAwait(false);

            return new MegaPlayExtractionResult
            {
                StreamUrl = videoUrl,
                AudioUrl = audioUrl,
                AudioLanguage = isDub ? "eng" : "jpn",
                HasEnglishAudio = hasEnglishAudio,
                Subtitles = subtitles,
            };
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to extract MegaPlay direct link from {Url}", embedUrl);
            return null;
        }
    }

    private async Task<(string VideoUrl, string? AudioUrl, bool HasEnglishAudio)> ResolveVariantAndAudioAsync(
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
                return (masterPlaylistUrl, null, false);
            }

            var playlist = await resp.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            if (!playlist.Contains("#EXT-X-STREAM-INF", StringComparison.OrdinalIgnoreCase))
            {
                return (masterPlaylistUrl, null, false);
            }

            var baseUri = new Uri(masterPlaylistUrl);
            var lines = playlist.Split(new[] { "\r\n", "\n" }, StringSplitOptions.RemoveEmptyEntries);

            string? bestVideoUri = null;
            long bestBandwidth = -1;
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
                return (chosenVideo, null, false);
            }

            var hasEnglishAudio = audioTracks.Any(t =>
                t.Lang.StartsWith("en", StringComparison.OrdinalIgnoreCase) ||
                t.Name.Contains("english", StringComparison.OrdinalIgnoreCase));
            var chosenAudio = SelectAudioTrack(audioTracks, isDub);
            return (chosenVideo, chosenAudio, hasEnglishAudio);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "MegaPlay: could not inspect master playlist {Url}; using directly", masterPlaylistUrl);
            return (masterPlaylistUrl, null, false);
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

    private async Task<bool> RefreshKeysFromScriptAsync(string scriptUrl, CancellationToken cancellationToken)
    {
        await _keyLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var js = await _httpClient.GetStringAsync(scriptUrl, cancellationToken).ConfigureAwait(false);
            var keyMatch = EncKeyPattern.Match(js);
            var ivMatch = EncIvPattern.Match(js);
            if (!keyMatch.Success || !ivMatch.Success)
            {
                return false;
            }

            _encKey = keyMatch.Groups["key"].Value;
            _encIv = ivMatch.Groups["iv"].Value;
            _logger.LogInformation("MegaPlay: refreshed AES decryption keys from player script");
            return true;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "MegaPlay: failed to refresh keys from {ScriptUrl}", scriptUrl);
            return false;
        }
        finally
        {
            _keyLock.Release();
        }
    }

    private string? TryDecryptFileUrl(string enc, string keyStr, string ivStr)
    {
        try
        {
            var cipherBytes = DecodeBase64Url(enc);
            var keyBytes = PadUtf8Bytes(keyStr, 32);
            var ivBytes = PadUtf8Bytes(ivStr, 16);

            using var aes = Aes.Create();
            aes.Mode = CipherMode.CBC;
            aes.Padding = PaddingMode.PKCS7;
            aes.Key = keyBytes;
            aes.IV = ivBytes;

            using var decryptor = aes.CreateDecryptor();
            var plainBytes = decryptor.TransformFinalBlock(cipherBytes, 0, cipherBytes.Length);
            var plainJson = Encoding.UTF8.GetString(plainBytes);

            using var payloadDoc = JsonDocument.Parse(plainJson);
            if (payloadDoc.RootElement.TryGetProperty("file", out var fileEl) &&
                fileEl.ValueKind == JsonValueKind.String)
            {
                return fileEl.GetString();
            }

            return null;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "MegaPlay: AES decryption failed");
            return null;
        }
    }

    private static byte[] PadUtf8Bytes(string value, int targetLength)
    {
        var raw = Encoding.UTF8.GetBytes(value);
        var padded = new byte[targetLength];
        Array.Copy(raw, padded, Math.Min(raw.Length, targetLength));
        return padded;
    }

    private static byte[] DecodeBase64Url(string input)
    {
        var b64 = input.Replace('-', '+').Replace('_', '/');
        switch (b64.Length % 4)
        {
            case 2:
                b64 += "==";
                break;
            case 3:
                b64 += "=";
                break;
        }

        return Convert.FromBase64String(b64);
    }
}

/// <summary>
/// Result of a MegaPlay extraction including optional VTT subtitle tracks.
/// </summary>
public class MegaPlayExtractionResult
{
    /// <summary>Gets or sets the direct HLS stream URL.</summary>
    public string StreamUrl { get; set; } = string.Empty;

    /// <summary>Gets or sets an optional separate audio playlist URL (for demuxed HLS streams).</summary>
    public string? AudioUrl { get; set; }

    /// <summary>Gets or sets the ISO 639-2 audio language code (e.g. "jpn", "eng").</summary>
    public string? AudioLanguage { get; set; }

    /// <summary>Gets or sets whether an explicit English audio track was declared in the HLS master playlist.</summary>
    public bool HasEnglishAudio { get; set; }

    /// <summary>Gets or sets the available caption/subtitle tracks.</summary>
    public List<MegaPlaySubtitleTrack> Subtitles { get; set; } = new();
}

/// <summary>
/// A subtitle track returned by MegaPlay.
/// </summary>
public class MegaPlaySubtitleTrack
{
    /// <summary>Gets or sets the display label (e.g. "English", "German").</summary>
    public string Label { get; set; } = string.Empty;

    /// <summary>Gets or sets the VTT subtitle URL.</summary>
    public string Url { get; set; } = string.Empty;
}
