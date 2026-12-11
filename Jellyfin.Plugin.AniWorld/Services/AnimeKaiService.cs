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
/// Service for interacting with AnimeKai (https://animekai.be or custom configured URL).
/// Each watch page (/watch/{slug}) represents a season or movie with an episode list
/// and per-episode JSON sources (/watch/{slug}/ep/{n}/sources) pointing to MegaPlay embeds.
/// </summary>
public class AnimeKaiService : StreamingSiteService
{
    private const string DefaultBaseUrl = "https://animekai.be";
    private const string MovieMarker = "#akmovie";

    private static readonly Regex WatchSlugPattern = new(
        @"/watch/(?<slug>[^/?#]+)(?:/ep-(?<ep>\d+))?",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex BrowseCardPattern = new(
        @"<div\s+class=""aitem"">(?<inner>.*?)</div>\s*</div>\s*</div>",
        RegexOptions.Singleline | RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex CardLinkPattern = new(
        @"<a\b[^>]*class=""title""[^>]*href=""(?<href>[^""]+)""[^>]*>(?<title>.*?)</a>",
        RegexOptions.Singleline | RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex CardPosterPattern = new(
        @"<a\b[^>]*class=""poster""[^>]*>.*?<img\b[^>]*\bsrc=""(?<src>[^""]+)""",
        RegexOptions.Singleline | RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex BoldTagPattern = new(
        @"<span><b>(?<val>[^<]+)</b></span>",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex SeriesTitlePattern = new(
        @"<h1\b[^>]*class=""[^""]*\btitle\b[^""]*""[^>]*>(?<title>.*?)</h1>",
        RegexOptions.Singleline | RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex SeriesPosterPattern = new(
        @"<div\s+class=""poster"">\s*<div>\s*<img\b[^>]*\bsrc=""(?<src>[^""]+)""",
        RegexOptions.Singleline | RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex DescriptionPattern = new(
        @"<div\b[^>]*id=""synopsis-text""[^>]*>(?<desc>.*?)</div>",
        RegexOptions.Singleline | RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex GenreLinkPattern = new(
        @"<a\b[^>]*href=""[^""]*/genres/[^""]+""[^>]*>(?<genre>[^<]+)</a>",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex MainEntityBlockPattern = new(
        @"id=""main-entity""(?<block>.*?)</section>",
        RegexOptions.Singleline | RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex MovieBadgePattern = new(
        @"<span>\s*<b>\s*MOVIE\s*</b>\s*</span>",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex EpisodeAnchorPattern = new(
        @"<a\b[^>]*href=""(?:https?://[^/""]+)?(?<path>/watch/[^/""]+/ep-(?<ep>\d+))""[^>]*>",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex UnusedPattern = new(@"\x00", RegexOptions.Compiled);

    /// <summary>
    /// Initializes a new instance of the <see cref="AnimeKaiService"/> class.
    /// </summary>
    public AnimeKaiService(IHttpClientFactory httpClientFactory, ILogger<AnimeKaiService> logger)
        : base(httpClientFactory.CreateClient("AnimeKai"), logger)
    {
    }

    /// <inheritdoc />
    public override string SourceName => "animekai";

    /// <inheritdoc />
    protected override string BaseUrl
    {
        get
        {
            var custom = Plugin.Instance?.Configuration?.AnimeKaiBaseUrl;
            return string.IsNullOrWhiteSpace(custom) ? DefaultBaseUrl : custom.TrimEnd('/');
        }
    }

    /// <inheritdoc />
    protected override string SearchUrl => $"{BaseUrl}/browse";

    /// <inheritdoc />
    protected override string SeriesPathPrefix => "/watch/";

    /// <inheritdoc />
    protected override string PopularPath => "/browse?sort=most_viewed";

    /// <inheritdoc />
    protected override string NewSectionHeading => string.Empty;

    /// <inheritdoc />
    protected override Regex SeasonLinkPattern => UnusedPattern;

    /// <inheritdoc />
    protected override Regex EpisodeListPattern => UnusedPattern;

    /// <inheritdoc />
    protected override Regex SearchFilterPattern => UnusedPattern;

    /// <summary>
    /// Searches AnimeKai via /browse?keyword=... (with /api/search/suggest fallback).
    /// </summary>
    public override async Task<List<SearchResult>> SearchAsync(string keyword, CancellationToken cancellationToken = default)
    {
        Logger.LogDebug("animekai search: {Keyword}", keyword);

        var html = await FetchPageAsync($"{BaseUrl}/browse?keyword={Uri.EscapeDataString(keyword)}", cancellationToken)
            .ConfigureAwait(false);
        var items = ParseBrowseCards(html);

        if (items.Count > 0)
        {
            return items.Take(30)
                .Select(i => new SearchResult
                {
                    Title = i.Title,
                    Url = i.Url,
                    Description = string.Empty,
                    Source = SourceName,
                })
                .ToList();
        }

        // Fallback to JSON search suggest endpoint
        var suggestJson = await FetchPageAsync(
            $"{BaseUrl}/api/search/suggest?q={Uri.EscapeDataString(keyword)}",
            cancellationToken).ConfigureAwait(false);

        var results = new List<SearchResult>();
        try
        {
            using var doc = JsonDocument.Parse(suggestJson);
            if (doc.RootElement.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in doc.RootElement.EnumerateArray())
                {
                    var slug = item.TryGetProperty("slug", out var sEl) ? sEl.GetString() : null;
                    var title = item.TryGetProperty("title", out var tEl) ? tEl.GetString() : null;
                    if (string.IsNullOrWhiteSpace(slug) || string.IsNullOrWhiteSpace(title))
                    {
                        continue;
                    }

                    results.Add(new SearchResult
                    {
                        Title = title,
                        Url = $"{BaseUrl}/watch/{slug}",
                        Description = string.Empty,
                        Source = SourceName,
                    });
                }
            }
        }
        catch (JsonException ex)
        {
            Logger.LogDebug(ex, "animekai suggest JSON parse failed for {Keyword}", keyword);
        }

        return results;
    }

    /// <summary>
    /// Gets detailed metadata for an AnimeKai watch page.
    /// Movies with a single episode expose Season 0 with #akmovie; series expose Season 1.
    /// </summary>
    public override async Task<SeriesInfo> GetSeriesInfoAsync(string seriesUrl, CancellationToken cancellationToken = default)
    {
        var (slug, _) = ExtractSlugAndEpisode(seriesUrl);
        var canonicalUrl = $"{BaseUrl}/watch/{slug}";
        var html = await FetchPageAsync(canonicalUrl, cancellationToken).ConfigureAwait(false);

        var title = MatchedText(SeriesTitlePattern.Match(html), "title") ?? "Unknown";
        var posterMatch = SeriesPosterPattern.Match(html);
        var poster = posterMatch.Success ? ToAbsoluteUrl(posterMatch.Groups["src"].Value.Trim()) : string.Empty;

        var descMatch = DescriptionPattern.Match(html);
        var description = descMatch.Success ? StripHtml(descMatch.Groups["desc"].Value) : string.Empty;

        var entityBlock = MainEntityBlockPattern.Match(html);
        var entityHtml = entityBlock.Success ? entityBlock.Groups["block"].Value : html;

        var genres = GenreLinkPattern.Matches(entityHtml)
            .Select(m => DecodeHtml(m.Groups["genre"].Value.Trim()))
            .Where(g => !string.IsNullOrWhiteSpace(g))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        var epCount = ParseEpisodeNumbers(html, slug).Count;
        var isMovie = MovieBadgePattern.IsMatch(entityHtml) && epCount <= 1;

        var seasons = new List<SeasonRef>
        {
            new()
            {
                Url = isMovie ? $"{canonicalUrl}{MovieMarker}" : canonicalUrl,
                Number = isMovie ? 0 : 1,
            },
        };

        return new SeriesInfo
        {
            Title = title,
            Url = canonicalUrl,
            CoverImageUrl = poster,
            Description = description,
            Genres = genres,
            Seasons = seasons,
        };
    }

    /// <summary>
    /// Lists episodes on the AnimeKai watch page.
    /// </summary>
    public override async Task<List<EpisodeRef>> GetEpisodesAsync(string seasonUrl, CancellationToken cancellationToken = default)
    {
        var isMovie = seasonUrl.Contains(MovieMarker, StringComparison.OrdinalIgnoreCase);
        var (slug, _) = ExtractSlugAndEpisode(seasonUrl);
        var canonicalUrl = $"{BaseUrl}/watch/{slug}";
        var html = await FetchPageAsync(canonicalUrl, cancellationToken).ConfigureAwait(false);

        if (!isMovie)
        {
            var entityBlock = MainEntityBlockPattern.Match(html);
            var entityHtml = entityBlock.Success ? entityBlock.Groups["block"].Value : html;
            var epCount = ParseEpisodeNumbers(html, slug).Count;
            isMovie = MovieBadgePattern.IsMatch(entityHtml) && epCount <= 1;
        }

        var numbers = ParseEpisodeNumbers(html, slug);
        if (numbers.Count == 0 && isMovie)
        {
            numbers.Add(1);
        }

        return numbers.Select(num => new EpisodeRef
        {
            Url = isMovie ? $"{canonicalUrl}/ep-{num}{MovieMarker}" : $"{canonicalUrl}/ep-{num}",
            Number = num,
            IsMovie = isMovie,
        }).ToList();
    }

    /// <summary>
    /// Fetches embed links for a single episode from /watch/{slug}/ep/{n}/sources.
    /// Maps "sub"/"h-sub" to language key "2" (English Sub) and "dub" to "1" (English Dub).
    /// </summary>
    public override async Task<EpisodeDetails> GetEpisodeDetailsAsync(string episodeUrl, CancellationToken cancellationToken = default)
    {
        var (slug, epNum) = ExtractSlugAndEpisode(episodeUrl);
        var apiUrl = $"{BaseUrl}/watch/{slug}/ep/{epNum}/sources";

        using var request = new HttpRequestMessage(HttpMethod.Get, apiUrl);
        request.Headers.Add("X-Requested-With", "XMLHttpRequest");
        request.Headers.Add("Referer", $"{BaseUrl}/watch/{slug}");
        request.Headers.Accept.ParseAdd("application/json");

        using var response = await HttpClient.SendAsync(request, cancellationToken).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        var json = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);

        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;

        string? title = null;
        if (root.TryGetProperty("episode", out var epEl) && epEl.ValueKind == JsonValueKind.Object)
        {
            if (epEl.TryGetProperty("title_english", out var te) && te.ValueKind == JsonValueKind.String)
            {
                title = te.GetString();
            }
        }

        var details = new EpisodeDetails
        {
            Url = episodeUrl,
            TitleEn = title,
            TitleDe = title,
        };

        if (!root.TryGetProperty("sources", out var sourcesEl) || sourcesEl.ValueKind != JsonValueKind.Object)
        {
            return details;
        }

        // Order matters: "sub" (softsub) is added before "h-sub" (hardsub) under key "2"
        // so softsub with external VTT captions wins when both are present.
        var langMappings = new (string JsonKey, string LangKey)[]
        {
            ("sub", "2"),
            ("h-sub", "2"),
            ("dub", "1"),
        };

        foreach (var (jsonKey, langKey) in langMappings)
        {
            if (!sourcesEl.TryGetProperty(jsonKey, out var arr) || arr.ValueKind != JsonValueKind.Array)
            {
                continue;
            }

            foreach (var src in arr.EnumerateArray())
            {
                if (src.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }

                var sourceUrl = src.TryGetProperty("source_url", out var uEl) ? uEl.GetString() : null;
                if (string.IsNullOrWhiteSpace(sourceUrl) ||
                    !Uri.TryCreate(sourceUrl, UriKind.Absolute, out var uri) ||
                    uri.Scheme != Uri.UriSchemeHttps)
                {
                    continue;
                }

                var provider = MapProvider(uri);
                if (provider == null)
                {
                    continue;
                }

                if (!details.ProvidersByLanguage.TryGetValue(langKey, out var providers))
                {
                    providers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                    details.ProvidersByLanguage[langKey] = providers;
                }

                providers.TryAdd(provider, sourceUrl);
            }
        }

        return details;
    }

    /// <inheritdoc />
    public override async Task<List<BrowseItem>> GetPopularAsync(CancellationToken cancellationToken = default)
    {
        var html = await FetchPageAsync($"{BaseUrl}{PopularPath}", cancellationToken).ConfigureAwait(false);
        return ParseBrowseCards(html);
    }

    /// <inheritdoc />
    public override async Task<List<BrowseItem>> GetNewReleasesAsync(CancellationToken cancellationToken = default)
    {
        var html = await FetchPageAsync($"{BaseUrl}/browse?sort=updated_date", cancellationToken).ConfigureAwait(false);
        return ParseBrowseCards(html);
    }

    /// <summary>
    /// Stored source_url values from /sources are already embed URLs (e.g. MegaPlay).
    /// </summary>
    public override Task<string> ResolveRedirectAsync(string redirectUrl, CancellationToken cancellationToken = default)
    {
        return Task.FromResult(redirectUrl);
    }

    private List<BrowseItem> ParseBrowseCards(string html)
    {
        var items = new List<BrowseItem>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (Match card in BrowseCardPattern.Matches(html))
        {
            var inner = card.Groups["inner"].Value;
            var linkMatch = CardLinkPattern.Match(inner);
            if (!linkMatch.Success)
            {
                continue;
            }

            var rawHref = linkMatch.Groups["href"].Value.Trim();
            var slugMatch = WatchSlugPattern.Match(rawHref);
            if (!slugMatch.Success)
            {
                continue;
            }

            var slug = slugMatch.Groups["slug"].Value;
            var url = $"{BaseUrl}/watch/{slug}";
            if (!seen.Add(url))
            {
                continue;
            }

            var title = StripHtml(linkMatch.Groups["title"].Value);
            if (string.IsNullOrWhiteSpace(title))
            {
                continue;
            }

            var posterMatch = CardPosterPattern.Match(inner);
            var cover = posterMatch.Success ? ToAbsoluteUrl(posterMatch.Groups["src"].Value.Trim()) : string.Empty;

            var typeLabel = string.Empty;
            foreach (Match bMatch in BoldTagPattern.Matches(inner))
            {
                var val = DecodeHtml(bMatch.Groups["val"].Value.Trim());
                if (!int.TryParse(val, out _))
                {
                    typeLabel = val;
                }
            }

            items.Add(new BrowseItem
            {
                Title = title,
                Url = url,
                CoverImageUrl = cover,
                Genre = typeLabel,
                Source = SourceName,
            });
        }

        return items;
    }

    private static List<int> ParseEpisodeNumbers(string html, string slug)
    {
        var nums = new SortedSet<int>();
        foreach (Match m in EpisodeAnchorPattern.Matches(html))
        {
            var path = m.Groups["path"].Value;
            if (!path.StartsWith($"/watch/{slug}/ep-", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (int.TryParse(m.Groups["ep"].Value, out var ep) && ep > 0)
            {
                nums.Add(ep);
            }
        }

        return nums.ToList();
    }

    private static (string Slug, int Episode) ExtractSlugAndEpisode(string url)
    {
        var cleanUrl = url.Split('#', 2)[0];
        var match = WatchSlugPattern.Match(cleanUrl);
        if (!match.Success)
        {
            throw new InvalidOperationException($"Could not parse AnimeKai slug from URL: {url}");
        }

        var slug = match.Groups["slug"].Value;
        var ep = match.Groups["ep"].Success && int.TryParse(match.Groups["ep"].Value, out var parsed)
            ? parsed
            : 1;

        return (slug, ep);
    }

    private static string? MapProvider(Uri uri)
    {
        var host = uri.Host.ToLowerInvariant();
        if (host.Contains("megaplay", StringComparison.Ordinal))
        {
            return "MegaPlay";
        }

        if (host.Contains("voe", StringComparison.Ordinal))
        {
            return "VOE";
        }

        if (host.Contains("filemoon", StringComparison.Ordinal) || host.Contains("byse", StringComparison.Ordinal))
        {
            return "Filemoon";
        }

        if (host.Contains("vidmoly", StringComparison.Ordinal))
        {
            return "Vidmoly";
        }

        if (host.Contains("vidoza", StringComparison.Ordinal))
        {
            return "Vidoza";
        }

        return null;
    }
}
