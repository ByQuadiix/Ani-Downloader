using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.AniWorld.Services;

/// <summary>
/// Service for interacting with <c>9anime.mov</c> (anime search, series details, episode lists,
/// and embed resolution). Language keys follow the plugin's convention:
/// <c>1</c> = English Dub, <c>2</c> = English Sub.
/// </summary>
public class NineAnimeService : StreamingSiteService
{
    /// <summary>Language keys available on 9anime.mov: 1 = English Dub, 2 = English Sub.</summary>
    private static readonly IReadOnlySet<string> NineAnimeLanguageKeys = new HashSet<string> { "1", "2" };

    private static readonly Regex CardBlockPattern = new(
        @"<a\b(?<attrs>[^>]*\bclass=""[^""]*\banime-card-item\b[^""]*""[^>]*)>(?<body>.*?)</a>",
        RegexOptions.Singleline | RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex HrefAttrPattern = new(
        @"\bhref=""(?<href>[^""]+)""",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex CardTitlePattern = new(
        @"<h3\b[^>]*class=""[^""]*\banime-card-title\b[^""]*""[^>]*>(?<title>.*?)</h3>",
        RegexOptions.Singleline | RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex CardTypePattern = new(
        @"<span\b[^>]*class=""[^""]*\bac-type\b[^""]*""[^>]*>(?<type>[^<]+)</span>",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex ImgDataSrcPattern = new(
        @"<img\b[^>]*\bdata-src=""(?<src>(?!data:)[^""]+)""",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex ImgSrcPattern = new(
        @"<img\b[^>]*\bsrc=""(?<src>(?!data:)[^""]+)""",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex WatchHrefPattern = new(
        @"href=""(?<href>(?:/watch/(?<slug>[a-zA-Z0-9\-_]+)-episode-(?<num>\d+)|/(?<slug>[a-zA-Z0-9\-_]+)-ep-(?<num>\d+))[^""]*)""",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex HeroTitlePattern = new(
        @"<h1\b[^>]*class=""[^""]*\bdx-t\b[^""]*""[^>]*>(?<title>.*?)</h1>",
        RegexOptions.Singleline | RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex HeroPosterPattern = new(
        @"<div\b[^>]*class=""[^""]*\bdx-poster\b[^""]*""[^>]*>.*?<img\b[^>]*\b(?:data-src|src)=""(?<src>[^""]+)""",
        RegexOptions.Singleline | RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex HeroSynopsisPattern = new(
        @"<p\b[^>]*id=""dxSyn""[^>]*>(?<syn>.*?)</p>",
        RegexOptions.Singleline | RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex HeroTypePattern = new(
        @"<span\b[^>]*class=""[^""]*\bdx-b\s+t\b[^""]*""[^>]*>(?<type>[^<]+)</span>",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex HeroGenresContainerPattern = new(
        @"<b>Genre:</b>\s*<span[^>]*>(?<genres>.*?)</span>",
        RegexOptions.Singleline | RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex AnchorTextPattern = new(
        @"<a\b[^>]*>(?<text>[^<]+)</a>",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex ServerButtonPattern = new(
        @"<(?:div|button|span|a)\b(?<attrs>[^>]*\bdata-url=""https?://[^""]+""[^>]*)>",
        RegexOptions.Singleline | RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex DataAttrPattern = new(
        @"\b(?<name>data-[a-z\-]+)=""(?<value>[^""]*)""",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex GoGoIframePattern = new(
        @"<iframe\b[^>]*\bsrc=""(?<src>https?://megaplay\.buzz/[^""]+)""",
        RegexOptions.Singleline | RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex SeriesSlugSuffixPattern = new(
        @"-(?:episode|ep)-\d+$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex RootWatchPathPattern = new(
        @"^/(?<slug>[a-zA-Z0-9\-_]+)-(?:ep|episode)-\d+$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex MovieMarkerSuffixPattern = new(
        @"#9amovie$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex BrTagPattern = new(@"<br\s*/?>", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex HtmlTagPattern = new(@"<[^>]+>", RegexOptions.Compiled);
    private static readonly Regex MultiWhitespacePattern = new(@"\s+", RegexOptions.Compiled);

    private static readonly Regex UnusedSeriesPattern = new(@"^$", RegexOptions.Compiled);

    /// <summary>
    /// Initializes a new instance of the <see cref="NineAnimeService"/> class.
    /// </summary>
    public NineAnimeService(IHttpClientFactory httpClientFactory, ILogger<NineAnimeService> logger)
        : base(httpClientFactory.CreateClient("NineAnime"), logger)
    {
    }

    /// <inheritdoc />
    public override string SourceName => "nineanime";

    /// <inheritdoc />
    protected override string BaseUrl => "https://9anime.mov";

    /// <inheritdoc />
    protected override string SearchUrl => "https://9anime.mov/search";

    /// <inheritdoc />
    protected override string SeriesPathPrefix => "/";

    /// <inheritdoc />
    protected override string PopularPath => "/search?sort=popular";

    /// <inheritdoc />
    protected override string NewSectionHeading => "Latest";

    /// <inheritdoc />
    protected override IReadOnlySet<string> LanguageKeys => NineAnimeLanguageKeys;

    /// <inheritdoc />
    protected override string UserAgent =>
        "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/134.0.0.0 Safari/537.36";

    /// <inheritdoc />
    protected override Regex SeasonLinkPattern => UnusedSeriesPattern;

    /// <inheritdoc />
    protected override Regex EpisodeListPattern => UnusedSeriesPattern;

    /// <inheritdoc />
    protected override Regex SearchFilterPattern => UnusedSeriesPattern;

    /// <inheritdoc />
    public override async Task<List<SearchResult>> SearchAsync(string keyword, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(keyword))
        {
            return new List<SearchResult>();
        }

        var url = $"{SearchUrl}?q={Uri.EscapeDataString(keyword.Trim())}";
        var html = await GetStringWithRefererAsync(url, $"{BaseUrl}/", cancellationToken).ConfigureAwait(false);
        var cards = ParseCards(html);

        return cards.Select(c => new SearchResult
        {
            Title = c.Title,
            Url = c.Url,
            Description = c.Type,
            CoverImageUrl = c.CoverImageUrl,
            Source = SourceName,
        }).ToList();
    }

    /// <inheritdoc />
    public override async Task<List<BrowseItem>> GetPopularAsync(CancellationToken cancellationToken = default)
    {
        return await FetchBrowseCardsAsync($"{BaseUrl}{PopularPath}", cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public override async Task<List<BrowseItem>> GetNewReleasesAsync(CancellationToken cancellationToken = default)
    {
        return await FetchBrowseCardsAsync($"{SearchUrl}?sort=latest", cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public override async Task<SeriesInfo> GetSeriesInfoAsync(string seriesUrl, CancellationToken cancellationToken = default)
    {
        var canonicalSeriesUrl = NormalizeToSeriesUrl(seriesUrl);
        var html = await GetStringWithRefererAsync(canonicalSeriesUrl, $"{BaseUrl}/", cancellationToken).ConfigureAwait(false);

        var title = string.Empty;
        var titleMatch = HeroTitlePattern.Match(html);
        if (titleMatch.Success)
        {
            title = CleanText(titleMatch.Groups["title"].Value);
        }

        var coverUrl = string.Empty;
        var posterMatch = HeroPosterPattern.Match(html);
        if (posterMatch.Success)
        {
            coverUrl = ResolveUrl(posterMatch.Groups["src"].Value);
        }

        var description = string.Empty;
        var synMatch = HeroSynopsisPattern.Match(html);
        if (synMatch.Success)
        {
            var rawSyn = BrTagPattern.Replace(synMatch.Groups["syn"].Value, " ");
            description = CleanText(rawSyn);
        }

        var genres = new List<string>();
        var genresMatch = HeroGenresContainerPattern.Match(html);
        if (genresMatch.Success)
        {
            foreach (Match gm in AnchorTextPattern.Matches(genresMatch.Groups["genres"].Value))
            {
                var g = CleanText(gm.Groups["text"].Value);
                if (!string.IsNullOrEmpty(g))
                {
                    genres.Add(g);
                }
            }
        }

        var typeMatch = HeroTypePattern.Match(html);
        var isMovieType = typeMatch.Success
            && string.Equals(typeMatch.Groups["type"].Value.Trim(), "Movie", StringComparison.OrdinalIgnoreCase);

        var slug = ExtractSlugFromUrl(canonicalSeriesUrl);
        var episodeUrls = ParseEpisodeLinks(html, slug);
        var isSingleMovie = isMovieType && episodeUrls.Count <= 1;

        var seasons = new List<SeasonRef>();
        if (episodeUrls.Count > 0)
        {
            seasons.Add(isSingleMovie
                ? new SeasonRef { Number = 0, Url = $"{canonicalSeriesUrl}#9amovie" }
                : new SeasonRef { Number = 1, Url = canonicalSeriesUrl });
        }

        return new SeriesInfo
        {
            Title = title,
            Url = canonicalSeriesUrl,
            CoverImageUrl = coverUrl,
            Description = description,
            Genres = genres,
            Seasons = seasons,
            MoviesUrl = null,
        };
    }

    /// <inheritdoc />
    public override async Task<List<EpisodeRef>> GetEpisodesAsync(string seasonUrl, CancellationToken cancellationToken = default)
    {
        var isMovieSeason = MovieMarkerSuffixPattern.IsMatch(seasonUrl);
        var canonicalSeriesUrl = NormalizeToSeriesUrl(seasonUrl);
        var slug = ExtractSlugFromUrl(canonicalSeriesUrl);

        var html = await GetStringWithRefererAsync(canonicalSeriesUrl, $"{BaseUrl}/", cancellationToken).ConfigureAwait(false);
        var episodes = ParseEpisodeLinks(html, slug);

        // /anime/{slug} only renders the first 20 episode links; watch pages render the full list (e.g. 220+ episodes).
        if (!isMovieSeason && episodes.Count > 0)
        {
            try
            {
                var watchUrl = episodes[0].Url;
                var watchHtml = await GetStringWithRefererAsync(watchUrl, canonicalSeriesUrl, cancellationToken).ConfigureAwait(false);
                var fullEpisodes = ParseEpisodeLinks(watchHtml, slug);
                if (fullEpisodes.Count >= episodes.Count)
                {
                    episodes = fullEpisodes;
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Logger.LogDebug(ex, "NineAnime: failed to expand full episode list from watch page for {Url}", canonicalSeriesUrl);
            }
        }

        if (isMovieSeason && episodes.Count == 1)
        {
            var ep = episodes[0];
            ep.Number = 1;
            ep.IsMovie = true;
            if (!MovieMarkerSuffixPattern.IsMatch(ep.Url))
            {
                ep.Url = $"{ep.Url}#9amovie";
            }
        }

        return episodes;
    }

    /// <inheritdoc />
    public override async Task<EpisodeDetails> GetEpisodeDetailsAsync(string episodeUrl, CancellationToken cancellationToken = default)
    {
        var cleanUrl = MovieMarkerSuffixPattern.Replace(episodeUrl, string.Empty);
        var html = await GetStringWithRefererAsync(cleanUrl, $"{BaseUrl}/", cancellationToken).ConfigureAwait(false);

        var providersByLanguage = new Dictionary<string, Dictionary<string, string>>();

        foreach (Match btnMatch in ServerButtonPattern.Matches(html))
        {
            var attrsText = btnMatch.Groups["attrs"].Value;
            string? langType = null;
            string? dataUrl = null;

            foreach (Match attr in DataAttrPattern.Matches(attrsText))
            {
                var name = attr.Groups["name"].Value.ToLowerInvariant();
                var value = WebUtility.HtmlDecode(attr.Groups["value"].Value.Trim());
                if (name == "data-type" || name == "data-lang")
                {
                    langType ??= value;
                }
                else if (name == "data-url")
                {
                    dataUrl = value;
                }
            }

            if (string.IsNullOrEmpty(dataUrl))
            {
                continue;
            }

            var langKey = MapLanguageKey(langType);
            if (langKey == null)
            {
                continue;
            }

            var providerName = MapProviderName(dataUrl);
            if (providerName == null)
            {
                continue;
            }

            if (!providersByLanguage.TryGetValue(langKey, out var langProviders))
            {
                langProviders = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                providersByLanguage[langKey] = langProviders;
            }

            // Direct megaplay.buzz URLs are preferred over gogoanime.me.uk wrapper links
            if (!langProviders.TryGetValue(providerName, out var existing)
                || (existing.Contains("gogoanime.me.uk", StringComparison.OrdinalIgnoreCase)
                    && !dataUrl.Contains("gogoanime.me.uk", StringComparison.OrdinalIgnoreCase)))
            {
                langProviders[providerName] = dataUrl;
            }
        }

        return new EpisodeDetails
        {
            Url = episodeUrl,
            TitleDe = null,
            TitleEn = null,
            ProvidersByLanguage = providersByLanguage,
        };
    }

    /// <inheritdoc />
    public override async Task<string> ResolveRedirectAsync(
        string redirectUrl,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(redirectUrl))
        {
            return redirectUrl;
        }

        // Unwrap gogoanime.me.uk/newplayer.php wrappers to their embedded megaplay.buzz iframe URL
        if (Uri.TryCreate(redirectUrl, UriKind.Absolute, out var uri)
            && uri.Host.Contains("gogoanime.me.uk", StringComparison.OrdinalIgnoreCase))
        {
            var html = await GetStringWithRefererAsync(redirectUrl, $"{BaseUrl}/", cancellationToken).ConfigureAwait(false);
            var iframeMatch = GoGoIframePattern.Match(html);
            if (iframeMatch.Success)
            {
                var iframeUrl = WebUtility.HtmlDecode(iframeMatch.Groups["src"].Value.Trim());
                return StripQueryParam(iframeUrl, "autostart");
            }

            throw new InvalidOperationException($"NineAnime: could not unwrap gogoanime.me.uk wrapper URL: {redirectUrl}");
        }

        return redirectUrl;
    }

    private async Task<List<BrowseItem>> FetchBrowseCardsAsync(string url, CancellationToken cancellationToken)
    {
        var html = await GetStringWithRefererAsync(url, $"{BaseUrl}/", cancellationToken).ConfigureAwait(false);
        return ParseCards(html).Select(c => new BrowseItem
        {
            Title = c.Title,
            Url = c.Url,
            CoverImageUrl = c.CoverImageUrl,
            Genre = c.Type,
            Source = SourceName,
        }).ToList();
    }

    private List<(string Title, string Url, string CoverImageUrl, string Type)> ParseCards(string html)
    {
        var items = new List<(string Title, string Url, string CoverImageUrl, string Type)>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (Match card in CardBlockPattern.Matches(html))
        {
            var hrefMatch = HrefAttrPattern.Match(card.Groups["attrs"].Value);
            if (!hrefMatch.Success)
            {
                continue;
            }

            var rawHref = WebUtility.HtmlDecode(hrefMatch.Groups["href"].Value.Trim());
            var seriesUrl = NormalizeToSeriesUrl(ResolveUrl(rawHref));
            if (string.IsNullOrEmpty(seriesUrl) || !seen.Add(seriesUrl))
            {
                continue;
            }

            var body = card.Groups["body"].Value;
            var titleMatch = CardTitlePattern.Match(body);
            if (!titleMatch.Success)
            {
                continue;
            }

            var title = CleanText(titleMatch.Groups["title"].Value);
            if (string.IsNullOrEmpty(title))
            {
                continue;
            }

            var imgMatch = ImgDataSrcPattern.Match(body);
            if (!imgMatch.Success)
            {
                imgMatch = ImgSrcPattern.Match(body);
            }

            var cover = imgMatch.Success ? ResolveUrl(imgMatch.Groups["src"].Value) : string.Empty;

            var typeMatch = CardTypePattern.Match(body);
            var type = typeMatch.Success ? CleanText(typeMatch.Groups["type"].Value) : string.Empty;

            items.Add((title, seriesUrl, cover, type));
        }

        return items;
    }

    private List<EpisodeRef> ParseEpisodeLinks(string html, string? expectedSlug)
    {
        var byNumber = new Dictionary<int, EpisodeRef>();

        foreach (Match m in WatchHrefPattern.Matches(html))
        {
            var slug = m.Groups["slug"].Value;
            if (!string.IsNullOrEmpty(expectedSlug)
                && !string.Equals(slug, expectedSlug, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (!int.TryParse(m.Groups["num"].Value, out var epNum) || epNum <= 0)
            {
                continue;
            }

            if (!byNumber.ContainsKey(epNum))
            {
                byNumber[epNum] = new EpisodeRef
                {
                    Number = epNum,
                    Url = ResolveUrl(m.Groups["href"].Value),
                    IsMovie = false,
                };
            }
        }

        return byNumber.Values.OrderBy(e => e.Number).ToList();
    }

    private string NormalizeToSeriesUrl(string url)
    {
        var stripped = MovieMarkerSuffixPattern.Replace(url.Trim(), string.Empty);
        if (!Uri.TryCreate(stripped, UriKind.Absolute, out var uri)
            || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            uri = null;
            if (stripped.StartsWith('/'))
            {
                Uri.TryCreate(new Uri(BaseUrl), stripped, out uri);
            }
        }

        if (uri == null)
        {
            return string.Empty;
        }

        var path = uri.AbsolutePath.TrimEnd('/');
        if (path.StartsWith("/watch/", StringComparison.OrdinalIgnoreCase))
        {
            var segment = path["/watch/".Length..];
            var slug = SeriesSlugSuffixPattern.Replace(segment, string.Empty);
            return $"{BaseUrl}/{slug}";
        }

        if (path.StartsWith("/anime/", StringComparison.OrdinalIgnoreCase))
        {
            var slug = path["/anime/".Length..];
            return $"{BaseUrl}/{slug}";
        }

        var rootWatchMatch = RootWatchPathPattern.Match(path);
        if (rootWatchMatch.Success)
        {
            return $"{BaseUrl}/{rootWatchMatch.Groups["slug"].Value}";
        }

        return $"{BaseUrl}{path}";
    }

    private static string? ExtractSlugFromUrl(string seriesUrl)
    {
        if (!Uri.TryCreate(seriesUrl, UriKind.Absolute, out var uri))
        {
            return null;
        }

        var path = uri.AbsolutePath.TrimEnd('/');
        if (path.StartsWith("/anime/", StringComparison.OrdinalIgnoreCase))
        {
            return path["/anime/".Length..];
        }

        if (path.StartsWith("/watch/", StringComparison.OrdinalIgnoreCase))
        {
            var segment = path["/watch/".Length..];
            return SeriesSlugSuffixPattern.Replace(segment, string.Empty);
        }

        var trimmed = path.Trim('/');
        if (!string.IsNullOrEmpty(trimmed) && !trimmed.Contains('/') && !string.Equals(trimmed, "search", StringComparison.OrdinalIgnoreCase))
        {
            return SeriesSlugSuffixPattern.Replace(trimmed, string.Empty);
        }

        return null;
    }

    private string ResolveUrl(string raw)
    {
        var decoded = WebUtility.HtmlDecode(raw.Trim());
        if (string.IsNullOrEmpty(decoded))
        {
            return string.Empty;
        }

        if (Uri.TryCreate(decoded, UriKind.Absolute, out var abs)
            && (abs.Scheme == Uri.UriSchemeHttp || abs.Scheme == Uri.UriSchemeHttps))
        {
            return abs.ToString();
        }

        if (Uri.TryCreate(new Uri(BaseUrl), decoded, out var resolved))
        {
            return resolved.ToString();
        }

        return decoded;
    }

    private static string? MapLanguageKey(string? langType)
    {
        return langType?.ToLowerInvariant() switch
        {
            "dub" => "1",
            "sub" => "2",
            _ => null,
        };
    }

    private static string? MapProviderName(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri))
        {
            return null;
        }

        var host = uri.Host.ToLowerInvariant();
        if (host.Contains("9animez", StringComparison.Ordinal))
        {
            return "NineAnimeZ";
        }

        if (host.Contains("megaplay.buzz", StringComparison.Ordinal)
            || host.Contains("gogoanime.me.uk", StringComparison.Ordinal))
        {
            return "MegaPlay";
        }

        if (host.Contains("voe", StringComparison.Ordinal))
        {
            return "VOE";
        }

        if (host.Contains("vidmoly", StringComparison.Ordinal))
        {
            return "Vidmoly";
        }

        if (host.Contains("vidoza", StringComparison.Ordinal))
        {
            return "Vidoza";
        }

        if (host.Contains("filemoon", StringComparison.Ordinal))
        {
            return "Filemoon";
        }

        return null;
    }

    private static string StripQueryParam(string url, string paramName)
    {
        var cleaned = Regex.Replace(url, $@"[?&]{Regex.Escape(paramName)}=[^&]*", string.Empty, RegexOptions.IgnoreCase);
        // If stripping the first ?param left an orphaned &, fix the first & back to ?
        if (!cleaned.Contains('?') && cleaned.Contains('&'))
        {
            var idx = cleaned.IndexOf('&');
            cleaned = string.Concat(cleaned.AsSpan(0, idx), "?", cleaned.AsSpan(idx + 1));
        }

        return cleaned;
    }

    private static string CleanText(string raw)
    {
        var noTags = HtmlTagPattern.Replace(raw, string.Empty);
        var decoded = WebUtility.HtmlDecode(noTags);
        return MultiWhitespacePattern.Replace(decoded, " ").Trim();
    }

    private async Task<string> GetStringWithRefererAsync(string url, string referer, CancellationToken cancellationToken)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        req.Headers.TryAddWithoutValidation("Referer", referer);
        using var resp = await HttpClient.SendAsync(req, cancellationToken).ConfigureAwait(false);
        resp.EnsureSuccessStatusCode();
        return await resp.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
    }
}
