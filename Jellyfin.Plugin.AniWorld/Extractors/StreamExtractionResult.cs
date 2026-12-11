using System.Threading;
using System.Threading.Tasks;

namespace Jellyfin.Plugin.AniWorld.Extractors;

/// <summary>
/// Result of extracting a direct stream from a hoster embed page,
/// including optional separate audio/subtitle tracks and HTTP headers required by ffmpeg.
/// </summary>
public sealed class StreamExtractionResult
{
    /// <summary>Gets or sets the primary video or muxed HLS/MP4 stream URL.</summary>
    public required string StreamUrl { get; init; }

    /// <summary>Gets or sets an optional separate audio playlist URL (for demuxed HLS streams).</summary>
    public string? AudioUrl { get; init; }

    /// <summary>Gets or sets an optional external subtitle track URL (e.g. WebVTT).</summary>
    public string? SubtitleUrl { get; init; }

    /// <summary>Gets or sets the ISO 639-2 audio language code (e.g. "jpn", "eng").</summary>
    public string? AudioLanguage { get; init; }

    /// <summary>Gets or sets the ISO 639-2 subtitle language code (e.g. "eng").</summary>
    public string? SubtitleLanguage { get; init; }

    /// <summary>Gets or sets the Referer header required to fetch the stream and segments.</summary>
    public string? Referer { get; init; }

    /// <summary>Gets or sets the Origin header required to fetch the stream and segments.</summary>
    public string? Origin { get; init; }

    /// <summary>Gets or sets the User-Agent header required to fetch the stream and segments.</summary>
    public string? UserAgent { get; init; }

    /// <summary>Gets or sets whether ffmpeg should allow non-standard HLS segment file extensions.</summary>
    public bool AllowAllHlsExtensions { get; init; }
}

/// <summary>
/// Optional extension of <see cref="IStreamExtractor"/> for hosters that require
/// custom HTTP headers, separate audio playlists, or external subtitle tracks.
/// </summary>
public interface IRichStreamExtractor : IStreamExtractor
{
    /// <summary>
    /// Extracts the direct stream URL along with any required headers and auxiliary tracks.
    /// </summary>
    Task<StreamExtractionResult?> ExtractStreamAsync(string embedUrl, CancellationToken cancellationToken = default);
}
