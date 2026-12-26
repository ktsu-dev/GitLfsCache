// Copyright (c) 2023-2026 ktsu-dev contributors

namespace ktsu.GitLfsCache;

using System.IO.Abstractions;
using ktsu.Essentials;
using ktsu.Essentials.EncryptionProviders.Aes;
using ktsu.Essentials.FileSystemProviders.Native;
using ktsu.GitLfsCache.Batch;
using ktsu.GitLfsCache.Configuration;
using ktsu.GitLfsCache.Endpoints;
using ktsu.GitLfsCache.Fetching;
using ktsu.GitLfsCache.Locks;
using ktsu.GitLfsCache.Observability;
using ktsu.GitLfsCache.Storage;
using ktsu.GitLfsCache.Tokens;
using ktsu.GitLfsCache.Upstreams;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using LogLevel = Microsoft.Extensions.Logging.LogLevel;
using Microsoft.Extensions.Options;

/// <summary>
/// Registers the caching Git LFS proxy with a service collection.
/// </summary>
public static class GitLfsCacheServiceCollectionExtensions
{
	/// <summary>
	/// Adds every service the proxy needs.
	/// </summary>
	/// <param name="services">The service collection.</param>
	/// <param name="configuration">Configuration to bind the options from.</param>
	/// <returns>The same service collection, for chaining.</returns>
	public static IServiceCollection AddGitLfsCache(
		this IServiceCollection services,
		IConfiguration configuration)
	{
		Ensure.NotNull(services);
		Ensure.NotNull(configuration);

		services.AddOptions<GitLfsCacheOptions>()
			.Bind(configuration.GetSection(GitLfsCacheOptions.SectionName))
			.ValidateOnStart();

		services.AddSingleton<IValidateOptions<GitLfsCacheOptions>, GitLfsCacheOptionsValidator>();

		services.TryAddTimeProvider();

		KeepTransferTokensOutOfLogs(services);

		// The store depends on IFileSystem rather than the Essentials marker interface, so a mock
		// filesystem can stand in during tests. The Essentials native provider supplies it at runtime.
		services.AddSingleton<IFileSystemProvider, NativeFileSystemProvider>();
		services.AddSingleton<IFileSystem>(provider => provider.GetRequiredService<IFileSystemProvider>());

		services.AddSingleton<IEncryptionProvider, AesEncryptionProvider>();

		services.AddSingleton<IUpstreamRegistry, UpstreamRegistry>();
		services.AddSingleton<IRepositoryAllowList, RepositoryAllowList>();
		services.AddSingleton<IHrefTokenCodec, HrefTokenCodec>();
		services.AddSingleton<BatchRewriter>();
		// Read straight from configuration rather than from bound options, because this decides which
		// services exist and registration happens before options are available.
		bool storeEnabled = configuration
			.GetSection(GitLfsCacheOptions.SectionName)
			.GetValue("Store:Enabled", defaultValue: true);

		if (storeEnabled)
		{
			services.AddSingleton<IObjectStore, ObjectStore>();
			services.AddSingleton<IEvictionPolicy, LeastRecentlyUsedEvictionPolicy>();
		}
		else
		{
			// No store, so no eviction, no staging sweep, and no startup check to write a probe file to
			// a volume that is not mounted. Readiness is satisfied outright rather than left to a check
			// that will never run.
			services.AddSingleton<IObjectStore, NullObjectStore>();
		}
		services.AddSingleton<IFetchCoalescer, FetchCoalescer>();

		// Its own instance, not the one inside FetchCoalescer, so an object key and a lock key cannot
		// collide however either is spelled.
		services.AddSingleton<ISingleFlight, SingleFlight>();
		services.AddSingleton<ICredentialAdmission, CredentialAdmission>();
		services.AddSingleton<ILockSnapshotStore, LockSnapshotStore>();
		services.AddSingleton<ILockListRefresher, LockListRefresher>();
		services.AddSingleton<LockListService>();
		services.AddSingleton<IUpstreamLimiter, UpstreamLimiter>();
		services.AddSingleton<LockFanOut>();
		services.AddSingleton<PublicUrlResolver>();
		services.AddSingleton(_ =>
		{
			StoreReadiness readiness = new();

			if (!storeEnabled)
			{
				readiness.MarkReady();
			}

			return readiness;
		});
		services.AddSingleton<CacheMetrics>();
		services.AddSingleton<UpstreamRelay>();
		services.AddSingleton<ObjectRouteHandler>();
		services.AddSingleton<LockRouteHandler>();
		services.AddSingleton<GitLfsCacheHandler>();

		services.AddMetrics();

		if (storeEnabled)
		{
			services.AddHostedService<StoreStartupCheck>();
			services.AddHostedService<StoreMaintenanceService>();
		}

		// No timeout on the client: an object transfer legitimately takes as long as the object is
		// large, and the request's own cancellation already covers a client that gives up.
		//
		// No cookie jar either. The factory pools one primary handler across every request, so a jar on
		// it was shared by the whole process: a session cookie upstream set for one user was sent on
		// every later upstream call, other users' and anonymous ones included (issue #118). Every
		// upstream call carries only its own client's credential, so the handler keeps no cookies, and a
		// Cookie header a relay forwards from the client still goes through as an ordinary header.
		// Redirects stay followed, as they were with the default handler; how a redirected call should
		// be handled is issue #152.
		services.AddHttpClient<IUpstreamClient, UpstreamClient>(UpstreamClient.HttpClientName, client =>
			client.Timeout = Timeout.InfiniteTimeSpan)
			.ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
			{
				UseCookies = false,
				AllowAutoRedirect = true,
			});

		return services;
	}

	private static void TryAddTimeProvider(this IServiceCollection services)
	{
		if (!services.Any(descriptor => descriptor.ServiceType == typeof(TimeProvider)))
		{
			services.AddSingleton(TimeProvider.System);
		}
	}

	private static void AddHostedService<THostedService>(this IServiceCollection services)
		where THostedService : class, Microsoft.Extensions.Hosting.IHostedService =>
		services.AddSingleton<Microsoft.Extensions.Hosting.IHostedService, THostedService>();

	/// <summary>The logging category ASP.NET Core writes "Request starting" and "Request finished" under.</summary>
	internal const string RequestLoggingCategory = "Microsoft.AspNetCore.Hosting.Diagnostics";

	/// <summary>
	/// Keeps ASP.NET Core's per-request log lines, which carry the full request URL, below the level
	/// that is written.
	/// </summary>
	/// <remarks>
	/// A transfer URL carries its token in the <c>t</c> query parameter, and that token alone is enough
	/// to download the object, or upload to upstream with the credential sealed in it, until it expires.
	/// The shipped appsettings.json lowers <c>Microsoft.AspNetCore</c> to Warning, but the tool reads it
	/// only from the working directory, so a tool run from anywhere else logged every token (issue #167).
	/// This is set in code so it holds whatever configuration is or isn't found. It is more specific
	/// than <c>Microsoft.AspNetCore</c> and registered after the host's configuration, so it wins over both.
	/// </remarks>
	/// <param name="services">The service collection.</param>
	internal static void KeepTransferTokensOutOfLogs(IServiceCollection services) =>
		services.AddLogging(logging => logging.AddFilter(RequestLoggingCategory, LogLevel.Warning));
}
