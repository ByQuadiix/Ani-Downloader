using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using Jellyfin.Plugin.AniWorld.Extractors;
using Jellyfin.Plugin.AniWorld.Helpers;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.MediaEncoding;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.AniWorld.Services;

/// <summary>
/// Manages downloads from streaming sites using ffmpeg.
/// Supports retry with exponential backoff, provider fallback,
/// automatic Jellyfin library scanning after completion,
/// and persistent download history via SQLite.
/// </summary>
public class DownloadService
{
    private const int DefaultMaxRetries = 3;
    private const int BaseRetryDelayMs = 3000;
    private const int MegaPlaySegmentDelayMs = 220;
    private const int MegaPlaySegmentMaxRetries = 3;

    private readonly AniWorldService _aniWorldService;
    private readonly StoService _stoService;
    private readonly FilmoService _filmoService;
    private readonly FilmPalastService _filmPalastService;
    private readonly MegaKinoService _megaKinoService;
    private readonly MoflixService _moflixService;
    private readonly AnimeKaiService _animeKaiService;
    private readonly NineAnimeService _nineAnimeService;
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly DownloadHistoryService _historyService;
    private readonly IEnumerable<IStreamExtractor> _extractors;
    private readonly IMediaEncoder _mediaEncoder;
    private readonly ILibraryMonitor _libraryMonitor;
    private readonly ILogger<DownloadService> _logger;
    private readonly ConcurrentDictionary<string, DownloadTask> _activeTasks = new();
    private readonly Channel<DownloadTask> _downloadQueue = Channel.CreateUnbounded<DownloadTask>(
        new UnboundedChannelOptions { SingleReader = false });
    private readonly Channel<DownloadTask> _priorityQueue = Channel.CreateUnbounded<DownloadTask>(
        new UnboundedChannelOptions { SingleReader = false });
    private readonly CaptchaGateTracker _captchaGates = new();
    private readonly CaptchaGateTracker _rateLimitGates = new(
        recheckInterval: TimeSpan.FromMinutes(5),
        pollInterval: TimeSpan.FromSeconds(15),
        maxWait: TimeSpan.FromMinutes(60));
    private readonly object _queueLock = new();
    private readonly object _ffmpegCapsLock = new();
    private readonly SemaphoreSlim _megaPlayPacingLock = new(1, 1);
    private long _nextMegaPlayRequestTicks;
    private string? _cachedFfmpegPath;
    private FfmpegHlsCapabilities? _cachedFfmpegHlsCaps;
    private long _sequenceCounter;
    private long _prioritySequenceCounter = long.MinValue;

    private sealed record FfmpegHlsCapabilities(
        bool SupportsAllowedExtensions,
        bool SupportsAllowedSegmentExtensions,
        bool SupportsExtensionPicky);

    /// <summary>
    /// Initializes a new instance of the <see cref="DownloadService"/> class.
    /// </summary>
    public DownloadService(
        AniWorldService aniWorldService,
        StoService stoService,
        FilmoService filmoService,
        FilmPalastService filmPalastService,
        MegaKinoService megaKinoService,
        MoflixService moflixService,
        AnimeKaiService animeKaiService,
        NineAnimeService nineAnimeService,
        IHttpClientFactory httpClientFactory,
        DownloadHistoryService historyService,
        IEnumerable<IStreamExtractor> extractors,
        IMediaEncoder mediaEncoder,
        ILibraryMonitor libraryMonitor,
        ILogger<DownloadService> logger)
    {
        _aniWorldService = aniWorldService;
        _stoService = stoService;
        _filmoService = filmoService;
        _filmPalastService = filmPalastService;
        _megaKinoService = megaKinoService;
        _moflixService = moflixService;
        _animeKaiService = animeKaiService;
        _nineAnimeService = nineAnimeService;
        _httpClientFactory = httpClientFactory;
        _historyService = historyService;
        _extractors = extractors;
        _mediaEncoder = mediaEncoder;
        _libraryMonitor = libraryMonitor;
        _logger = logger;

        // Mark any downloads that were in-progress when Jellyfin last shut down
        _historyService.MarkInterruptedDownloads();

        // Start FIFO worker tasks for concurrent downloads
        var maxDownloads = Plugin.Instance?.Configuration.MaxConcurrentDownloads ?? 2;
        for (int i = 0; i < maxDownloads; i++)
        {
            _ = Task.Run(() => ProcessDownloadQueueAsync());
        }
    }

