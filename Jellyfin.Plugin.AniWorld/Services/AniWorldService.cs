using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.AniWorld.Services;

/// <summary>
/// Service for interacting with the aniworld.to website (2026 redesigned template).
/// </summary>
public class AniWorldService : StreamingSiteService
{
    // ── Season / episode / search link patterns ──────────────────────
    private static readonly Regex AniWorldSeasonLinkPattern = new(
        @"href=""(?:https?://(?:www\.)?aniworld\.to)?(/anime/[^""]+/staffel-\d+)/?""",
        RegexOptions.Compiled);

    private static readonly Regex AniWorldEpisodeListPattern = new(
        @"href=""(?:https?://(?:www\.)?aniworld\.to)?(/anime/[^""]+/staffel-\d+/episode-\d+)""",
        RegexOptions.Compiled);

    private static readonly Regex AniWorldSearchFilterPattern = new(
        @"^/anime/[a-zA-Z0-9\-_]+/?$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex AniWorldBrowseItemPattern = new(
        @"<a\s[^>]*href=""(?<url>/anime/[^""]+)""[^>]*>(?<inner>.*?)</a>",
        RegexOptions.Singleline | RegexOptions.Compiled);

    // ── Series page extraction patterns ──────────────────────────────
    private static readonly Regex AniWorldTitlePattern = new(
        @"<h1[^>]*class=""[^""]*(?:series-hero__title|h2)[^""]*""[^>]*>\s*(?<title>.+?)\s*</h1>",
        RegexOptions.Singleline | RegexOptions.Compiled);

    private static readonly Regex AniWorldDescriptionPattern = new(
        @"<span[^>]*data-desc-body[^>]*>\s*(?<desc>.*?)\s*</span>",
        RegexOptions.Singleline | RegexOptions.Compiled);

    private static readonly Regex AniWorldDescriptionFallbackPattern = new(
        @"<span[^>]*class=""description-text""[^>]*>\s*(?<desc>.*?)\s*</span>",
        RegexOptions.Singleline | RegexOptions.Compiled);

    private static readonly Regex AniWorldPosterPattern = new(
        @"<img[^>]+(?:data-)?src=""(?<src>(?:https?://(?:www\.)?aniworld\.to)?/media/images/channel/desktop/[^""]+)""",
        RegexOptions.Compiled);

    private static readonly Regex AniWorldGenreTagPattern = new(
        @"<a[^>]*href=""/genre/[^""]+""[^>]*class=""[^""]*series-genre-tag[^""]*""[^>]*>(?<genre>[^<]+)</a>",
        RegexOptions.Singleline | RegexOptions.Compiled);

    private static readonly Regex AniWorldGenreFallbackPattern = new(
        @"<a[^>]*href=""/genre/[^""]+""[^>]*>(?<genre>[^<]+)</a>",
        RegexOptions.Compiled);

    // ── Episode page extraction patterns ─────────────────────────────
    private static readonly Regex AniWorldEpTitleMainPattern = new(
        @"<span[^>]*class=""[^""]*episode-title__main[^""]*""[^>]*>\s*(?<title>.*?)\s*</span>",
        RegexOptions.Singleline | RegexOptions.Compiled);

    private static readonly Regex AniWorldProviderElementPattern = new(
        @"<(?:button|a|li)\b[^>]*\bdata-play-url=""[^""]+""[^>]*>",
        RegexOptions.Singleline | RegexOptions.Compiled);

    private static readonly Regex PlayUrlAttrPattern = new(
        @"\bdata-play-url=""(?<val>[^""]+)""",
        RegexOptions.Compiled);

    private static readonly Regex ProviderNameAttrPattern = new(
        @"\bdata-provider-name=""(?<val>[^""]+)""",
        RegexOptions.Compiled);

    private static readonly Regex LanguageIdAttrPattern = new(
        @"\bdata-language-id=""(?<val>\d+)""",
        RegexOptions.Compiled);

    private static readonly Regex TrackKeyAttrPattern = new(
        @"\bdata-track-key=""(?<val>[^""]+)""",
        RegexOptions.Compiled);

    private static readonly Regex LanguageLabelAttrPattern = new(
        @"\bdata-language-label=""(?<val>[^""]+)""",
        RegexOptions.Compiled);

