using System;
using System.Net;
using System.Net.Http;
using Jellyfin.Plugin.AniWorld.Extractors;
using Jellyfin.Plugin.AniWorld.Helpers;
using Jellyfin.Plugin.AniWorld.Services;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Plugins;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.AniWorld;

/// <summary>
/// Registers plugin services with the DI container.
/// </summary>
public class PluginServiceRegistrator : IPluginServiceRegistrator
{
    private const int HttpClientTimeoutSeconds = 50;

    /// <inheritdoc />
    public void RegisterServices(IServiceCollection serviceCollection, IServerApplicationHost applicationHost)
    {
        serviceCollection.AddHttpClient("CoverImages", c =>
            {
                c.Timeout = TimeSpan.FromSeconds(15);
                c.DefaultRequestHeaders.UserAgent.ParseAdd(
                    "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/134.0.0.0 Safari/537.36");
            })
            .ConfigurePrimaryHttpMessageHandler(services =>
            {
                // Disable cookies so no session leaks across cover hosts; CurlImpersonateHandler
                // already disables redirects by default (CURLOPT_FOLLOWLOCATION = 0).
                var impersonate = ConfigureBrowserHandler(services, useCookies: false);
                if (impersonate is CurlImpersonateHandler)
                {
                    return impersonate;
                }

                if (impersonate is HttpClientHandler httpHandler) httpHandler.AllowAutoRedirect = false;
                if (impersonate is SocketsHttpHandler socketsHandler) socketsHandler.AllowAutoRedirect = false;
                return impersonate;
            });
        serviceCollection.AddHttpClient("AniWorld", c => c.Timeout = TimeSpan.FromSeconds(HttpClientTimeoutSeconds))
            .ConfigurePrimaryHttpMessageHandler(ConfigureHandler);
        serviceCollection.AddHttpClient("STO", c => c.Timeout = TimeSpan.FromSeconds(HttpClientTimeoutSeconds))
            .ConfigurePrimaryHttpMessageHandler(ConfigureHandler);
        serviceCollection.AddHttpClient("Filmo", c => c.Timeout = TimeSpan.FromSeconds(HttpClientTimeoutSeconds))
            .ConfigurePrimaryHttpMessageHandler(ConfigureHandler);
        serviceCollection.AddHttpClient("FilmPalast", c => c.Timeout = TimeSpan.FromSeconds(HttpClientTimeoutSeconds))
            .ConfigurePrimaryHttpMessageHandler(ConfigureHandler);
        serviceCollection.AddHttpClient("MegaKino", c => c.Timeout = TimeSpan.FromSeconds(HttpClientTimeoutSeconds))
            .ConfigurePrimaryHttpMessageHandler(ConfigureHandler);
        // Moflix's JSON API sits behind Cloudflare and fingerprints non-browser TLS
        // clients, so it is served through curl-impersonate (a real Chrome
        // fingerprint) when the native library is available; otherwise it falls
        // back to the regular handler like the other providers.
        serviceCollection.AddHttpClient("Moflix", c => c.Timeout = TimeSpan.FromSeconds(HttpClientTimeoutSeconds))
            .ConfigurePrimaryHttpMessageHandler(services => ConfigureBrowserHandler(services));
        // AnimeKai's series pages (/watch/{slug}) 302-redirect to /watch/{slug}/ep-1 and do not
        // require TLS impersonation, so keep the standard redirect-following handler.
        serviceCollection.AddHttpClient("AnimeKai", c => c.Timeout = TimeSpan.FromSeconds(HttpClientTimeoutSeconds))
            .ConfigurePrimaryHttpMessageHandler(ConfigureHandler);
        serviceCollection.AddHttpClient("NineAnime", c => c.Timeout = TimeSpan.FromSeconds(HttpClientTimeoutSeconds))
            .ConfigurePrimaryHttpMessageHandler(services => ConfigureBrowserHandler(services, followRedirects: true));
        serviceCollection.AddSingleton<AniWorldService>();
        serviceCollection.AddSingleton<StoService>();
        serviceCollection.AddSingleton<FilmoService>();
        serviceCollection.AddSingleton<FilmPalastService>();
        serviceCollection.AddSingleton<MegaKinoService>();
        serviceCollection.AddSingleton<MoflixService>();
        serviceCollection.AddSingleton<AnimeKaiService>();
        serviceCollection.AddSingleton<NineAnimeService>();
        serviceCollection.AddSingleton<DownloadHistoryService>();
        serviceCollection.AddSingleton<WatchedSeriesService>();
        serviceCollection.AddSingleton<DownloadService>();
        serviceCollection.AddSingleton<IStreamExtractor, VoeExtractor>();
        serviceCollection.AddSingleton<IStreamExtractor, VidozaExtractor>();
        serviceCollection.AddSingleton<IStreamExtractor, VidmolyExtractor>();
        serviceCollection.AddSingleton<IStreamExtractor, VidaraExtractor>();
        serviceCollection.AddSingleton<IStreamExtractor, FilemoonExtractor>();
        serviceCollection.AddSingleton<IStreamExtractor, MegaKinoExtractor>();
        serviceCollection.AddSingleton<IStreamExtractor, MoflixClickExtractor>();
        serviceCollection.AddSingleton<MegaPlayExtractor>();
        serviceCollection.AddSingleton<IStreamExtractor>(sp => sp.GetRequiredService<MegaPlayExtractor>());
        serviceCollection.AddSingleton<IStreamExtractor, NineAnimeZExtractor>();
    }

    private static HttpMessageHandler ConfigureBrowserHandler(
        IServiceProvider services,
        bool useCookies = true,
        bool followRedirects = false)
    {
        var proxyUrl = Plugin.Instance?.Configuration?.ProxyUrl;
        var logger = services.GetService<ILogger<CurlImpersonateHandler>>();
        var impersonate = CurlImpersonateHandler.TryCreate(proxyUrl, logger, useCookies, followRedirects);
        if (impersonate != null)
        {
            return impersonate;
        }

        return ConfigureHandler(services);
    }

    private static HttpMessageHandler ConfigureHandler(IServiceProvider _)
    {
        var proxyUrl = Plugin.Instance?.Configuration?.ProxyUrl;
        if (!string.IsNullOrWhiteSpace(proxyUrl))
        {
            var proxyUri = new Uri(proxyUrl);
            var isSocks = proxyUri.Scheme.StartsWith("socks", StringComparison.OrdinalIgnoreCase);

            if (isSocks)
            {
                return new SocketsHttpHandler
                {
                    Proxy = new WebProxy(proxyUri),
                    UseProxy = true,
                };
            }

            var handler = new HttpClientHandler
            {
                Proxy = new WebProxy(proxyUri),
                UseProxy = true,
            };
            return handler;
        }

        return new HttpClientHandler();
    }
}