    /// <summary>
    /// Worker loop that processes downloads from the priority and normal queues.
    /// Priority queue items are always picked up before normal queue items.
    /// </summary>
    private async Task ProcessDownloadQueueAsync()
    {
        while (true)
        {
            DownloadTask? task = null;

            // Always check priority queue first
            if (_priorityQueue.Reader.TryRead(out task) || _downloadQueue.Reader.TryRead(out task))
            {
                // Got a task
            }
            else
            {
                // Wait for either channel to have data
                var priorityWait = _priorityQueue.Reader.WaitToReadAsync().AsTask();
                var normalWait = _downloadQueue.Reader.WaitToReadAsync().AsTask();

                await Task.WhenAny(priorityWait, normalWait).ConfigureAwait(false);

                // Try priority first again
                if (!_priorityQueue.Reader.TryRead(out task) && !_downloadQueue.Reader.TryRead(out task))
                {
                    continue;
                }
            }

            try
            {
                await ExecuteDownloadWithRetryAsync(task, task.CancellationSource?.Token ?? CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Unhandled error processing download {TaskId}", task.Id);
            }
        }
    }

    /// <summary>
    /// Gets the correct streaming service for a source.
    /// </summary>
    private StreamingSiteService GetService(string source)
    {
        if (string.Equals(source, "sto", StringComparison.OrdinalIgnoreCase))
        {
            return _stoService;
        }

        if (string.Equals(source, "filmo", StringComparison.OrdinalIgnoreCase))
        {
            return _filmoService;
        }

        if (string.Equals(source, "filmpalast", StringComparison.OrdinalIgnoreCase))
        {
            return _filmPalastService;
        }

        if (string.Equals(source, "megakino", StringComparison.OrdinalIgnoreCase))
        {
            return _megaKinoService;
        }

        if (string.Equals(source, "moflix", StringComparison.OrdinalIgnoreCase))
        {
            return _moflixService;
        }

        if (string.Equals(source, "animekai", StringComparison.OrdinalIgnoreCase))
        {
            return _animeKaiService;
        }

        if (string.Equals(source, "nineanime", StringComparison.OrdinalIgnoreCase))
        {
            return _nineAnimeService;
        }

        return _aniWorldService;
    }

    /// <summary>
    /// Gets all active download tasks (in-memory, currently running).
    /// </summary>
    public List<DownloadTask> GetActiveDownloads()
    {
        return _activeTasks.Values.OrderBy(t => t.SequenceNumber).ToList();
    }

    /// <summary>
    /// Gets a specific download task by ID.
    /// </summary>
    public DownloadTask? GetDownload(string taskId)
    {
        _activeTasks.TryGetValue(taskId, out var task);
        return task;
    }

    /// <summary>
    /// Checks whether an episode has already been successfully downloaded.
    /// Matches by sanitized series title + season + episode + language.
    /// </summary>
    public bool IsAlreadyDownloaded(string seriesTitle, int season, int episode, string language)
    {
        return _historyService.IsAlreadyDownloaded(seriesTitle, season, episode, language);
    }

    /// <summary>
    /// Starts a download for an episode.
    /// </summary>
    public async Task<string?> StartDownloadAsync(
        string episodeUrl,
        string languageKey,
        string provider,
        string outputPath,
        string seriesTitle,
        string source = "aniworld",
        CancellationToken cancellationToken = default,
        string? username = null,
        bool priority = false)
    {
        DownloadTask task;

        // Lock the check-and-insert to prevent duplicate queuing from concurrent requests
        lock (_queueLock)
        {
            var existing = _activeTasks.Values.FirstOrDefault(t =>
                t.EpisodeUrl == episodeUrl &&
                t.Status is DownloadStatus.Queued or DownloadStatus.Resolving or DownloadStatus.Extracting
                    or DownloadStatus.Downloading or DownloadStatus.Retrying);
            if (existing != null)
            {
                return null;
            }

            var taskId = Guid.NewGuid().ToString("N")[..12];
            var (season, episode) = PathHelper.ParseSeasonEpisode(episodeUrl);

            // Failed and cancelled downloads delete the file at OutputPath, so a movie's
            // path must be checked before it is queued, not just before it is written.
            if (PathHelper.IsMovieSiteUrl(episodeUrl))
            {
                outputPath = ResolveMovieSitePath(outputPath, seriesTitle, season, episode, source);
            }

            task = new DownloadTask
            {
                Id = taskId,
                EpisodeUrl = episodeUrl,
                Provider = provider,
                Language = languageKey,
                OutputPath = outputPath,
                SeriesTitle = seriesTitle,
                Season = season,
                Episode = episode,
                Source = source,
                Status = DownloadStatus.Queued,
                StartedAt = DateTime.UtcNow,
                SequenceNumber = priority
                    ? Interlocked.Increment(ref _prioritySequenceCounter)
                    : Interlocked.Increment(ref _sequenceCounter),
                MaxRetries = Plugin.Instance?.Configuration.MaxRetries ?? DefaultMaxRetries,
                Username = username,
            };

            task.CancellationSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            _activeTasks[taskId] = task;
        }

        // Persist initial state to SQLite
        _historyService.SaveDownload(task, task.SeriesTitle, task.Season, task.Episode);

        // Enqueue: priority downloads go to the front of the line
        if (priority)
        {
            await _priorityQueue.Writer.WriteAsync(task, cancellationToken).ConfigureAwait(false);
        }
        else
        {
            await _downloadQueue.Writer.WriteAsync(task, cancellationToken).ConfigureAwait(false);
        }

        return task.Id;
    }

    /// <summary>
    /// Returns a path for a movie-site download that doesn't belong to another title.
    /// Keeps the plain "Title/Title.mkv" path unless, for example, an aniworld film with
    /// the same title is already there; then it uses "Title - source".
    /// </summary>
    private string ResolveMovieSitePath(string outputPath, string seriesTitle, int season, int episode, string source)
    {
        // Bounded because the ownership check stays true if the database can't be read.
        var candidate = outputPath;
        for (var attempt = 1;
             attempt <= 10 && _historyService.IsOutputPathOwnedByOther(candidate, seriesTitle, season, episode);
             attempt++)
        {
            candidate = PathHelper.AppendToMovieName(outputPath, attempt == 1 ? source : $"{source} {attempt}");
        }

        if (candidate != outputPath)
        {
            _logger.LogInformation("{Path} belongs to another title, using {NewPath}", outputPath, candidate);
        }

        return candidate;
    }

    /// <summary>
    /// Renames an aniworld/s.to film's placeholder path to its real title, without taking
    /// a path that belongs to another title. If both the title and "Series - Title" are
    /// taken, the placeholder stays, because it is unique to this series and film.
    /// </summary>
    private void ApplyFilmTitleToOutputPath(DownloadTask task)
    {
        // The lock and the immediate save stop two workers claiming the same path.
        lock (_queueLock)
        {
            var target = PathHelper.ApplyFilmTitle(task.OutputPath, task.SeriesTitle, task.EpisodeTitle, task.EpisodeUrl);
            if (target == task.OutputPath)
            {
                return;
            }

            if (_historyService.IsOutputPathOwnedByOther(target, task.SeriesTitle, task.Season, task.Episode))
            {
                target = PathHelper.ApplyFilmTitle(task.OutputPath, task.SeriesTitle, task.EpisodeTitle, task.EpisodeUrl, prefixSeries: true);
                if (_historyService.IsOutputPathOwnedByOther(target, task.SeriesTitle, task.Season, task.Episode))
                {
                    _logger.LogWarning("All title paths are taken for {Url}, keeping {Path}", task.EpisodeUrl, task.OutputPath);
                    return;
                }
            }

            task.OutputPath = target;
            _historyService.UpdateDownload(task);
            _logger.LogDebug("Updated output path with film title: {Path}", target);
        }
    }

    /// <summary>
    /// Cancels a download and cleans up any partial file on disk.
    /// </summary>
    public bool CancelDownload(string taskId)
    {
        if (_activeTasks.TryGetValue(taskId, out var task))
        {
            task.CancellationSource?.Cancel();
            task.Status = DownloadStatus.Cancelled;
            _historyService.UpdateDownload(task);

            CleanupFileOnCancel(task.OutputPath, task.Source, task.Language, task.EpisodeUrl);

            return true;
        }

        return false;
    }

    /// <summary>
    /// Clears all completed, failed, and cancelled downloads from the active list.
    /// </summary>
    public int ClearCompleted()
    {
        var toRemove = _activeTasks.Values
            .Where(t => t.Status is DownloadStatus.Completed or DownloadStatus.Failed or DownloadStatus.Cancelled)
            .Select(t => t.Id)
            .ToList();

        foreach (var id in toRemove)
        {
            _activeTasks.TryRemove(id, out _);
        }

        return toRemove.Count;
    }

    /// <summary>
    /// Retries a failed download.
    /// </summary>
    public bool RetryDownload(string taskId)
    {
        if (_activeTasks.TryGetValue(taskId, out var task) &&
            task.Status is DownloadStatus.Failed)
        {
            // Check if another task for the same episode is already active
            var duplicate = _activeTasks.Values.FirstOrDefault(t =>
                t.Id != taskId &&
                t.EpisodeUrl == task.EpisodeUrl &&
                t.Status is DownloadStatus.Queued or DownloadStatus.Resolving or DownloadStatus.Extracting
                    or DownloadStatus.Downloading or DownloadStatus.Retrying);
            if (duplicate != null)
            {
                return false;
            }

            task.Status = DownloadStatus.Queued;
            task.Error = null;
            task.RetryCount = 0;
            task.Progress = 0;
            task.SequenceNumber = Interlocked.Increment(ref _sequenceCounter);
            task.CancellationSource?.Dispose();
            task.CancellationSource = new CancellationTokenSource();

            // Manual retry gives this download a fresh chance instead of hitting an existing gate immediately
            _rateLimitGates.Clear(task.Provider);
            _captchaGates.Clear(task.Source);

            _historyService.UpdateDownload(task);

            _downloadQueue.Writer.TryWrite(task);
            return true;
        }

        return false;
    }

    /// <summary>
    /// Wraps the download execution with retry logic, exponential backoff, and provider fallback.
    /// </summary>
    private async Task ExecuteDownloadWithRetryAsync(DownloadTask task, CancellationToken externalToken)
    {
        // Use the existing CancellationSource if set, otherwise create one
        task.CancellationSource ??= CancellationTokenSource.CreateLinkedTokenSource(externalToken);
        var token = task.CancellationSource.Token;

        var originalProvider = task.Provider;
        task.FailedProviders.Clear();

        // Try primary provider first, then fallback if configured
        var (primaryOk, skipFallback) = await TryDownloadWithRetriesAsync(task, token).ConfigureAwait(false);
        if (!primaryOk)
        {
            task.FailedProviders.Add(task.Provider);

            var config = Plugin.Instance?.Configuration;
            var fallbackProvider = config?.GetFallbackProvider(task.Source) ?? string.Empty;

            if (!skipFallback &&
                !string.IsNullOrEmpty(fallbackProvider) &&
                !fallbackProvider.Equals("None", StringComparison.OrdinalIgnoreCase) &&
                !fallbackProvider.Equals(originalProvider, StringComparison.OrdinalIgnoreCase) &&
                !task.FailedProviders.Contains(fallbackProvider) &&
                task.Status == DownloadStatus.Failed)
            {
                _logger.LogInformation(
                    "Primary provider {Primary} failed for {Url}. Trying fallback provider {Fallback}",
                    originalProvider, task.EpisodeUrl, fallbackProvider);

                task.Provider = fallbackProvider;
                task.Status = DownloadStatus.Queued;
                task.RetryCount = 0;
                task.Progress = 0;
                task.Error = $"Falling back to {fallbackProvider}...";
                _historyService.UpdateDownload(task);

                CleanupFileOnCancel(task.OutputPath, task.Source, task.Language, task.EpisodeUrl);

                var (fallbackOk, _) = await TryDownloadWithRetriesAsync(task, token).ConfigureAwait(false);
                if (fallbackOk)
                {
                    return;
                }

                task.Error = $"Failed with {originalProvider} and fallback {fallbackProvider}: {task.Error}";
                _historyService.UpdateDownload(task);
            }

            if (task.Status == DownloadStatus.Failed)
            {
                CleanupPartialFile(task.OutputPath, task.Source, task.Language, task.EpisodeUrl);
            }
        }
    }

    /// <summary>
    /// Attempts to download with the current task.Provider, retrying up to MaxRetries times.
    /// Returns <c>Succeeded = true</c> if download completed (or was cancelled), and
    /// <c>SkipFallback = true</c> when retrying another provider cannot succeed (e.g. the page lists no supported providers).
    /// </summary>
    private async Task<(bool Succeeded, bool SkipFallback)> TryDownloadWithRetriesAsync(DownloadTask task, CancellationToken token)
    {
        var maxRetries = task.MaxRetries;
        var skipRetryDelay = false;

        for (int attempt = 0; attempt <= maxRetries; attempt++)
        {
            if (token.IsCancellationRequested)
            {
                task.Status = DownloadStatus.Cancelled;
                _historyService.UpdateDownload(task);
                CleanupFileOnCancel(task.OutputPath, task.Source, task.Language, task.EpisodeUrl);
                return (true, true);
            }

            if (attempt > 0 && !skipRetryDelay)
            {
                task.RetryCount = attempt;
                var delayMs = BaseRetryDelayMs * (int)Math.Pow(2, attempt - 1);
                task.Status = DownloadStatus.Retrying;
                task.Error = $"Retry {attempt}/{maxRetries} ({task.Provider}) in {delayMs / 1000}s...";
                _historyService.UpdateDownload(task);
                _logger.LogInformation("Retry {Attempt}/{MaxRetries} for {Url} with {Provider} in {Delay}ms",
                    attempt, maxRetries, task.EpisodeUrl, task.Provider, delayMs);

                try
                {
                    await Task.Delay(delayMs, token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    task.Status = DownloadStatus.Cancelled;
                    _historyService.UpdateDownload(task);
                    CleanupFileOnCancel(task.OutputPath, task.Source, task.Language, task.EpisodeUrl);
                    return (true, true);
                }

                task.Error = null;
                task.Progress = 0;
            }

            skipRetryDelay = false;

            try
            {
                await ExecuteDownloadAsync(task, token).ConfigureAwait(false);

                if (task.Status == DownloadStatus.Completed)
                {
                    _historyService.UpdateDownload(task);
                    TriggerLibraryScan(task.OutputPath);
                    return (true, false);
                }

                if (task.Status == DownloadStatus.Cancelled)
                {
                    _historyService.UpdateDownload(task);
                    CleanupFileOnCancel(task.OutputPath, task.Source, task.Language, task.EpisodeUrl);
                    return (true, true);
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                // User-initiated cancellation — stop immediately
                task.Status = DownloadStatus.Cancelled;
                _historyService.UpdateDownload(task);
                CleanupFileOnCancel(task.OutputPath, task.Source, task.Language, task.EpisodeUrl);
                return (true, true);
            }
            catch (OperationCanceledException ex)
            {
                // HttpClient timeout — treat as a retryable failure
                _logger.LogWarning("Download attempt {Attempt}/{MaxRetries} timed out for {Url} with {Provider}",
                    attempt + 1, maxRetries + 1, task.EpisodeUrl, task.Provider);
                task.Error = "Request timed out";

                if (attempt >= maxRetries)
                {
                    task.Status = DownloadStatus.Failed;
                    task.Error = $"Failed after {maxRetries + 1} attempts with {task.Provider}: Request timed out";
                    _historyService.UpdateDownload(task);
                    _logger.LogError(ex, "Download failed for {Url} after {Attempts} attempts with {Provider} (timeout)",
                        task.EpisodeUrl, maxRetries + 1, task.Provider);
                    return (false, false);
                }

                continue;
            }
            catch (ProviderUnavailableException ex)
            {
                // Requested language/provider is not listed on the episode page; retrying won't create it.
                task.Status = DownloadStatus.Failed;
                task.Error = ex.Message;
                _historyService.UpdateDownload(task);
                _logger.LogWarning("Download of {Url} with {Provider} stopped: {Reason}",
                    task.EpisodeUrl, task.Provider, ex.Message);
                return (false, ex.SkipFallback);
            }
            catch (RateLimitException ex)
            {
                // CDN returned HTTP 429 (either immediately or mid-stream). Delete any partial
                // file and pause on the shared gate instead of burning the fast retry attempts.
                CleanupPartialFile(task.OutputPath, task.Source, task.Language, task.EpisodeUrl);
                _rateLimitGates.Record(task.Provider, ex.Message);
                _logger.LogWarning(
                    "{Provider} rate limit hit for {Url}; pausing downloads from it and re-checking every {Minutes} minutes (up to 60 minutes): {Reason}",
                    task.Provider,
                    task.EpisodeUrl,
                    _rateLimitGates.RecheckInterval.TotalMinutes,
                    ex.Message);
                skipRetryDelay = true;
                attempt--;
                continue;
            }
            catch (CaptchaGateException ex)
            {
                // The download already waited for the gate to lift; retrying would only wait again.
                CleanupPartialFile(task.OutputPath, task.Source, task.Language, task.EpisodeUrl);
                task.Status = DownloadStatus.Failed;
                task.Error = ex.Message;
                _historyService.UpdateDownload(task);
                _logger.LogWarning("Download of {Url} with {Provider} stopped: {Reason}",
                    task.EpisodeUrl, task.Provider, ex.Message);
                return (false, true);
            }
            catch (Exception ex)
            {
                CleanupPartialFile(task.OutputPath, task.Source, task.Language, task.EpisodeUrl);
                _logger.LogWarning(ex, "Download attempt {Attempt}/{MaxRetries} failed for {Url} with {Provider}",
                    attempt + 1, maxRetries + 1, task.EpisodeUrl, task.Provider);
                task.Error = ex.Message;

                if (attempt >= maxRetries)
                {
                    task.Status = DownloadStatus.Failed;
                    task.Error = $"Failed after {maxRetries + 1} attempts with {task.Provider}: {ex.Message}";
                    _historyService.UpdateDownload(task);
                    _logger.LogError(ex, "Download failed for {Url} after {Attempts} attempts with {Provider}",
                        task.EpisodeUrl, maxRetries + 1, task.Provider);
                    return (false, false);
                }
            }
        }

        return (false, false);
    }

    private async Task ExecuteDownloadAsync(DownloadTask task, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();

        // Route to the correct service based on source
        var service = GetService(task.Source);

        // 1.-3. Episode page, provider and language, hoster embed URL
        var embedUrl = await ResolveEmbedUrlAsync(task, service, token).ConfigureAwait(false);

        // Wait if this provider's CDN recently returned HTTP 429 before extracting fresh stream URLs
        if (await _rateLimitGates.WaitAsync(task.Provider, message => ShowRateLimitWait(task, message), token).ConfigureAwait(false))
        {
            task.Error = null;
        }

        // 4. Extract direct stream URL
        var extractor = _extractors.FirstOrDefault(e =>
            e.ProviderName.Equals(task.Provider, StringComparison.OrdinalIgnoreCase));

        if (extractor == null)
        {
            throw new InvalidOperationException($"No extractor available for provider: {task.Provider}");
        }

        token.ThrowIfCancellationRequested();

        task.Status = DownloadStatus.Extracting;
        _historyService.UpdateDownload(task);
        string? streamUrl;
        string? audioUrl = null;
        string? audioLanguage = null;
        List<MegaPlaySubtitleTrack>? sidecarSubtitles = null;
        var subtitleReferer = MegaPlayExtractor.RequiredReferer;
        if (extractor is MegaPlayExtractor megaPlayExtractor)
        {
            var mpResult = await megaPlayExtractor.ExtractWithSubtitlesAsync(embedUrl, token).ConfigureAwait(false);
            streamUrl = mpResult?.StreamUrl;
            audioUrl = mpResult?.AudioUrl;
            audioLanguage = mpResult?.AudioLanguage;
            sidecarSubtitles = mpResult?.Subtitles;
        }
        else if (extractor is NineAnimeZExtractor nineAnimeZExtractor)
        {
            var naResult = await nineAnimeZExtractor.ExtractWithSubtitlesAsync(embedUrl, token).ConfigureAwait(false);
            streamUrl = naResult?.StreamUrl;
            sidecarSubtitles = naResult?.Subtitles;
            subtitleReferer = NineAnimeZExtractor.RequiredReferer;
        }
        else
        {
            streamUrl = await extractor.GetDirectLinkAsync(embedUrl, token).ConfigureAwait(false);
        }

        if (string.IsNullOrEmpty(streamUrl))
        {
            throw new InvalidOperationException("Failed to extract stream URL from provider");
        }

        // Validate the extracted stream URL is a real HTTP(S) URL
        if (!Uri.TryCreate(streamUrl, UriKind.Absolute, out var streamUri) ||
            (streamUri.Scheme != Uri.UriSchemeHttp && streamUri.Scheme != Uri.UriSchemeHttps))
        {
            throw new InvalidOperationException("Extracted stream URL is not a valid HTTP(S) URL");
        }

        if (!string.IsNullOrEmpty(audioUrl) &&
            (!Uri.TryCreate(audioUrl, UriKind.Absolute, out var audioUri) ||
             (audioUri.Scheme != Uri.UriSchemeHttp && audioUri.Scheme != Uri.UriSchemeHttps)))
        {
            throw new InvalidOperationException("Extracted audio stream URL is not a valid HTTP(S) URL");
        }

        _logger.LogInformation("Stream URL: {StreamUrl}", streamUrl);

        token.ThrowIfCancellationRequested();

        // 5. Download with ffmpeg
        task.Status = DownloadStatus.Downloading;
        task.StreamUrl = streamUrl;
        _historyService.UpdateDownload(task);

        var dir = Path.GetDirectoryName(task.OutputPath);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }

        await DownloadWithFfmpegAsync(task, audioUrl, audioLanguage, token).ConfigureAwait(false);

        if (_rateLimitGates.Clear(task.Provider))
        {
            _logger.LogInformation("{Provider} rate limit lifted", task.Provider);
        }

        VerifyDownloadedFile(task, token);

        if (sidecarSubtitles != null && sidecarSubtitles.Count > 0)
        {
            await DownloadSidecarSubtitlesAsync(task.OutputPath, sidecarSubtitles, subtitleReferer, token).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Fetches the episode page, settles provider and language, and resolves the provider link to
    /// the hoster's embed URL. While the site shows its captcha gate this waits (see
    /// <see cref="CaptchaGateTracker"/>) and then fetches the page again, as its links expire.
    /// </summary>
    private async Task<string> ResolveEmbedUrlAsync(DownloadTask task, StreamingSiteService service, CancellationToken token)
    {
        while (true)
        {
            // Retries reuse the embed URL resolved earlier, so they need no provider link.
            if (!task.ResolvedEmbedUrls.ContainsKey(EmbedUrlKey(task))
                && await _captchaGates.WaitAsync(task.Source, message => ShowCaptchaWait(task, message), token).ConfigureAwait(false))
            {
                task.Error = null;
            }

            task.Status = DownloadStatus.Resolving;
            _historyService.UpdateDownload(task);

            // 1. Get episode details
            var details = await service.GetEpisodeDetailsAsync(task.EpisodeUrl, token).ConfigureAwait(false);
            task.EpisodeTitle = details.TitleEn ?? details.TitleDe ?? "Unknown";

            // 2. Rename output path to include episode title if available
            var newPath = PathHelper.InsertEpisodeTitleInPath(task.OutputPath, task.EpisodeTitle);
            if (newPath != task.OutputPath)
            {
                task.OutputPath = newPath;
                _logger.LogDebug("Updated output path with episode title: {Path}", newPath);
            }

            ApplyFilmTitleToOutputPath(task);

            if (details.ProvidersByLanguage.Count == 0 || details.ProvidersByLanguage.Values.All(p => p.Count == 0))
            {
                var unsupportedHint = details.UnsupportedProviders.Count > 0
                    ? $" (found unsupported host(s): {string.Join(", ", details.UnsupportedProviders)})"
                    : string.Empty;
                throw new ProviderUnavailableException(
                    $"No supported providers available for this title{unsupportedHint}",
                    skipFallback: true);
            }

            if (!details.ProvidersByLanguage.TryGetValue(task.Language, out var providers) ||
                !providers.TryGetValue(task.Provider, out var redirectUrl))
            {
                var fallbackResult = TryFindFallbackProvider(details, task.Language, task.Provider, task.FailedProviders);
                if (fallbackResult == null)
                {
                    var availableLangs = string.Join(", ", details.ProvidersByLanguage.Keys.Select(k => LanguageDisplayName(k, task.Source)));
                    throw new ProviderUnavailableException(
                        $"Provider {task.Provider} not available for {LanguageDisplayName(task.Language, task.Source)} (available: {availableLangs})");
                }

                redirectUrl = fallbackResult.Value.url;
                task.Provider = fallbackResult.Value.provider;
                _logger.LogInformation("Falling back to provider {Provider} for {Url}", task.Provider, task.EpisodeUrl);

                // If we fell back to a different language, relocate the output to that language's
                // folder, update the recorded language, and surface a notice to the user.
                var matchedLang = fallbackResult.Value.language;
                if (!matchedLang.Equals(task.Language, StringComparison.OrdinalIgnoreCase))
                {
                    var config = Plugin.Instance?.Configuration;
                    var isMovie = PathHelper.IsMovieUrl(task.EpisodeUrl);
                    var oldBase = config?.GetDownloadPath(task.Source, task.Language, isMovie) ?? string.Empty;
                    var newBase = config?.GetDownloadPath(task.Source, matchedLang, isMovie) ?? string.Empty;

                    if (!string.IsNullOrEmpty(newBase) && !string.IsNullOrEmpty(oldBase))
                    {
                        var relative = Path.GetRelativePath(oldBase, task.OutputPath);
                        task.OutputPath = Path.Combine(newBase, relative);
                    }

                    var oldLang = task.Language;
                    task.Language = matchedLang;
                    task.LanguageFallbackNote =
                        $"Fell back to {LanguageDisplayName(matchedLang, task.Source)} " +
                        $"({LanguageDisplayName(oldLang, task.Source)} unavailable)";
                    _logger.LogInformation(
                        "Language fallback for {Url}: {Old} unavailable, downloading {New} instead",
                        task.EpisodeUrl, oldLang, matchedLang);
                    _historyService.UpdateDownload(task);
                }
            }

            // 3. Resolve the provider link to the hoster's embed URL. Retries reuse it: the embed
            //    URL does not change between attempts, and sites rate-limit their provider links.
            if (task.ResolvedEmbedUrls.TryGetValue(EmbedUrlKey(task), out var embedUrl))
            {
                return embedUrl;
            }

            try
            {
                embedUrl = await service.ResolveRedirectAsync(redirectUrl, token).ConfigureAwait(false);
            }
            catch (CaptchaGateException ex)
            {
                _captchaGates.Record(task.Source, ex.Message);
                _logger.LogWarning(
                    "{Source} answered with its captcha gate; downloads from it wait and re-check every {Minutes} minutes",
                    task.Source,
                    _captchaGates.RecheckInterval.TotalMinutes);
                continue;
            }

            if (_captchaGates.Clear(task.Source))
            {
                _logger.LogInformation("{Source} captcha gate lifted", task.Source);
            }

            task.ResolvedEmbedUrls[EmbedUrlKey(task)] = embedUrl;
            _logger.LogInformation("Resolved to embed URL: {EmbedUrl}", embedUrl);
            return embedUrl;
        }
    }

    /// <summary>
    /// Keys a task's resolved embed URLs; an embed URL belongs to a language and provider.
    /// </summary>
    private static string EmbedUrlKey(DownloadTask task) => $"{task.Language}/{task.Provider}";

    /// <summary>
    /// Shows that a download waits for the site's captcha gate to lift.
    /// </summary>
    private void ShowCaptchaWait(DownloadTask task, string message)
    {
        task.Status = DownloadStatus.Retrying;
        task.Error = $"{message} Waiting for it to lift "
            + $"(checking every {_captchaGates.RecheckInterval.TotalMinutes:0} minutes)...";
        _historyService.UpdateDownload(task);
    }

    private void ShowRateLimitWait(DownloadTask task, string message)
    {
        task.Status = DownloadStatus.Retrying;
        task.Error = $"{message} — waiting up to 60 min "
            + $"(retrying every {_rateLimitGates.RecheckInterval.TotalMinutes:0} minutes)...";
        _historyService.UpdateDownload(task);
    }

    /// <summary>
    /// Verifies the downloaded file exists and has content, marks task as completed.
    /// </summary>
    private void VerifyDownloadedFile(DownloadTask task, CancellationToken token)
    {
        if (token.IsCancellationRequested)
        {
            task.Status = DownloadStatus.Cancelled;
            return;
        }

        // Verify the file exists and has content
        var fileInfo = new FileInfo(task.OutputPath);
        if (!fileInfo.Exists || fileInfo.Length < 1024)
        {
            throw new InvalidOperationException(
                $"Downloaded file is missing or too small ({fileInfo.Length} bytes)");
        }

        task.Status = DownloadStatus.Completed;
        task.CompletedAt = DateTime.UtcNow;
        task.Progress = 100;
        task.FileSizeBytes = fileInfo.Length;
        _logger.LogInformation("Download completed: {Path} ({Size} bytes)", task.OutputPath, fileInfo.Length);
    }

    /// <summary>
    /// Tries to find a fallback provider when the preferred one is unavailable.
    /// </summary>
    private (string provider, string url, string language)? TryFindFallbackProvider(
        EpisodeDetails details,
        string language,
        string excludeProvider,
        IReadOnlySet<string>? failedProviders = null)
    {
        // Helper: try find provider inside a single language block
        (string provider, string url, string language)? FindInLanguage(string lang)
        {
            if (!details.ProvidersByLanguage.TryGetValue(lang, out var providers))
            {
                return null;
            }

            var providerPriority = new[] { "VOE", "Filemoon", "Vidmoly", "Vidoza", "Vidara", "MegaPlay", "NineAnimeZ" };
            var extractorNames = _extractors.Select(e => e.ProviderName).ToHashSet(StringComparer.OrdinalIgnoreCase);

            bool IsExcluded(string name) =>
                name.Equals(excludeProvider, StringComparison.OrdinalIgnoreCase) ||
                (failedProviders != null && failedProviders.Contains(name));

            foreach (var prov in providerPriority)
            {
                if (IsExcluded(prov))
                {
                    continue;
                }

                if (providers.TryGetValue(prov, out var url) &&
                    extractorNames.Contains(prov))
                {
                    return (prov, url, lang);
                }
            }

            foreach (var (name, url) in providers)
            {
                if (!IsExcluded(name) &&
                    extractorNames.Contains(name))
                {
                    return (name, url, lang);
                }
            }

            return null;
        }

        // 1) Try in the requested language first
        var found = FindInLanguage(language);
        if (found != null)
        {
            return found;
        }

        // 2) Build fallback language order from configuration
        var configValue = Plugin.Instance?.Configuration?.LanguageFallbackOrder ?? "1";
        var fallbackOrder = GetFallbackLanguageOrder(language, configValue);

        // If config indicates "No fallback" (e.g. option "1"), this will be empty.
        foreach (var lang in fallbackOrder)
        {
            if (lang.Equals(language, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            found = FindInLanguage(lang);
            if (found != null)
            {
                return found;
            }
        }

        return null;
    }

    /// <summary>
    /// Returns language keys in the configured fallback order suitable for the requested language key.
    /// </summary>
    private IEnumerable<string> GetFallbackLanguageOrder(string currentLanguage, string configOption)
    {
        // Map numeric options (see PluginConfiguration.LanguageFallbackOrder) to language-key orders.
        // Options (as in config docs):
        // "1" = No fallback
        // "2" = German DUB > German SUB > English SUB (recommended)
        // "3" = German DUB > English SUB > German SUB
        // "4" = English SUB > German DUB > German SUB
        // "5" = English SUB > German SUB > German DUB
        // "6" = German SUB > German DUB > English SUB
        // "7" = German SUB > English SUB > German DUB

        // Normalize config option
        if (!int.TryParse(configOption, out var opt))
        {
            opt = 1;
        }

        // Map numeric options to language-key orders ("1"=GerDub, "2"=EngSub, "3"=GerSub)
        string[] order = opt switch
        {
            2 => [ "1", "3", "2" ],
            3 => [ "1", "2", "3" ],
            4 => [ "2", "1", "3" ],
            5 => [ "2", "3", "1" ],
            6 => [ "3", "1", "2" ],
            7 => [ "3", "2", "1" ],
            _ => Array.Empty<string>(), // "1" or unknown => no fallback
        };

        if (order.Length > 0 && !order.Contains(currentLanguage, StringComparer.OrdinalIgnoreCase))
        {
            // Put requested language first so loops skip it quickly
            order = (new[] { currentLanguage }).Concat(order).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        }

        return order;
    }

    /// <summary>
    /// Returns a human-readable language name for a language key, matching the labels shown in the UI.
    /// </summary>
    private static string LanguageDisplayName(string langKey, string source)
    {
        if (string.Equals(source, "animekai", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(source, "nineanime", StringComparison.OrdinalIgnoreCase))
        {
            return langKey switch
            {
                "1" => "English Dub",
                "2" => "English Sub",
                _ => langKey,
            };
        }

        if (string.Equals(source, "sto", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(source, "filmo", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(source, "filmpalast", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(source, "megakino", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(source, "moflix", StringComparison.OrdinalIgnoreCase))
        {
            return langKey switch
            {
                "1" => "German Dub",
                "2" => "English Dub",
                _ => langKey,
            };
        }

        // aniworld (default)
        return langKey switch
        {
            "1" => "German Dub",
            "2" => "English Sub",
            "3" => "German Sub",
            _ => langKey,
        };
    }

    /// <summary>
    /// Triggers a Jellyfin library scan for the directory containing the downloaded file.
    /// </summary>
    private void TriggerLibraryScan(string filePath)
    {
        var config = Plugin.Instance?.Configuration;
        if (config?.AutoScanLibrary != true)
        {
            _logger.LogDebug("Auto library scan disabled, skipping");
            return;
        }

        try
        {
            var directory = Path.GetDirectoryName(filePath);
            if (!string.IsNullOrEmpty(directory))
            {
                _libraryMonitor.ReportFileSystemChanged(directory);
                _logger.LogInformation("Triggered library scan for: {Directory}", directory);
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to trigger library scan for {Path}", filePath);
        }
    }

    /// <summary>
    /// Cleans up a failed download file and its empty parent directories.
    /// </summary>
    private void CleanupPartialFile(string filePath, string source, string? language = null, string? episodeUrl = null)
    {
        try
        {
            if (!string.IsNullOrEmpty(filePath) && File.Exists(filePath))
            {
                var size = new FileInfo(filePath).Length;
                File.Delete(filePath);
                _logger.LogInformation("Cleaned up failed download file: {Path} ({Size} bytes)", filePath, size);
            }

            if (!string.IsNullOrEmpty(filePath))
            {
                CleanupEmptyParentDirectories(filePath, source, language, episodeUrl);
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Failed to cleanup partial file: {Path}", filePath);
        }
    }

    /// <summary>
    /// Cleans up a file on cancellation — removes regardless of size since
    /// a cancelled download is always incomplete/unwanted.
    /// </summary>
    private void CleanupFileOnCancel(string filePath, string source, string? language = null, string? episodeUrl = null)
    {
        try
        {
            if (!string.IsNullOrEmpty(filePath) && File.Exists(filePath))
            {
                var size = new FileInfo(filePath).Length;
                File.Delete(filePath);
                _logger.LogInformation("Cleaned up cancelled download file: {Path} ({Size} bytes)", filePath, size);
            }

            if (!string.IsNullOrEmpty(filePath))
            {
                CleanupEmptyParentDirectories(filePath, source, language, episodeUrl);
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to cleanup cancelled file: {Path}", filePath);
        }
    }

    /// <summary>
    /// Removes empty parent directories up to (but not including) the configured download base path.
    /// </summary>
    private void CleanupEmptyParentDirectories(string filePath, string source, string? language = null, string? episodeUrl = null)
    {
        var isMovie = !string.IsNullOrEmpty(episodeUrl) && PathHelper.IsMovieUrl(episodeUrl);
        var basePath = Plugin.Instance?.Configuration.GetDownloadPath(source, language, isMovie) ?? string.Empty;
        if (string.IsNullOrEmpty(basePath))
        {
            return;
        }

        try
        {
            var normalizedBase = Path.GetFullPath(basePath).TrimEnd(Path.DirectorySeparatorChar);
            var dir = Path.GetDirectoryName(filePath);

            for (int i = 0; i < 2 && !string.IsNullOrEmpty(dir); i++)
            {
                var normalizedDir = Path.GetFullPath(dir).TrimEnd(Path.DirectorySeparatorChar);

                if (normalizedDir.Equals(normalizedBase, StringComparison.Ordinal) ||
                    !normalizedDir.StartsWith(normalizedBase, StringComparison.Ordinal))
                {
                    break;
                }

                if (Directory.Exists(dir) && IsDirectoryEmpty(dir))
                {
                    Directory.Delete(dir);
                    _logger.LogInformation("Removed empty directory: {Dir}", dir);
                }
                else
                {
                    break;
                }

                dir = Path.GetDirectoryName(dir);
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Failed to cleanup empty parent directories for: {Path}", filePath);
        }
    }

    private static bool IsDirectoryEmpty(string path)
    {
        return !Directory.EnumerateFileSystemEntries(path).Any();
    }

    /// <summary>
    /// Downloads a stream using ffmpeg. Uses ArgumentList to avoid shell injection
    /// and argument quoting issues with URLs or file paths containing special characters.
    /// </summary>
    private async Task DownloadWithFfmpegAsync(
        DownloadTask task,
        string? audioUrl,
        string? audioLanguage,
        CancellationToken cancellationToken)
    {
        var ffmpegPath = FindFfmpeg();
        if (string.IsNullOrEmpty(ffmpegPath))
        {
            throw new InvalidOperationException("ffmpeg not found. Please ensure ffmpeg is installed.");
        }

        // Use ProcessStartInfo.ArgumentList for safe argument passing (no shell quoting issues).
        // This prevents argument injection via crafted stream URLs or file paths.
        var startInfo = new ProcessStartInfo
        {
            FileName = ffmpegPath,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };

        var isMegaPlay = string.Equals(task.Provider, "MegaPlay", StringComparison.OrdinalIgnoreCase);
        var isNineAnimeZ = string.Equals(task.Provider, "NineAnimeZ", StringComparison.OrdinalIgnoreCase);
        var hlsCaps = isMegaPlay ? GetFfmpegHlsCapabilities(ffmpegPath) : null;

        string? pacedTempDir = null;
        try
        {
            string videoInput = task.StreamUrl!;
            string? audioInput = audioUrl;
            var usingLocalPacedHls = false;

            if (isMegaPlay)
            {
                pacedTempDir = Path.Combine(
                    Path.GetTempPath(),
                    $"aniworld_hls_{task.Id}_{Guid.NewGuid().ToString("N")[..8]}");
                Directory.CreateDirectory(pacedTempDir);

                var localInputs = await TryDownloadMegaPlayHlsPacedAsync(task, task.StreamUrl!, audioUrl, pacedTempDir, cancellationToken)
                    .ConfigureAwait(false);
                if (localInputs != null)
                {
                    videoInput = localInputs.Value.VideoPlaylistPath;
                    audioInput = localInputs.Value.AudioPlaylistPath;
                    usingLocalPacedHls = true;
                    task.Progress = Math.Max(task.Progress, 96);
                }
            }

            var httpReferer = !usingLocalPacedHls && isMegaPlay
                ? MegaPlayExtractor.RequiredReferer
                : !usingLocalPacedHls && isNineAnimeZ ? NineAnimeZExtractor.RequiredReferer : null;
            var httpOrigin = !usingLocalPacedHls && isMegaPlay
                ? MegaPlayExtractor.RequiredOrigin
                : !usingLocalPacedHls && isNineAnimeZ ? NineAnimeZExtractor.RequiredOrigin : null;

            ConfigureFfmpegInputs(
                startInfo.ArgumentList,
                videoInput,
                audioInput,
                usingLocalPacedHls,
                httpReferer,
                httpOrigin,
                hlsCaps);

            startInfo.ArgumentList.Add("-bsf:a");
            startInfo.ArgumentList.Add("aac_adtstoasc");

            if (!string.IsNullOrEmpty(audioLanguage))
            {
                startInfo.ArgumentList.Add("-metadata:s:a:0");
                startInfo.ArgumentList.Add($"language={audioLanguage}");
            }

            startInfo.ArgumentList.Add("-y");
            startInfo.ArgumentList.Add(task.OutputPath);

            // Pass proxy to ffmpeg via the http_proxy environment variable
            var proxyUrl = Plugin.Instance?.Configuration?.ProxyUrl;
            if (!string.IsNullOrWhiteSpace(proxyUrl))
            {
                startInfo.Environment["http_proxy"] = proxyUrl;
                startInfo.Environment["HTTP_PROXY"] = proxyUrl;
            }

            _logger.LogDebug("Running ffmpeg for: {Url} -> {Path}", videoInput, task.OutputPath);

            using var process = new Process { StartInfo = startInfo };
            process.Start();

            var progressPattern = new Regex(@"time=(?<time>\d+:\d+:\d+\.\d+)", RegexOptions.Compiled);
            var durationPattern = new Regex(@"Duration:\s*(?<dur>\d+:\d+:\d+\.\d+)", RegexOptions.Compiled);
            var sizePattern = new Regex(@"size=\s*(?<size>\d+)kB", RegexOptions.Compiled);
            TimeSpan? totalDuration = null;
            var lastProgressTime = TimeSpan.Zero;
            var sawRateLimit = false;
            var sawSegmentFailure = false;
            string? firstRateLimitLine = null;
            string? firstSegmentFailureLine = null;
            var stderrTail = new Queue<string>(15);

            var stderrTask = Task.Run(async () =>
            {
                while (!process.StandardError.EndOfStream)
                {
                    var line = await process.StandardError.ReadLineAsync(cancellationToken).ConfigureAwait(false);
                    if (line == null) continue;

                    if (!sawRateLimit &&
                        (line.Contains("HTTP error 429", StringComparison.OrdinalIgnoreCase) ||
                         line.Contains("429 Too Many Requests", StringComparison.OrdinalIgnoreCase)))
                    {
                        sawRateLimit = true;
                        firstRateLimitLine = line.Trim();
                    }

                    if (!sawSegmentFailure &&
                        (line.Contains("failed too many times, skipping", StringComparison.OrdinalIgnoreCase) ||
                         line.Contains("Failed to open segment", StringComparison.OrdinalIgnoreCase)))
                    {
                        sawSegmentFailure = true;
                        firstSegmentFailureLine = line.Trim();
                    }

                    if (stderrTail.Count >= 15)
                    {
                        stderrTail.Dequeue();
                    }

                    stderrTail.Enqueue(line);

                    if (totalDuration == null)
                    {
                        var durMatch = durationPattern.Match(line);
                        if (durMatch.Success && TimeSpan.TryParse(durMatch.Groups["dur"].Value, out var dur))
                        {
                            totalDuration = dur;
                        }
                    }

                    var timeMatch = progressPattern.Match(line);
                    if (timeMatch.Success && TimeSpan.TryParse(timeMatch.Groups["time"].Value, out var currentTime))
                    {
                        if (currentTime > lastProgressTime)
                        {
                            lastProgressTime = currentTime;
                        }

                        if (!usingLocalPacedHls && totalDuration.HasValue && totalDuration.Value.TotalSeconds > 0)
                        {
                            task.Progress = Math.Min(99, (int)(currentTime.TotalSeconds / totalDuration.Value.TotalSeconds * 100));
                        }
                    }

                    var sizeMatch = sizePattern.Match(line);
                    if (!usingLocalPacedHls && sizeMatch.Success && long.TryParse(sizeMatch.Groups["size"].Value, out var sizeKb))
                    {
                        task.FileSizeBytes = sizeKb * 1024;
                    }
                }
            }, cancellationToken);

            try
            {
                await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
                await stderrTask.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                if (!process.HasExited)
                {
                    process.Kill(entireProcessTree: true);
                }

                throw;
            }

            ValidateFfmpegOutcome(
                process.ExitCode,
                totalDuration,
                lastProgressTime,
                sawRateLimit,
                firstRateLimitLine,
                sawSegmentFailure,
                firstSegmentFailureLine,
                task.Provider,
                stderrTail,
                _logger);
        }
        finally
        {
            if (!string.IsNullOrEmpty(pacedTempDir))
            {
                try
                {
                    if (Directory.Exists(pacedTempDir))
                    {
                        Directory.Delete(pacedTempDir, recursive: true);
                    }
                }
                catch (Exception ex)
                {
                    _logger.LogDebug(ex, "Failed to cleanup temp HLS directory: {Dir}", pacedTempDir);
                }
            }
        }
    }

    internal static void ValidateFfmpegOutcome(
        int exitCode,
        TimeSpan? totalDuration,
        TimeSpan lastProgressTime,
        bool sawRateLimit,
        string? firstRateLimitLine,
        bool sawSegmentFailure,
        string? firstSegmentFailureLine,
        string provider,
        IEnumerable<string> stderrTail,
        ILogger? logger = null)
    {
        var isTruncatedByDuration = totalDuration.HasValue
            && totalDuration.Value.TotalSeconds >= 120
            && lastProgressTime > TimeSpan.Zero
            && lastProgressTime.TotalSeconds < totalDuration.Value.TotalSeconds * 0.90
            && (totalDuration.Value - lastProgressTime) > TimeSpan.FromSeconds(30);

        var lostTrailingSegments = totalDuration.HasValue
            && sawSegmentFailure
            && lastProgressTime > TimeSpan.Zero
            && (totalDuration.Value - lastProgressTime) > TimeSpan.FromSeconds(15);

        var isIncomplete = exitCode != 0 || isTruncatedByDuration || lostTrailingSegments;

        if (sawRateLimit && (isIncomplete || sawSegmentFailure))
        {
            var reason = firstRateLimitLine ?? "HTTP error 429 Too Many Requests";
            logger?.LogWarning("ffmpeg hit rate limit ({Provider}): {Reason}", provider, reason);
            throw new RateLimitException($"HTTP 429 rate limit ({provider}): {reason}");
        }

        if (exitCode != 0)
        {
            var tailText = string.Join(" | ", stderrTail.Where(l => !string.IsNullOrWhiteSpace(l)).TakeLast(5));
            if (!string.IsNullOrEmpty(tailText))
            {
                logger?.LogWarning("ffmpeg exited with code {Code}. Tail output: {Output}", exitCode, tailText);
                throw new InvalidOperationException($"ffmpeg exited with code {exitCode}: {tailText}");
            }

            throw new InvalidOperationException($"ffmpeg exited with code {exitCode}");
        }

        if (isTruncatedByDuration || lostTrailingSegments)
        {
            var detail = firstSegmentFailureLine != null ? $" ({firstSegmentFailureLine})" : string.Empty;
            var msg = $"Downloaded video is incomplete ({lastProgressTime:hh\\:mm\\:ss} of {totalDuration!.Value:hh\\:mm\\:ss}){detail}";
            logger?.LogWarning("Detected truncated download for {Provider}: {Message}", provider, msg);
            throw new InvalidOperationException(msg);
        }
    }

    private static void ConfigureFfmpegInputs(
        IList<string> args,
        string videoInput,
        string? audioInput,
        bool isLocalHls,
        string? httpReferer,
        string? httpOrigin,
        FfmpegHlsCapabilities? hlsCaps)
    {
        if (isLocalHls)
        {
            AddHlsExtensionOptions(args, hlsCaps);
        }
        else
        {
            AddHttpInputOptions(args, httpReferer, httpOrigin, hlsCaps);
        }

        args.Add("-i");
        args.Add(videoInput);

        if (!string.IsNullOrEmpty(audioInput))
        {
            if (isLocalHls)
            {
                AddHlsExtensionOptions(args, hlsCaps);
            }
            else
            {
                AddHttpInputOptions(args, httpReferer, httpOrigin, hlsCaps);
            }

            args.Add("-i");
            args.Add(audioInput);
            args.Add("-map");
            args.Add("0:v:0");
            args.Add("-map");
            args.Add("1:a:0");
            args.Add("-c:v");
            args.Add("copy");
            args.Add("-c:a");
            args.Add("copy");
        }
        else
        {
            args.Add("-c");
            args.Add("copy");
        }
    }

    private async Task<(string VideoPlaylistPath, string? AudioPlaylistPath)?> TryDownloadMegaPlayHlsPacedAsync(
        DownloadTask task,
        string videoUrl,
        string? audioUrl,
        string tempDir,
        CancellationToken cancellationToken)
    {
        var client = _httpClientFactory.CreateClient("AnimeKai");
        var videoPlaylistBytes = await FetchMegaPlayBytesWithRetryAsync(client, videoUrl, cancellationToken).ConfigureAwait(false);
        var videoPlaylistText = System.Text.Encoding.UTF8.GetString(videoPlaylistBytes);

        // Master playlists (without resolved media variants) fall back directly to ffmpeg
        if (videoPlaylistText.Contains("#EXT-X-STREAM-INF", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        string? audioPlaylistText = null;
        if (!string.IsNullOrEmpty(audioUrl))
        {
            var audioPlaylistBytes = await FetchMegaPlayBytesWithRetryAsync(client, audioUrl, cancellationToken).ConfigureAwait(false);
            audioPlaylistText = System.Text.Encoding.UTF8.GetString(audioPlaylistBytes);
        }

        var videoLines = videoPlaylistText.Split(new[] { "\r\n", "\n" }, StringSplitOptions.None);
        var audioLines = audioPlaylistText?.Split(new[] { "\r\n", "\n" }, StringSplitOptions.None);

        var totalSegments = CountHlsSegments(videoLines) + (audioLines != null ? CountHlsSegments(audioLines) : 0);
        if (totalSegments == 0)
        {
            return null;
        }

        _logger.LogDebug(
            "Downloading MegaPlay HLS paced ({Total} segments at {DelayMs}ms spacing) for {Title}",
            totalSegments, MegaPlaySegmentDelayMs, task.SeriesTitle);

        var completedSegments = 0;
        long totalBytes = 0;

        void OnSegmentSaved(long bytes)
        {
            completedSegments++;
            totalBytes += bytes;
            task.FileSizeBytes = totalBytes;
            task.Progress = Math.Min(95, (int)((double)completedSegments / totalSegments * 95));
        }

        var localVideoPath = Path.Combine(tempDir, "video.m3u8");
        await DownloadHlsPlaylistToDirAsync(
            client, new Uri(videoUrl), videoLines, tempDir, "v", localVideoPath, OnSegmentSaved, cancellationToken)
            .ConfigureAwait(false);

        string? localAudioPath = null;
        if (!string.IsNullOrEmpty(audioUrl) && audioLines != null)
        {
            localAudioPath = Path.Combine(tempDir, "audio.m3u8");
            await DownloadHlsPlaylistToDirAsync(
                client, new Uri(audioUrl), audioLines, tempDir, "a", localAudioPath, OnSegmentSaved, cancellationToken)
                .ConfigureAwait(false);
        }

        return (localVideoPath, localAudioPath);
    }

    private static int CountHlsSegments(string[] lines)
    {
        var count = 0;
        foreach (var raw in lines)
        {
            var line = raw.Trim();
            if (!string.IsNullOrEmpty(line) && !line.StartsWith('#'))
            {
                count++;
            }
        }

        return count;
    }

    private async Task DownloadHlsPlaylistToDirAsync(
        HttpClient client,
        Uri playlistUri,
        string[] lines,
        string tempDir,
        string prefix,
        string localPlaylistPath,
        Action<long> onSegmentSaved,
        CancellationToken cancellationToken)
    {
        var rewritten = new System.Text.StringBuilder(lines.Length * 32);
        var segIndex = 0;
        var auxIndex = 0;
        var uriAttrPattern = new Regex(@"URI=""(?<uri>[^""]+)""", RegexOptions.IgnoreCase);

        foreach (var rawLine in lines)
        {
            var trimmed = rawLine.Trim();
            if (string.IsNullOrEmpty(trimmed))
            {
                continue;
            }

            if (trimmed.StartsWith('#'))
            {
                if ((trimmed.StartsWith("#EXT-X-KEY:", StringComparison.OrdinalIgnoreCase) ||
                     trimmed.StartsWith("#EXT-X-MAP:", StringComparison.OrdinalIgnoreCase)) &&
                    uriAttrPattern.Match(trimmed) is { Success: true } attrMatch)
                {
                    var resolvedAux = new Uri(playlistUri, attrMatch.Groups["uri"].Value).ToString();
                    var auxBytes = await FetchMegaPlayBytesWithRetryAsync(client, resolvedAux, cancellationToken)
                        .ConfigureAwait(false);
                    var auxName = $"{prefix}_aux_{auxIndex++:D3}.bin";
                    await File.WriteAllBytesAsync(Path.Combine(tempDir, auxName), auxBytes, cancellationToken)
                        .ConfigureAwait(false);
                    trimmed = uriAttrPattern.Replace(trimmed, $"URI=\"{auxName}\"", 1);
                }

                rewritten.AppendLine(trimmed);
                continue;
            }

            var segmentUrl = new Uri(playlistUri, trimmed).ToString();
            var segBytes = await FetchMegaPlayBytesWithRetryAsync(client, segmentUrl, cancellationToken)
                .ConfigureAwait(false);
            var segFileName = $"{prefix}_{segIndex++:D5}.ts";
            await File.WriteAllBytesAsync(Path.Combine(tempDir, segFileName), segBytes, cancellationToken)
                .ConfigureAwait(false);

            onSegmentSaved(segBytes.Length);
            rewritten.AppendLine(segFileName);
        }

        await File.WriteAllTextAsync(localPlaylistPath, rewritten.ToString(), cancellationToken)
            .ConfigureAwait(false);
    }

    private async Task<byte[]> FetchMegaPlayBytesWithRetryAsync(
        HttpClient client,
        string url,
        CancellationToken cancellationToken)
    {
        for (var attempt = 0; attempt <= MegaPlaySegmentMaxRetries; attempt++)
        {
            await AcquireMegaPlaySlotAsync(cancellationToken).ConfigureAwait(false);

            try
            {
                using var req = new HttpRequestMessage(HttpMethod.Get, url);
                req.Headers.TryAddWithoutValidation("User-Agent", MegaPlayExtractor.BrowserUserAgent);
                req.Headers.TryAddWithoutValidation("Referer", MegaPlayExtractor.RequiredReferer);
                req.Headers.TryAddWithoutValidation("Origin", MegaPlayExtractor.RequiredOrigin);

                using var resp = await client.SendAsync(req, HttpCompletionOption.ResponseContentRead, cancellationToken)
                    .ConfigureAwait(false);

                if (resp.StatusCode == System.Net.HttpStatusCode.TooManyRequests)
                {
                    var retryDelta = resp.Headers.RetryAfter?.Delta
                        ?? (resp.Headers.RetryAfter?.Date.HasValue == true
                            ? resp.Headers.RetryAfter.Date.Value - DateTimeOffset.UtcNow
                            : (TimeSpan?)null);
                    var retrySeconds = retryDelta?.TotalSeconds ?? 0;

                    if (retrySeconds > 45 || attempt >= MegaPlaySegmentMaxRetries)
                    {
                        throw new RateLimitException(
                            $"HTTP 429 rate limit (MegaPlay): HTTP error 429 Too Many Requests (Retry-After={retrySeconds:0}s)");
                    }

                    var wait = retryDelta.HasValue && retryDelta.Value > TimeSpan.Zero
                        ? retryDelta.Value + TimeSpan.FromSeconds(1)
                        : TimeSpan.FromSeconds(5 * (attempt + 1));
                    _logger.LogDebug("MegaPlay segment 429 short burst wait {Seconds:0.0}s for {Url}", wait.TotalSeconds, url);
                    await Task.Delay(wait, cancellationToken).ConfigureAwait(false);
                    continue;
                }

                resp.EnsureSuccessStatusCode();
                return await resp.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (RateLimitException)
            {
                throw;
            }
            catch (HttpRequestException ex) when (attempt < MegaPlaySegmentMaxRetries)
            {
                _logger.LogDebug(ex, "Transient error fetching MegaPlay HLS resource (attempt {Attempt}): {Url}", attempt + 1, url);
                await Task.Delay(TimeSpan.FromSeconds(1 << attempt), cancellationToken).ConfigureAwait(false);
            }
        }

        throw new InvalidOperationException($"Failed to fetch MegaPlay HLS resource after retries: {url}");
    }

    private async Task AcquireMegaPlaySlotAsync(CancellationToken cancellationToken)
    {
        await _megaPlayPacingLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var nowTicks = DateTime.UtcNow.Ticks;
            var delayTicks = _nextMegaPlayRequestTicks - nowTicks;
            if (delayTicks > 0)
            {
                await Task.Delay(TimeSpan.FromTicks(delayTicks), cancellationToken).ConfigureAwait(false);
            }

            _nextMegaPlayRequestTicks = DateTime.UtcNow.Ticks + TimeSpan.FromMilliseconds(MegaPlaySegmentDelayMs).Ticks;
        }
        finally
        {
            _megaPlayPacingLock.Release();
        }
    }

    private static void AddHlsExtensionOptions(
        IList<string> args,
        FfmpegHlsCapabilities? hlsCaps)
    {
        if (hlsCaps == null)
        {
            return;
        }

        if (hlsCaps.SupportsAllowedExtensions)
        {
            args.Add("-allowed_extensions");
            args.Add("ALL");
        }

        if (hlsCaps.SupportsAllowedSegmentExtensions)
        {
            args.Add("-allowed_segment_extensions");
            args.Add("ALL");
        }

        if (hlsCaps.SupportsExtensionPicky)
        {
            args.Add("-extension_picky");
            args.Add("0");
        }
    }

    private static void AddHttpInputOptions(
        IList<string> args,
        string? referer,
        string? origin,
        FfmpegHlsCapabilities? hlsCaps)
    {
        args.Add("-reconnect");
        args.Add("1");
        args.Add("-reconnect_streamed");
        args.Add("1");
        args.Add("-reconnect_delay_max");
        args.Add("5");

        AddHlsExtensionOptions(args, hlsCaps);

        if (string.IsNullOrEmpty(referer))
        {
            return;
        }

        args.Add("-user_agent");
        args.Add(MegaPlayExtractor.BrowserUserAgent);
        args.Add("-headers");
        args.Add($"Referer: {referer}\r\nOrigin: {origin}\r\n");
    }

    /// <summary>
    /// Downloads English and German VTT subtitle tracks as Jellyfin sidecar files
    /// (<c>{video}.en.vtt</c>, <c>{video}.de.vtt</c>). Failures are logged and ignored
    /// so subtitle issues never fail a completed video download.
    /// </summary>
    private async Task DownloadSidecarSubtitlesAsync(
        string videoOutputPath,
        List<MegaPlaySubtitleTrack> tracks,
        string referer,
        CancellationToken cancellationToken)
    {
        var dir = Path.GetDirectoryName(videoOutputPath);
        var baseName = Path.GetFileNameWithoutExtension(videoOutputPath);
        if (string.IsNullOrEmpty(dir) || string.IsNullOrEmpty(baseName))
        {
            return;
        }

        var client = _httpClientFactory.CreateClient("AnimeKai");
        var savedLangs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var track in tracks)
        {
            var langCode = track.Label.StartsWith("English", StringComparison.OrdinalIgnoreCase)
                ? "en"
                : track.Label.StartsWith("German", StringComparison.OrdinalIgnoreCase)
                    ? "de"
                    : null;

            if (langCode == null || !savedLangs.Add(langCode))
            {
                continue;
            }

            try
            {
                using var req = new HttpRequestMessage(HttpMethod.Get, track.Url);
                req.Headers.Add("Referer", referer);
                using var resp = await client.SendAsync(req, cancellationToken).ConfigureAwait(false);
                if (!resp.IsSuccessStatusCode)
                {
                    continue;
                }

                var content = await resp.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
                if (string.IsNullOrWhiteSpace(content))
                {
                    continue;
                }

                var ext = track.Url.Contains(".srt", StringComparison.OrdinalIgnoreCase) ? ".srt" : ".vtt";
                var subPath = Path.Combine(dir, $"{baseName}.{langCode}{ext}");
                await File.WriteAllTextAsync(subPath, content, cancellationToken).ConfigureAwait(false);
                _logger.LogDebug("Saved sidecar subtitle: {Path}", subPath);
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Failed to download sidecar subtitle ({Label}) from {Url}", track.Label, track.Url);
            }
        }
    }

    private FfmpegHlsCapabilities GetFfmpegHlsCapabilities(string ffmpegPath)
    {
        lock (_ffmpegCapsLock)
        {
            if (_cachedFfmpegHlsCaps != null &&
                string.Equals(_cachedFfmpegPath, ffmpegPath, StringComparison.Ordinal))
            {
                return _cachedFfmpegHlsCaps;
            }

            var caps = new FfmpegHlsCapabilities(
                SupportsAllowedExtensions: true,
                SupportsAllowedSegmentExtensions: false,
                SupportsExtensionPicky: false);

            try
            {
                var startInfo = new ProcessStartInfo
                {
                    FileName = ffmpegPath,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                };
                startInfo.ArgumentList.Add("-hide_banner");
                startInfo.ArgumentList.Add("-h");
                startInfo.ArgumentList.Add("demuxer=hls");

                using var proc = new Process { StartInfo = startInfo };
                proc.Start();
                var errTask = proc.StandardError.ReadToEndAsync();
                var output = proc.StandardOutput.ReadToEnd();
                proc.WaitForExit(5000);
                var err = errTask.Wait(1000) ? errTask.Result : string.Empty;
                var combined = output + "\n" + err;

                caps = new FfmpegHlsCapabilities(
                    SupportsAllowedExtensions: combined.Contains("-allowed_extensions", StringComparison.Ordinal),
                    SupportsAllowedSegmentExtensions: combined.Contains("-allowed_segment_extensions", StringComparison.Ordinal),
                    SupportsExtensionPicky: combined.Contains("-extension_picky", StringComparison.Ordinal));

                _logger.LogDebug(
                    "Detected ffmpeg HLS capabilities: allowed_extensions={Ext}, allowed_segment_extensions={SegExt}, extension_picky={Picky}",
                    caps.SupportsAllowedExtensions, caps.SupportsAllowedSegmentExtensions, caps.SupportsExtensionPicky);
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Failed to probe ffmpeg HLS capabilities; defaulting to -allowed_extensions only");
            }

            _cachedFfmpegPath = ffmpegPath;
            _cachedFfmpegHlsCaps = caps;
            return caps;
        }
    }

    private string? FindFfmpeg()
    {
        // Use Jellyfin's own ffmpeg path — works on all platforms.
        // EncoderPath may be a full path or just "ffmpeg" (bare name on PATH).
        // Jellyfin already validated it at startup, so trust it if non-empty.
        var encoderPath = _mediaEncoder.EncoderPath;
        return string.IsNullOrEmpty(encoderPath) ? null : encoderPath;
    }
}

/// <summary>
/// Represents an active download task.
/// </summary>
public class DownloadTask
{
    /// <summary>Gets or sets the task ID.</summary>
    public string Id { get; set; } = string.Empty;

    /// <summary>Gets or sets the episode URL.</summary>
    public string EpisodeUrl { get; set; } = string.Empty;

    /// <summary>Gets or sets the episode title.</summary>
    public string? EpisodeTitle { get; set; }

    /// <summary>Gets or sets the series title.</summary>
    public string SeriesTitle { get; set; } = string.Empty;

    /// <summary>Gets or sets the season number.</summary>
    public int Season { get; set; }

    /// <summary>Gets or sets the episode number.</summary>
    public int Episode { get; set; }

    /// <summary>Gets or sets the provider name.</summary>
    public string Provider { get; set; } = string.Empty;

    /// <summary>Gets or sets the language key.</summary>
    public string Language { get; set; } = string.Empty;

    /// <summary>Gets or sets a note shown to the user when the download fell back to another language.</summary>
    public string? LanguageFallbackNote { get; set; }

    /// <summary>Gets or sets the output file path.</summary>
    public string OutputPath { get; set; } = string.Empty;

    /// <summary>Gets or sets the stream URL.</summary>
    public string? StreamUrl { get; set; }

    /// <summary>Gets or sets the download status.</summary>
    public DownloadStatus Status { get; set; }

    /// <summary>Gets or sets the progress (0-100).</summary>
    public int Progress { get; set; }

    /// <summary>Gets or sets error message if failed.</summary>
    public string? Error { get; set; }

    /// <summary>Gets or sets the started timestamp.</summary>
    public DateTime StartedAt { get; set; }

    /// <summary>Gets or sets the completed timestamp.</summary>
    public DateTime? CompletedAt { get; set; }

    /// <summary>Gets or sets the retry count.</summary>
    public int RetryCount { get; set; }

    /// <summary>Gets or sets the max retries allowed.</summary>
    public int MaxRetries { get; set; }

    /// <summary>Gets or sets the file size in bytes.</summary>
    public long FileSizeBytes { get; set; }

    /// <summary>Gets or sets the source site ("aniworld" or "sto").</summary>
    public string Source { get; set; } = "aniworld";

    /// <summary>Gets or sets the username of the user who queued the download.</summary>
    public string? Username { get; set; }

    /// <summary>Gets or sets the insertion order for stable sorting.</summary>
    [JsonIgnore]
    public long SequenceNumber { get; set; }

    /// <summary>Gets or sets the cancellation token source.</summary>
    [JsonIgnore]
    public CancellationTokenSource? CancellationSource { get; set; }

    /// <summary>Gets the hoster embed URLs resolved for this task, keyed by language and provider.</summary>
    [JsonIgnore]
    public Dictionary<string, string> ResolvedEmbedUrls { get; } = new();

    /// <summary>Gets the providers that already failed all retries for this task.</summary>
    [JsonIgnore]
    public HashSet<string> FailedProviders { get; } = new(StringComparer.OrdinalIgnoreCase);
}

/// <summary>
/// Download status enum.
/// </summary>
public enum DownloadStatus
{
    /// <summary>Queued for download.</summary>
    Queued,

    /// <summary>Resolving provider links.</summary>
    Resolving,

    /// <summary>Extracting stream URL.</summary>
    Extracting,

    /// <summary>Downloading with ffmpeg.</summary>
    Downloading,

    /// <summary>Completed successfully.</summary>
    Completed,

    /// <summary>Download failed.</summary>
    Failed,

    /// <summary>Download cancelled.</summary>
    Cancelled,

    /// <summary>Waiting to retry after failure.</summary>
    Retrying,
}

internal sealed class ProviderUnavailableException : InvalidOperationException
{
    public ProviderUnavailableException(string message, bool skipFallback = false)
        : base(message)
    {
        SkipFallback = skipFallback;
    }

    public bool SkipFallback { get; }
}

internal sealed class RateLimitException : InvalidOperationException
{
    public RateLimitException(string message)
        : base(message)
    {
    }
}