    private static readonly Regex SeriesSlugPattern = new(
        @"/anime/(?<slug>[^/?\#]+)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>
    /// Initializes a new instance of the <see cref="AniWorldService"/> class.
    /// </summary>
    public AniWorldService(IHttpClientFactory httpClientFactory, ILogger<AniWorldService> logger)
        : base(httpClientFactory.CreateClient("AniWorld"), logger)
    {
    }

    /// <inheritdoc />
    public override string SourceName => "aniworld";

    /// <inheritdoc />
    protected override string BaseUrl => "https://aniworld.to";

    /// <inheritdoc />
    protected override string SearchUrl => "https://aniworld.to/api/search/suggest";

    /// <inheritdoc />
    protected override string SeriesPathPrefix => "/anime/";

    /// <inheritdoc />
    protected override string PopularPath => "/beliebte-animes";

    /// <inheritdoc />
    protected override string NewSectionHeading => "Neue Staffeln";

    /// <inheritdoc />
    protected override Regex SeasonLinkPattern => AniWorldSeasonLinkPattern;

    /// <inheritdoc />
    protected override Regex EpisodeListPattern => AniWorldEpisodeListPattern;

    /// <inheritdoc />
    protected override Regex SearchFilterPattern => AniWorldSearchFilterPattern;

    /// <inheritdoc />
    protected override Regex BrowseItemPattern => AniWorldBrowseItemPattern;

    // ── Search (GET /api/search/suggest?term=...) ────────────────────

    /// <summary>
    /// Searches for anime using GET /api/search/suggest?term=keyword.
    /// Response format: {"shows": [{"name": "...", "url": "/anime/..."}]}
    /// </summary>
    public override async Task<List<SearchResult>> SearchAsync(string keyword, CancellationToken cancellationToken = default)
    {
        var url = $"{SearchUrl}?term={Uri.EscapeDataString(keyword)}";
        Logger.LogDebug("AniWorld search: {Url}", url);

        var response = await HttpClient.GetAsync(url, cancellationToken).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();

        var json = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        Logger.LogDebug("AniWorld search response length: {Length}", json.Length);

        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;

        var results = new List<SearchResult>();

        if (root.TryGetProperty("shows", out var shows) && shows.ValueKind == JsonValueKind.Array)
        {
            foreach (var show in shows.EnumerateArray())
            {
                var name = show.TryGetProperty("name", out var n) ? n.GetString() ?? string.Empty : string.Empty;
                var link = show.TryGetProperty("url", out var u) ? u.GetString() ?? string.Empty : string.Empty;

                link = NormalizeAniWorldLink(link);

                if (string.IsNullOrEmpty(link) || !SearchFilterPattern.IsMatch(link))
                {
                    continue;
                }

                results.Add(new SearchResult
                {
                    Title = StripHtml(name),
                    Url = $"{BaseUrl}{link}",
                    Description = string.Empty,
                    Source = SourceName,
                });
            }
        }

        return results;
    }

    // ── Series info ──────────────────────────────────────────────────

    /// <summary>
    /// Gets detailed information about an anime series from the redesigned aniworld.to page.
    /// </summary>
    public override async Task<SeriesInfo> GetSeriesInfoAsync(string seriesUrl, CancellationToken cancellationToken = default)
    {
        var normalizedUrl = NormalizeAniWorldUrl(seriesUrl);
        var html = await FetchPageAsync(normalizedUrl, cancellationToken).ConfigureAwait(false);

        // Title: <h1 class="series-hero__title fw-bold">Title</h1>
        var titleMatch = AniWorldTitlePattern.Match(html);
        var title = titleMatch.Success
            ? DecodeHtml(Regex.Replace(titleMatch.Groups["title"].Value.Trim(), "<[^>]+>", string.Empty)).Trim()
            : "Unknown";

        // Description: <span data-desc-body>...</span>
        var descMatch = AniWorldDescriptionPattern.Match(html);
        if (!descMatch.Success)
        {
            descMatch = AniWorldDescriptionFallbackPattern.Match(html);
        }

        var description = descMatch.Success
            ? DecodeHtml(Regex.Replace(descMatch.Groups["desc"].Value.Trim(), "<[^>]+>", string.Empty)).Trim()
            : string.Empty;

        // Cover: first /media/images/channel/desktop/... poster image
        var coverUrl = string.Empty;
        var posterMatch = AniWorldPosterPattern.Match(html);
        if (posterMatch.Success)
        {
            coverUrl = posterMatch.Groups["src"].Value;
            if (!coverUrl.StartsWith("http", StringComparison.OrdinalIgnoreCase))
            {
                coverUrl = $"{BaseUrl}{coverUrl}";
            }
        }

        // Genres: <a href="/genre/..." class="series-genre-tag ...">Action</a>
        var genreMatches = AniWorldGenreTagPattern.Matches(html);
        if (genreMatches.Count == 0)
        {
            genreMatches = AniWorldGenreFallbackPattern.Matches(html);
        }

        var genres = genreMatches
            .Select(m => DecodeHtml(m.Groups["genre"].Value.Trim()))
            .Where(g => !string.IsNullOrEmpty(g))
            .Distinct()
            .ToList();

        // Seasons: filter to current series slug so recommendation links are never included
        var slugMatch = SeriesSlugPattern.Match(normalizedUrl);
        var slugPrefix = slugMatch.Success ? $"/anime/{slugMatch.Groups["slug"].Value}/staffel-" : null;

        var allSeasons = SeasonLinkPattern.Matches(html)
            .Select(m => m.Groups[1].Value)
            .Where(path => slugPrefix == null || path.StartsWith(slugPrefix, StringComparison.OrdinalIgnoreCase))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Select(path =>
            {
                var numMatch = Regex.Match(path, @"staffel-(\d+)");
                return new SeasonRef
                {
                    Url = $"{BaseUrl}{path}",
                    Number = numMatch.Success ? int.Parse(numMatch.Groups[1].Value) : 0,
                };
            })
            .OrderBy(s => s.Number)
            .ToList();

        // aniworld.to now hosts movies/OVAs under staffel-0 instead of /filme.
        // Expose staffel-0 via HasMovies when regular seasons exist so Season 1 is selected by default
        // and the UI Movies button works seamlessly.
        var hasStaffel0 = allSeasons.Any(s => s.Number == 0);
        var regularSeasons = allSeasons.Where(s => s.Number > 0).ToList();

        var seasons = regularSeasons.Count > 0 ? regularSeasons : allSeasons;
        var hasMovies = regularSeasons.Count > 0 && hasStaffel0;

        return new SeriesInfo
        {
            Title = title,
            Url = normalizedUrl,
            CoverImageUrl = coverUrl,
            Description = description,
            Genres = genres,
            Seasons = seasons,
            HasMovies = hasMovies,
        };
    }

    // ── Episodes ─────────────────────────────────────────────────────

    /// <summary>
    /// Gets episodes for a given season (or movies via /filme -> /staffel-0).
    /// </summary>
    public override async Task<List<EpisodeRef>> GetEpisodesAsync(string seasonUrl, CancellationToken cancellationToken = default)
    {
        var normalizedUrl = NormalizeAniWorldUrl(seasonUrl);
        var isMovies = false;

        if (normalizedUrl.EndsWith("/filme", StringComparison.OrdinalIgnoreCase))
        {
            normalizedUrl = normalizedUrl[..^"/filme".Length] + "/staffel-0";
            isMovies = true;
        }
        else if (normalizedUrl.Contains("/staffel-0", StringComparison.OrdinalIgnoreCase))
        {
            isMovies = true;
        }

        var html = await FetchPageAsync(normalizedUrl, cancellationToken).ConfigureAwait(false);

        // Restrict matches to the requested season path if recognizable
        var seasonPathMatch = Regex.Match(normalizedUrl, @"(/anime/[^/?\#]+/staffel-\d+)", RegexOptions.IgnoreCase);
        var seasonPathPrefix = seasonPathMatch.Success ? seasonPathMatch.Groups[1].Value + "/episode-" : null;

        var episodes = EpisodeListPattern.Matches(html)
            .Select(m => m.Groups[1].Value)
            .Where(path => seasonPathPrefix == null || path.StartsWith(seasonPathPrefix, StringComparison.OrdinalIgnoreCase))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Select(path =>
            {
                var numMatch = Regex.Match(path, @"episode-(\d+)");
                return new EpisodeRef
                {
                    Url = $"{BaseUrl}{path}",
                    Number = numMatch.Success ? int.Parse(numMatch.Groups[1].Value) : 0,
                    IsMovie = isMovies,
                };
            })
            .OrderBy(e => e.Number)
            .ToList();

        return episodes;
    }

    // ── Episode details ──────────────────────────────────────────────

    /// <summary>
    /// Gets episode title and provider links using data-play-url, data-provider-name, and data-language-id.
    /// </summary>
    public override async Task<EpisodeDetails> GetEpisodeDetailsAsync(string episodeUrl, CancellationToken cancellationToken = default)
    {
        var normalizedUrl = NormalizeAniWorldUrl(episodeUrl);
        var html = await FetchPageAsync(normalizedUrl, cancellationToken).ConfigureAwait(false);

        var titleMatch = AniWorldEpTitleMainPattern.Match(html);
        var titleDe = titleMatch.Success
            ? DecodeHtml(Regex.Replace(titleMatch.Groups["title"].Value.Trim(), "<[^>]+>", string.Empty)).Trim()
            : null;

        var providers = new Dictionary<string, Dictionary<string, string>>();

        foreach (Match elemMatch in AniWorldProviderElementPattern.Matches(html))
        {
            var tag = elemMatch.Value;

            var playUrlMatch = PlayUrlAttrPattern.Match(tag);
            var providerMatch = ProviderNameAttrPattern.Match(tag);
            if (!playUrlMatch.Success || !providerMatch.Success)
            {
                continue;
            }

            var playUrl = DecodeHtml(playUrlMatch.Groups["val"].Value.Trim());
            var provider = DecodeHtml(providerMatch.Groups["val"].Value.Trim());

            if (string.IsNullOrEmpty(playUrl)
                || string.IsNullOrEmpty(provider)
                || string.Equals(provider, "Anbieter", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var langKey = ResolveLanguageKey(tag);
            if (string.IsNullOrEmpty(langKey))
            {
                continue;
            }

            if (!providers.ContainsKey(langKey))
            {
                providers[langKey] = new Dictionary<string, string>();
            }

            var redirectUrl = playUrl.StartsWith("http", StringComparison.OrdinalIgnoreCase)
                ? playUrl
                : $"{BaseUrl}{playUrl}";

            providers[langKey][provider] = redirectUrl;
        }

        return new EpisodeDetails
        {
            Url = normalizedUrl,
            TitleDe = string.IsNullOrWhiteSpace(titleDe) ? null : titleDe,
            TitleEn = null,
            ProvidersByLanguage = providers,
        };
    }

    // ── Browse (Popular & New Releases) ──────────────────────────────

    /// <summary>
    /// Gets popular anime from /beliebte-animes ("Meistgesehen" section).
    /// </summary>
    public override async Task<List<BrowseItem>> GetPopularAsync(CancellationToken cancellationToken = default)
    {
        var html = await FetchPageAsync($"{BaseUrl}{PopularPath}", cancellationToken).ConfigureAwait(false);
        return ExtractSection(html, new[] { @"Meistgesehen", @"Beliebt" }, 1);
    }

    /// <summary>
    /// Gets newly added/updated anime from /beliebte-animes ("Neue Staffeln" section).
    /// </summary>
    public override async Task<List<BrowseItem>> GetNewReleasesAsync(CancellationToken cancellationToken = default)
    {
        var html = await FetchPageAsync($"{BaseUrl}{PopularPath}", cancellationToken).ConfigureAwait(false);
        return ExtractSection(html, new[] { @"Neue\s+Staffeln", @"Neue\s+Animes" }, 0);
    }

    // ── Private helpers ──────────────────────────────────────────────

    /// <summary>
    /// Normalizes legacy /anime/stream/{slug}... URLs to /anime/{slug}... so existing
    /// watched series or history entries continue to work without HTTPS-to-HTTP redirect issues.
    /// </summary>
    private static string NormalizeAniWorldUrl(string url)
    {
        if (string.IsNullOrEmpty(url))
        {
            return url;
        }

        return Regex.Replace(url, @"/anime/stream/", "/anime/", RegexOptions.IgnoreCase);
    }

    private static string NormalizeAniWorldLink(string link)
    {
        if (string.IsNullOrEmpty(link))
        {
            return link;
        }

        if (link.StartsWith("/anime/stream/", StringComparison.OrdinalIgnoreCase))
        {
            var slug = link["/anime/stream/".Length..].Trim('/').Split('/')[0];
            return string.IsNullOrEmpty(slug) ? link : $"/anime/{slug}";
        }

        if (link.StartsWith("/anime/", StringComparison.OrdinalIgnoreCase))
        {
            var slug = link["/anime/".Length..].Trim('/').Split('/')[0];
            return string.IsNullOrEmpty(slug) ? link : $"/anime/{slug}";
        }

        return link;
    }

    private static string? ResolveLanguageKey(string tag)
    {
        var langIdMatch = LanguageIdAttrPattern.Match(tag);
        if (langIdMatch.Success)
        {
            return langIdMatch.Groups["val"].Value;
        }

        var trackMatch = TrackKeyAttrPattern.Match(tag);
        if (trackMatch.Success)
        {
            var track = trackMatch.Groups["val"].Value.Trim().ToLowerInvariant();
            if (track == "de")
            {
                return "1";
            }

            if (track == "ja+en" || track == "en")
            {
                return "2";
            }

            if (track == "ja+de")
            {
                return "3";
            }
        }

        var labelMatch = LanguageLabelAttrPattern.Match(tag);
        if (labelMatch.Success)
        {
            var label = labelMatch.Groups["val"].Value.Trim();
            if (label.Contains("Deutsch", StringComparison.OrdinalIgnoreCase)
                && label.Contains("Untertitel", StringComparison.OrdinalIgnoreCase))
            {
                return "3";
            }

            if (label.Contains("Deutsch", StringComparison.OrdinalIgnoreCase))
            {
                return "1";
            }

            if (label.Contains("Englisch", StringComparison.OrdinalIgnoreCase))
            {
                return "2";
            }
        }

        return null;
    }

    private List<BrowseItem> ExtractSection(string fullHtml, string[] headingHints, int fallbackIndex)
    {
        string? sectionHtml = null;

        foreach (var hint in headingHints)
        {
            var h2Pattern = new Regex(@"<h2[^>]*>[^<]*" + hint, RegexOptions.IgnoreCase | RegexOptions.Singleline);
            var match = h2Pattern.Match(fullHtml);
            if (match.Success)
            {
                var rest = fullHtml[match.Index..];
                var nextSection = Regex.Match(rest[50..], @"<div[^>]*class=""[^""]*\bmb-5\b");
                sectionHtml = nextSection.Success ? rest[..(nextSection.Index + 50)] : rest;
                break;
            }
        }

        if (sectionHtml == null)
        {
            var mb5Starts = Regex.Matches(fullHtml, @"<div[^>]*class=""[^""]*\bmb-5\b")
                .Select(m => m.Index)
                .ToList();

            if (fallbackIndex < mb5Starts.Count)
            {
                var start = mb5Starts[fallbackIndex];
                var end = fallbackIndex + 1 < mb5Starts.Count
                    ? mb5Starts[fallbackIndex + 1]
                    : fullHtml.Length;
                sectionHtml = fullHtml[start..end];
            }
        }

        if (string.IsNullOrEmpty(sectionHtml))
        {
            Logger.LogWarning("Could not find aniworld.to browse section");
            return new List<BrowseItem>();
        }

        return ExtractCards(sectionHtml);
    }

    private List<BrowseItem> ExtractCards(string sectionHtml)
    {
        var results = new List<BrowseItem>();
        var seenSlugs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (Match m in AniWorldBrowseItemPattern.Matches(sectionHtml))
        {
            var path = m.Groups["url"].Value;
            var inner = m.Groups["inner"].Value;

            var parts = path.Trim('/').Split('/');
            if (parts.Length < 2)
            {
                continue;
            }

            var seriesSlug = parts[1];
            if (!seenSlugs.Add(seriesSlug))
            {
                continue;
            }

            var seriesUrl = $"{BaseUrl}/anime/{seriesSlug}";

            var title = string.Empty;
            var altMatch = Regex.Match(inner, @"<img[^>]+\balt=""([^""]+)""");
            if (altMatch.Success)
            {
                title = DecodeHtml(altMatch.Groups[1].Value.Trim());
            }
            else
            {
                var titleAttr = Regex.Match(inner, @"\btitle=""([^""]+)""");
                if (titleAttr.Success)
                {
                    title = DecodeHtml(titleAttr.Groups[1].Value.Trim());
                }
            }

            var posterUrl = string.Empty;
            var dataSrcMatch = Regex.Match(inner, @"<img[^>]+\bdata-src=""((?:https?://|/)[^""]+)""");
            if (dataSrcMatch.Success)
            {
                var raw = dataSrcMatch.Groups[1].Value.Trim();
                posterUrl = raw.StartsWith("http", StringComparison.OrdinalIgnoreCase) ? raw : $"{BaseUrl}{raw}";
            }
            else
            {
                var srcMatch = Regex.Match(inner, @"<img[^>]+\bsrc=""((?:https?://|/)[^""]+)""");
                if (srcMatch.Success)
                {
                    var raw = srcMatch.Groups[1].Value.Trim();
                    posterUrl = raw.StartsWith("http", StringComparison.OrdinalIgnoreCase) ? raw : $"{BaseUrl}{raw}";
                }
            }

            if (!string.IsNullOrEmpty(title) || !string.IsNullOrEmpty(posterUrl))
            {
                results.Add(new BrowseItem
                {
                    Title = title,
                    Url = seriesUrl,
                    CoverImageUrl = posterUrl,
                    Genre = string.Empty,
                    Source = SourceName,
                });
            }
        }

        return results;
    }
}
