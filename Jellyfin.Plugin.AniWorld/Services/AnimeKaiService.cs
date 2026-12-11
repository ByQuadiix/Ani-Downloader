using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.AniWorld.Extractors;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.AniWorld.Services;

/// <summary>
/// Service for the animekai.be website.
/// Anime are hosted at <c>/watch/{slug}</c> with episodes at <c>/watch/{slug}/ep-{n}</c>.
/// Each episode page embeds MegaPlay server links grouped by <c>sub</c> (Soft Sub) and
/// <c>dub</c> (English Dub). Language keys are mapped to <c>"1"</c> = English Dub and
/// <c>"2"</c> = English Sub.
/// </summary>
public class AnimeKaiService : StreamingSiteService
{
    private const string SiteBase = "https://animekai.be";

    private static readonly Regex UnusedPattern = new(@"\x00", RegexOptions.Compiled);

    private static readonly Regex CardPattern = new(
        @"<div\s+class=""aitem""[^>]*>(?<card>.*?)</div>\s*</div>\s*</div>",
        RegexOptions.Singleline | RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex CardPosterPattern = new(
        @"<a[^>]+class=""poster""[^>]*>.*?<img[^>]+src=""(?<src>[^""]+)""",
        RegexOptions.Singleline | RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex CardTitlePattern = new(
        @"<a\s+class=""title""\s+href=""(?<url>[^""]+/watch/[^""]+)""[^>]*>(?<title>.*?)</a>",
        RegexOptions.Singleline | RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex CardTypePattern = new(
        @"<span><b>(?<type>TV|MOVIE|OVA|ONA|SPECIAL|MUSIC)</b></span>",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex WatchTitlePattern = new(
        @"<h1\s+class=""title""[^>]*>(?<title>.*?)</h1>",
        RegexOptions.Singleline | RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex WatchPosterPattern = new(
        @"<div\s+class=""poster""[^>]*>\s*<div>\s*<img[^>]+src=""(?<src>[^""]+)""",
        RegexOptions.Singleline | RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex WatchSynopsisPattern = new(
        @"<div[^>]+id=""synopsis-text""[^>]*>(?<desc>.*?)</div>",
        RegexOptions.Singleline | RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex GenresSectionPattern = new(
        @"Genres:\s*<span>(?<genres>.*?)</span>",
        RegexOptions.Singleline | RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex GenreLinkPattern = new(
        @"<a[^>]+href=""[^""]*/genres/[^""]*""[^>]*>(?<genre>[^<]+)</a>",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex EpisodeLinkPattern = new(
        @"<a\s+href=""(?<url>(?:https?://[^""]+)?/watch/[^/""]+/ep-(?<num>\d+))""[^>]*>",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex EpisodeNoteTitlePattern = new(
        @"<span\s+id=""ep-note-title""[^>]*>(?<title>.*?)</span>",
        RegexOptions.Singleline | RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex LangGroupPattern = new(
        @"<div\s+class=""server-items\s+lang-group""[^>]*\bdata-id=""(?<lang>sub|h-sub|dub)""[^>]*>(?<inner>.*?)</div>",
        RegexOptions.Singleline | RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex ServerUrlPattern = new(
        @"<span\s+class=""server[^""]*""[^>]*\bdata-url=""(?<url>https?://[^""]+)""",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex StripEpisodeSuffixPattern = new(
        @"/ep-\d+(?:[/?#].*)?$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex GenericEpisodeTitlePattern = new(
        @"^Episode\s+\d+$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private readonly MegaPlayExtractor? _megaPlayExtractor;

    /// <summary>
    /// Initializes a new instance of the <see cref="AnimeKaiService"/> class.
    /// </summary>
    public AnimeKaiService(
        IHttpClientFactory httpClientFactory,
        ILogger<AnimeKaiService> logger,
        MegaPlayExtractor? megaPlayExtractor = null)
        : base(httpClientFactory.CreateClient("AnimeKai"), logger)
    {
        _megaPlayExtractor = megaPlayExtractor;
    }

    /// <inheritdoc />
    public override string SourceName => "animekai";

    /// <inheritdoc />
    protected override string BaseUrl => SiteBase;

    /// <inheritdoc />
    protected override string SearchUrl => $"{SiteBase}/browse";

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
    /// Searches animekai.be via <c>/browse?keyword={keyword}</c>.
    /// </summary>
    public override async Task<List<SearchResult>> SearchAsync(string keyword, CancellationToken cancellationToken = default)
    {
        Logger.LogDebug("animekai search: {Keyword}", keyword);

        var url = $"{SiteBase}/browse?keyword={Uri.EscapeDataString(keyword)}";
        var html = await FetchPageAsync(url, cancellationToken).ConfigureAwait(false);
        var items = ParseCards(html);

        return items
            .Take(30)
            .Select(item => new SearchResult
            {
                Title = item.Title,
                Url = item.Url,
                Description = item.Genre,
                Source = SourceName,
            })
            .ToList();
    }

    /// <summary>
    /// Gets series/movie metadata for an animekai.be watch page.
    /// Movies with a single episode expose Season 0; TV/OVA/ONA series expose Season 1.
    /// </summary>
    public override async Task<SeriesInfo> GetSeriesInfoAsync(string seriesUrl, CancellationToken cancellationToken = default)
    {
        var normalizedUrl = NormalizeSeriesUrl(seriesUrl);
        var html = await FetchPageAsync(normalizedUrl, cancellationToken).ConfigureAwait(false);

        var title = MatchedText(WatchTitlePattern.Match(html), "title") ?? "Unknown";
        var posterMatch = WatchPosterPattern.Match(html);
        var coverUrl = posterMatch.Success ? ToAbsoluteUrl(posterMatch.Groups["src"].Value.Trim()) : string.Empty;
        var description = MatchedText(WatchSynopsisPattern.Match(html), "desc") ?? string.Empty;

        var genres = new List<string>();
        var genresSection = GenresSectionPattern.Match(html);
        if (genresSection.Success)
        {
            foreach (Match gm in GenreLinkPattern.Matches(genresSection.Groups["genres"].Value))
            {
                var genre = DecodeHtml(gm.Groups["genre"].Value.Trim());
                if (!string.IsNullOrEmpty(genre))
                {
                    genres.Add(genre);
                }
            }
        }

        var isMovie = IsSingleEpisodeMovie(html);

        return new SeriesInfo
        {
            Title = title,
            Url = normalizedUrl,
            CoverImageUrl = coverUrl,
            Description = description,
            Genres = genres,
            Seasons = new List<SeasonRef>
            {
                new()
                {
                    Url = normalizedUrl,
                    Number = isMovie ? 0 : 1,
                },
            },
        };
    }

    /// <summary>
    /// Gets all episodes for an animekai.be series or movie.
    /// </summary>
    public override async Task<List<EpisodeRef>> GetEpisodesAsync(string seasonUrl, CancellationToken cancellationToken = default)
    {
        var normalizedUrl = NormalizeSeriesUrl(seasonUrl);
        var html = await FetchPageAsync(normalizedUrl, cancellationToken).ConfigureAwait(false);

        if (IsSingleEpisodeMovie(html))
        {
            return new List<EpisodeRef>
            {
                new()
                {
                    Url = normalizedUrl,
                    Number = 1,
                    IsMovie = true,
                },
            };
        }

        var episodesByNum = new Dictionary<int, EpisodeRef>();
        foreach (Match match in EpisodeLinkPattern.Matches(html))
        {
            if (!int.TryParse(match.Groups["num"].Value, out var num) || num <= 0)
            {
                continue;
            }

            if (!episodesByNum.ContainsKey(num))
            {
                episodesByNum[num] = new EpisodeRef
                {
                    Url = ToAbsoluteUrl(match.Groups["url"].Value.Trim()),
                    Number = num,
                    IsMovie = false,
                };
            }
        }

        if (episodesByNum.Count == 0)
        {
            // Fallback when an entry has no episode list markup (treat as single episode/movie)
            return new List<EpisodeRef>
            {
                new()
                {
                    Url = normalizedUrl,
                    Number = 1,
                    IsMovie = true,
                },
            };
        }

        return episodesByNum.Values.OrderBy(e => e.Number).ToList();
    }

    /// <summary>
    /// Gets available providers grouped by language for an animekai.be episode.
    /// Language keys: <c>"1"</c> = English Dub, <c>"2"</c> = English Sub.
    /// </summary>
    public override async Task<EpisodeDetails> GetEpisodeDetailsAsync(string episodeUrl, CancellationToken cancellationToken = default)
    {
        var html = await FetchPageAsync(episodeUrl, cancellationToken).ConfigureAwait(false);

        string? titleEn = null;
        var titleMatch = EpisodeNoteTitlePattern.Match(html);
        if (titleMatch.Success)
        {
            var rawTitle = StripHtml(titleMatch.Groups["title"].Value);
            // Format is typically "Episode 1 — Episode Title"
            var dashIndex = rawTitle.IndexOf('\u2014');
            if (dashIndex >= 0 && dashIndex + 1 < rawTitle.Length)
            {
                rawTitle = rawTitle[(dashIndex + 1)..].Trim();
            }

            if (!string.IsNullOrWhiteSpace(rawTitle) && !GenericEpisodeTitlePattern.IsMatch(rawTitle))
            {
                titleEn = rawTitle;
            }
        }

        var providersByLanguage = new Dictionary<string, Dictionary<string, string>>();

        // Process "sub" and "dub" before "h-sub" so softsub wins over hardsub under key "2"
        var orderedGroups = LangGroupPattern.Matches(html)
            .OrderBy(m => string.Equals(m.Groups["lang"].Value, "h-sub", StringComparison.OrdinalIgnoreCase) ? 1 : 0);

        foreach (Match group in orderedGroups)
        {
            var langAttr = group.Groups["lang"].Value.ToLowerInvariant();
            var langKey = langAttr == "dub" ? "1" : "2";
            var inner = group.Groups["inner"].Value;

            foreach (Match server in ServerUrlPattern.Matches(inner))
            {
                var embedUrl = DecodeHtml(server.Groups["url"].Value.Trim());
                var providerName = MapProviderName(embedUrl);
                if (providerName == null)
                {
                    continue;
                }

                if (!providersByLanguage.TryGetValue(langKey, out var langProviders))
                {
                    langProviders = new Dictionary<string, string>();
                    providersByLanguage[langKey] = langProviders;
                }

                langProviders.TryAdd(providerName, embedUrl);
            }
        }

        // Some episodes omit a separate "dub" server tab in HTML even though the Soft Sub
        // HLS master playlist already embeds an English audio track (#EXT-X-MEDIA LANGUAGE="en").
        if (!providersByLanguage.ContainsKey("1")
            && _megaPlayExtractor != null
            && providersByLanguage.TryGetValue("2", out var subProviders)
            && subProviders.TryGetValue("MegaPlay", out var megaPlaySubUrl))
        {
            var probe = await _megaPlayExtractor.ExtractWithSubtitlesAsync(megaPlaySubUrl, cancellationToken)
                .ConfigureAwait(false);
            if (probe?.HasEnglishAudio == true)
            {
                providersByLanguage["1"] = new Dictionary<string, string>
                {
                    ["MegaPlay"] = $"{megaPlaySubUrl}#audio=eng",
                };
            }
        }

        return new EpisodeDetails
        {
            Url = episodeUrl,
            TitleEn = titleEn,
            ProvidersByLanguage = providersByLanguage,
        };
    }

    /// <summary>
    /// animekai.be embeds direct hoster URLs (<c>megaplay.buzz</c>), so no redirect resolution is needed.
    /// </summary>
    public override Task<string> ResolveRedirectAsync(string redirectUrl, CancellationToken cancellationToken = default)
    {
        return Task.FromResult(redirectUrl);
    }

    /// <summary>
    /// Gets the most viewed anime from animekai.be.
    /// </summary>
    public override async Task<List<BrowseItem>> GetPopularAsync(CancellationToken cancellationToken = default)
    {
        var html = await FetchPageAsync($"{SiteBase}{PopularPath}", cancellationToken).ConfigureAwait(false);
        return ParseCards(html);
    }

    /// <summary>
    /// Gets recently updated anime from animekai.be.
    /// </summary>
    public override async Task<List<BrowseItem>> GetNewReleasesAsync(CancellationToken cancellationToken = default)
    {
        var html = await FetchPageAsync($"{SiteBase}/updates", cancellationToken).ConfigureAwait(false);
        return ParseCards(html);
    }

    private List<BrowseItem> ParseCards(string html)
    {
        var items = new List<BrowseItem>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (Match match in CardTitlePattern.Matches(html))
        {
            var url = NormalizeSeriesUrl(ToAbsoluteUrl(match.Groups["url"].Value.Trim()));
            if (!seen.Add(url))
            {
                continue;
            }

            var title = StripHtml(match.Groups["title"].Value);
            if (string.IsNullOrWhiteSpace(title))
            {
                continue;
            }

            // Look backwards from the title anchor to find the poster img within the same .aitem card
            var lookbackStart = Math.Max(0, match.Index - 600);
            var preceding = html[lookbackStart..match.Index];
            var posterUrl = string.Empty;
            var posterMatches = CardPosterPattern.Matches(preceding);
            if (posterMatches.Count > 0)
            {
                posterUrl = ToAbsoluteUrl(posterMatches[^1].Groups["src"].Value.Trim());
            }

            // Look ahead slightly for the type badge (TV / MOVIE / OVA / ONA)
            var lookaheadLen = Math.Min(400, html.Length - (match.Index + match.Length));
            var following = lookaheadLen > 0 ? html.Substring(match.Index + match.Length, lookaheadLen) : string.Empty;
            var typeMatch = CardTypePattern.Match(following);
            var typeLabel = typeMatch.Success ? typeMatch.Groups["type"].Value.ToUpperInvariant() : string.Empty;

            items.Add(new BrowseItem
            {
                Title = title,
                Url = url,
                CoverImageUrl = posterUrl,
                Genre = typeLabel,
                Source = SourceName,
            });
        }

        return items;
    }

    private static bool IsSingleEpisodeMovie(string html)
    {
        var isMovieType = Regex.IsMatch(html, @"<span><b>MOVIE</b></span>", RegexOptions.IgnoreCase);
        if (!isMovieType)
        {
            return false;
        }

        var epCount = EpisodeLinkPattern.Matches(html)
            .Select(m => m.Groups["num"].Value)
            .Distinct()
            .Count();
        return epCount <= 1;
    }

    private static string NormalizeSeriesUrl(string url)
    {
        if (string.IsNullOrWhiteSpace(url))
        {
            return url;
        }

        var clean = url.Split('?', '#')[0].TrimEnd('/');
        return StripEpisodeSuffixPattern.Replace(clean, string.Empty);
    }

    private static string? MapProviderName(string embedUrl)
    {
        if (!Uri.TryCreate(embedUrl, UriKind.Absolute, out var uri))
        {
            return null;
        }

        var host = uri.Host.ToLowerInvariant();
        if (host.EndsWith("megaplay.buzz", StringComparison.OrdinalIgnoreCase))
        {
            return "MegaPlay";
        }

        if (host.Contains("voe", StringComparison.OrdinalIgnoreCase))
        {
            return "VOE";
        }

        if (host.Contains("vidmoly", StringComparison.OrdinalIgnoreCase))
        {
            return "Vidmoly";
        }

        if (host.Contains("vidoza", StringComparison.OrdinalIgnoreCase))
        {
            return "Vidoza";
        }

        if (host.Contains("filemoon", StringComparison.OrdinalIgnoreCase))
        {
            return "Filemoon";
        }

        return null;
    }
}
