// Copyright (c) 2023-2026 ktsu-dev contributors

namespace ktsu.GitLfsCache.Tool;

using System.CommandLine;
using System.Net;
using System.Security.Cryptography;
using ktsu.Essentials;
using ktsu.GitLfsCache.Configuration;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

/// <summary>
/// Entry point for the gitlfscache host.
/// </summary>
/// <remarks>
/// This same binary is the dotnet tool payload and the container entrypoint, so the two cannot drift.
/// The flags exist for the tool: nobody running this on their own machine should have to type
/// <c>--GitLfsCache:Store:Root=</c>. In a container every value normally arrives through environment
/// variables instead, so every flag is optional and only overrides what configuration already holds.
/// </remarks>
internal static class Program
{
	/// <summary>The configuration key the <c>--store</c> flag overrides.</summary>
	private const string StoreRootKey = "GitLfsCache:Store:Root";

	/// <summary>The configuration path of the token key list.</summary>
	internal const string TokenKeysPath = "GitLfsCache:TokenKeys";

	/// <summary>The configuration key the <c>--token-key</c> flag overrides.</summary>
	/// <remarks>
	/// Only the first entry is written, but the flag's source wins the whole list in
	/// <see cref="ResolveWholeList"/>, so the flag replaces every configured key rather than the first.
	/// </remarks>
	private const string TokenKeyKey = TokenKeysPath + ":0";

	/// <summary>The configuration key the <c>--port</c> flag overrides.</summary>
	internal const string HttpEndpointUrlKey = "Kestrel:Endpoints:Http:Url";

	/// <summary>The port listened on when neither <c>--port</c> nor configuration names an endpoint.</summary>
	internal const int DefaultPort = 8080;

	internal static async Task<int> Main(string[] args)
	{
		Option<int?> port = new("--port", "-p")
		{
			Description =
				"Port to listen on. Defaults to 8080 unless configuration already names an endpoint, urls or http_ports.",
		};

		Option<string?> store = new("--store", "-s")
		{
			Description = "Directory to cache objects in. Defaults to a per-user application data directory.",
		};

		Option<string?> maxSize = new("--max-size")
		{
			Description = "Cache byte budget, for example 500GB or 500Gi.",
		};

		Option<string?> tokenKey = new("--token-key")
		{
			Description =
				"Base64 encoded 32 byte key protecting rewritten transfer URLs. Generated for this run when omitted.",
		};

		Option<string?> configFile = new("--config", "-c")
		{
			Description =
				"Path to a JSON configuration file to load. Layered over any appsettings.json in the working directory, and still overridden by the flags below.",
		};

		Option<string?> publicBaseUrl = new("--public-base-url")
		{
			Description =
				"Externally reachable base URL to build transfer URLs from. Derived from each request when omitted.",
		};

		Option<string[]> upstreams = new("--upstream", "-u")
		{
			Description = "An upstream as name=url, for example github=https://github.com. Repeatable.",
			AllowMultipleArgumentsPerToken = false,
		};

		Option<string[]> allow = new("--allow", "-a")
		{
			Description =
				"A repository path pattern an upstream may serve, as name=pattern, for example github=studio/**. Repeatable. Required at least once per upstream.",
			AllowMultipleArgumentsPerToken = false,
		};

		RootCommand root = new("A caching reverse proxy for the Git LFS HTTP API.")
		{
			port,
			configFile,
			store,
			maxSize,
			tokenKey,
			publicBaseUrl,
			upstreams,
			allow,
		};

		root.SetAction(async (parseResult, cancellationToken) =>
		{
			Dictionary<string, string?> overrides = [];
			int? listenPort = parseResult.GetValue(port);
			string? configPath = null;

			// Checked here rather than left to Kestrel, which refuses the port only when it binds, with
			// a stack trace that names neither the flag nor the valid range.
			if (InvalidListenPortMessage(listenPort) is string invalidPort)
			{
				return await FailAsync(invalidPort).ConfigureAwait(false);
			}

			if (parseResult.GetValue(configFile) is string requestedConfig)
			{
				configPath = Path.GetFullPath(requestedConfig);

				// Checked here rather than left to the configuration provider, which throws a
				// FileNotFoundException with a stack trace. Someone who mistyped a path should get one
				// line naming the path they gave.
				if (!File.Exists(configPath))
				{
					return await FailAsync($"No configuration file at '{configPath}'.").ConfigureAwait(false);
				}
			}

			if (parseResult.GetValue(store) is string storeRoot)
			{
				overrides[StoreRootKey] = ResolveStoreRoot(storeRoot);
			}

			if (parseResult.GetValue(maxSize) is string budget)
			{
				overrides["GitLfsCache:Store:MaxSize"] = budget;
			}

			if (parseResult.GetValue(publicBaseUrl) is string baseUrl)
			{
				overrides["GitLfsCache:PublicBaseUrl"] = baseUrl;
			}

			if (parseResult.GetValue(tokenKey) is string key)
			{
				overrides[TokenKeyKey] = key;
			}

			if (!TryApplyUpstreams(parseResult.GetValue(upstreams), overrides, out string? invalidUpstream))
			{
				return await FailAsync(
					$"'{invalidUpstream}' is not a valid upstream. Use name=url, for example github=https://github.com.")
					.ConfigureAwait(false);
			}

			if (!TryParseAllows(
				parseResult.GetValue(allow),
				out Dictionary<string, List<string>> allowLists,
				out string? invalidAllow))
			{
				return await FailAsync(
					$"'{invalidAllow}' is not a valid allow entry. Use name=pattern, for example github=studio/**.")
					.ConfigureAwait(false);
			}

			return await RunAsync(overrides, allowLists, listenPort, configPath, cancellationToken)
				.ConfigureAwait(false);
		});

		return await root.Parse(args)
			.InvokeAsync(configuration: null, cancellationToken: CancellationToken.None)
			.ConfigureAwait(false);
	}

	/// <summary>The host setting that decides whether the default appsettings.json sources reload on change.</summary>
	internal const string ReloadConfigOnChangeKey = "hostBuilder:reloadConfigOnChange";

	/// <summary>
	/// The options the tool's host is built with.
	/// </summary>
	/// <remarks>
	/// The command line is parsed by System.CommandLine, not by the configuration provider, so the
	/// friendly flags above are not also read as configuration keys. The only argument the host sees is
	/// the one that turns off reloading appsettings.json on change. The content root is the working
	/// directory, and on Linux the watch behind that reload puts an inotify watch on every directory
	/// beneath it, whether or not appsettings.json exists. Run from a home directory, or with a store
	/// under the working directory, that used up the user's whole watch limit and broke file watching
	/// for everything else they ran (issue #166). The <c>--config</c> file is already loaded without
	/// reload, and nothing here needs configuration to change while the proxy runs.
	/// </remarks>
	/// <returns>The options for <see cref="WebApplication.CreateBuilder(WebApplicationOptions)"/>.</returns>
	internal static WebApplicationOptions HostOptions() => new()
	{
		Args = [$"--{ReloadConfigOnChangeKey}=false"],
		ApplicationName = "ktsu.GitLfsCache",
	};

	internal static async Task<int> RunAsync(
		Dictionary<string, string?> overrides,
		Dictionary<string, List<string>> allowLists,
		int? port,
		string? configPath,
		CancellationToken cancellationToken)
	{
		WebApplicationBuilder builder = WebApplication.CreateBuilder(HostOptions());

		// Added after the builder's own sources so an explicitly named file beats an appsettings.json
		// that happens to be in the working directory, and before ApplyDefaults, which reads
		// configuration to decide what still needs a default and would otherwise not see this file.
		if (configPath is not null)
		{
			builder.Configuration.AddJsonFile(configPath, optional: false, reloadOnChange: false);
		}

		ApplyDefaults(builder.Configuration, overrides);
		ApplyListenPort(builder.Configuration, overrides, port);
		builder.Configuration.AddInMemoryCollection(overrides);

		// Each list comes whole from one place: the --allow flags, else the highest-precedence source
		// that sets it. Binding alone would merge the lists by index across sources (#184).
		Dictionary<string, List<string>> resolvedAllowLists = ResolveAllowLists(builder.Configuration, allowLists);
		List<string>? resolvedTokenKeys = ResolveWholeList(builder.Configuration, TokenKeysPath);

		builder.Services.AddGitLfsCache(builder.Configuration);
		builder.Services.PostConfigure<GitLfsCacheOptions>(options =>
		{
			ReplaceAllowLists(options, resolvedAllowLists);
			ReplaceTokenKeys(options, resolvedTokenKeys);
		});

		// Behind an ingress the request the proxy sees is not the URL the client used, so the scheme
		// and host from the forwarded headers are what make derived transfer URLs correct. Without
		// KnownNetworks cleared the middleware ignores headers from a proxy it was not told about,
		// which inside a cluster is every proxy.
		builder.Services.Configure<ForwardedHeadersOptions>(options =>
		{
			options.ForwardedHeaders = ForwardedHeaders.XForwardedFor
				| ForwardedHeaders.XForwardedProto
				| ForwardedHeaders.XForwardedHost;
			options.KnownIPNetworks.Clear();
			options.KnownProxies.Clear();
		});

		WebApplication app = builder.Build();

		app.UseForwardedHeaders();
		app.MapGitLfsCache();

		await app.RunAsync(cancellationToken).ConfigureAwait(false);
		return 0;
	}

	/// <summary>
	/// Fills in the values a local run should not have to supply.
	/// </summary>
	/// <remarks>
	/// An ephemeral token key is generated when none is configured. That is correct for a single local
	/// process and wrong for anything else, so it warns: outstanding transfer URLs stop working when the
	/// process restarts, and a second replica cannot serve URLs the first one issued.
	/// </remarks>
	/// <summary>
	/// Writes one line to standard error and reports the exit code to return.
	/// </summary>
	/// <remarks>
	/// A helper only so the argument checks above read as a list of conditions rather than as five
	/// copies of the same three lines.
	/// </remarks>
	/// <param name="message">What was wrong with the arguments.</param>
	/// <returns>The failing exit code.</returns>
	private static async Task<int> FailAsync(string message)
	{
		await Console.Error.WriteLineAsync(message).ConfigureAwait(false);
		return 1;
	}

	/// <summary>
	/// Splits a repeatable <c>name=value</c> flag.
	/// </summary>
	/// <remarks>
	/// A separator at either end is refused rather than producing an empty name or an empty value,
	/// both of which would bind configuration that cannot work and fail later with a worse message.
	/// </remarks>
	/// <param name="entry">The flag value as typed.</param>
	/// <param name="name">The part before the separator.</param>
	/// <param name="value">The part after it.</param>
	/// <returns><see langword="true"/> when the entry had both halves.</returns>
	private static bool TrySplitPair(string entry, out string name, out string value)
	{
		name = string.Empty;
		value = string.Empty;

		int separator = entry.IndexOf('=', StringComparison.Ordinal);

		if (separator <= 0 || separator == entry.Length - 1)
		{
			return false;
		}

		name = entry[..separator];
		value = entry[(separator + 1)..];
		return true;
	}

	/// <summary>
	/// Binds every <c>--upstream</c> flag to configuration.
	/// </summary>
	/// <param name="entries">The flag values, or null when the flag was not given.</param>
	/// <param name="overrides">Configuration to add to.</param>
	/// <param name="invalid">The first entry that could not be read, when one could not.</param>
	/// <returns><see langword="true"/> when every entry was well formed.</returns>
	private static bool TryApplyUpstreams(
		string[]? entries,
		Dictionary<string, string?> overrides,
		out string? invalid)
	{
		invalid = null;

		foreach (string entry in entries ?? [])
		{
			if (!TrySplitPair(entry, out string name, out string url))
			{
				invalid = entry;
				return false;
			}

			overrides[$"GitLfsCache:Upstreams:{name}:BaseUrl"] = url;
		}

		return true;
	}

	/// <summary>
	/// Describes what is wrong with a <c>--port</c> value, or returns <see langword="null"/> when there is
	/// nothing wrong with it.
	/// </summary>
	/// <param name="port">The <c>--port</c> flag, or <see langword="null"/> when it was not given.</param>
	/// <returns>The one-line error to report, or <see langword="null"/> for an absent or valid port.</returns>
	internal static string? InvalidListenPortMessage(int? port) =>
		port is int requested and (< IPEndPoint.MinPort or > IPEndPoint.MaxPort)
			? $"--port must be between {IPEndPoint.MinPort} and {IPEndPoint.MaxPort}, but was {requested}."
			: null;

	/// <summary>
	/// Resolves the <c>--store</c> flag against the working directory.
	/// </summary>
	/// <remarks>
	/// The options validator requires a fully qualified root, which keeps configuration files and
	/// environment variables strict for container deployments. A relative directory is what someone
	/// running the tool locally types, though, so the flag resolves it the way <c>--config</c> does
	/// rather than letting startup fail with a validation stack trace.
	/// </remarks>
	/// <param name="storeRoot">The directory as given on the command line.</param>
	/// <returns>The fully qualified directory.</returns>
	internal static string ResolveStoreRoot(string storeRoot) => Path.GetFullPath(storeRoot);

	/// <summary>
	/// Groups every <c>--allow</c> flag by the upstream it names.
	/// </summary>
	/// <param name="entries">The flag values, or null when the flag was not given.</param>
	/// <param name="allowLists">The patterns given for each upstream, in the order they were typed.</param>
	/// <param name="invalid">The first entry that could not be read, when one could not.</param>
	/// <returns><see langword="true"/> when every entry was well formed.</returns>
	internal static bool TryParseAllows(
		string[]? entries,
		out Dictionary<string, List<string>> allowLists,
		out string? invalid)
	{
		invalid = null;
		allowLists = new(StringComparer.OrdinalIgnoreCase);

		foreach (string entry in entries ?? [])
		{
			if (!TrySplitPair(entry, out string name, out string pattern))
			{
				invalid = entry;
				return false;
			}

			if (!allowLists.TryGetValue(name, out List<string>? patterns))
			{
				patterns = [];
				allowLists[name] = patterns;
			}

			patterns.Add(pattern);
		}

		return true;
	}

	/// <summary>
	/// Works out each upstream's allow-list as one value, taken whole from the source that wins it.
	/// </summary>
	/// <remarks>
	/// Configuration merges arrays by index, so a <c>--config</c> file naming one pattern over an
	/// <c>appsettings.json</c> naming two would bind the file's pattern and the second one from
	/// <c>appsettings.json</c>, silently allowing what the operator left out of the file they passed
	/// (#184). Here the last source that sets the list supplies all of it, and an <c>--allow</c> flag
	/// for the upstream beats every source.
	/// </remarks>
	/// <param name="configuration">The configuration the options are bound from, with every source added.</param>
	/// <param name="flagAllowLists">The patterns given for each upstream with <c>--allow</c>.</param>
	/// <returns>Each upstream's resolved list, for <see cref="ReplaceAllowLists"/>.</returns>
	internal static Dictionary<string, List<string>> ResolveAllowLists(
		IConfigurationRoot configuration,
		IReadOnlyDictionary<string, List<string>> flagAllowLists)
	{
		Dictionary<string, List<string>> resolved = new(StringComparer.OrdinalIgnoreCase);
		string upstreamsPath = $"{GitLfsCacheOptions.SectionName}:Upstreams";

		foreach (IConfigurationSection upstream in configuration.GetSection(upstreamsPath).GetChildren())
		{
			if (ResolveWholeList(configuration, $"{upstreamsPath}:{upstream.Key}:Repositories") is List<string> patterns)
			{
				resolved[upstream.Key] = patterns;
			}
		}

		foreach ((string name, List<string> patterns) in flagAllowLists)
		{
			resolved[name] = patterns;
		}

		return resolved;
	}

	/// <summary>
	/// Reads a list as one value from the highest-precedence configuration source that sets it.
	/// </summary>
	/// <remarks>
	/// A later source otherwise overrides only the indexes it names, and every higher index from an
	/// earlier source survives, so a list could never be shortened: a retired token key or a wider
	/// allow-list pattern stayed in force with nothing at startup to say so (#184). A source that sets
	/// the list to <c>[]</c>, <c>null</c> or a single value stores it at the list's own key with no
	/// entries under it; it still wins the list rather than falling through to a source below.
	/// </remarks>
	/// <param name="configuration">The configuration, with every source added.</param>
	/// <param name="path">The list's configuration path.</param>
	/// <returns>The winning source's list, or <see langword="null"/> when no source sets it.</returns>
	internal static List<string>? ResolveWholeList(IConfigurationRoot configuration, string path)
	{
		Ensure.NotNull(configuration);
		Ensure.NotNull(path);

		foreach (IConfigurationProvider provider in configuration.Providers.Reverse())
		{
			List<string> indexes = [.. provider.GetChildKeys([], path).Distinct(StringComparer.OrdinalIgnoreCase)];
			if (indexes.Count == 0)
			{
				if (provider.TryGet(path, out string? value))
				{
					return string.IsNullOrEmpty(value) ? [] : [value];
				}

				continue;
			}

			// Array entries are keyed by their index; order them as the binder does, numerically.
			indexes.Sort(CompareIndexes);

			List<string> entries = [];
			foreach (string index in indexes)
			{
				if (provider.TryGet($"{path}:{index}", out string? entry) && entry is not null)
				{
					entries.Add(entry);
				}
			}

			return entries;
		}

		return null;
	}

	private static int CompareIndexes(string left, string right)
	{
		bool leftIsNumber = int.TryParse(left, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out int leftNumber);
		bool rightIsNumber = int.TryParse(right, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out int rightNumber);
		return (leftIsNumber, rightIsNumber) switch
		{
			(true, true) => leftNumber.CompareTo(rightNumber),
			(true, false) => -1,
			(false, true) => 1,
			_ => string.CompareOrdinal(left, right),
		};
	}

	/// <summary>
	/// Replaces the bound token keys with the list taken whole from the source that wins it.
	/// </summary>
	/// <param name="options">The options as bound from configuration.</param>
	/// <param name="tokenKeys">The resolved keys, or <see langword="null"/> when no source sets them.</param>
	internal static void ReplaceTokenKeys(GitLfsCacheOptions options, List<string>? tokenKeys)
	{
		Ensure.NotNull(options);

		if (tokenKeys is null)
		{
			return;
		}

		options.TokenKeys.Clear();
		foreach (string key in tokenKeys)
		{
			options.TokenKeys.Add(key);
		}
	}

	/// <summary>
	/// Makes each upstream named by <c>--allow</c> allow exactly the patterns given for it.
	/// </summary>
	/// <remarks>
	/// Not written as configuration keys like the other flags. Configuration merges arrays by index,
	/// so <c>Repositories:0</c> from the command line would replace only the first entry of a list from
	/// a file or the environment and leave the rest in force: a file allowing <c>studio/**</c> and
	/// <c>**</c> plus <c>--allow github=only/**</c> would still allow everything. Assigning the list
	/// after binding, as a post-configure step, is what makes the flag narrow the list rather than patch
	/// it. Upstreams no flag names keep the list configuration gave them.
	/// </remarks>
	/// <param name="options">The options as bound from configuration.</param>
	/// <param name="allowLists">The patterns given for each upstream.</param>
	internal static void ReplaceAllowLists(
		GitLfsCacheOptions options,
		IReadOnlyDictionary<string, List<string>> allowLists)
	{
		foreach ((string name, List<string> patterns) in allowLists)
		{
			if (!options.Upstreams.TryGetValue(name, out UpstreamOptions? upstream))
			{
				upstream = new UpstreamOptions();
				options.Upstreams[name] = upstream;
			}

			upstream.Repositories.Clear();

			foreach (string pattern in patterns)
			{
				upstream.Repositories.Add(pattern);
			}
		}
	}

	/// <summary>
	/// Points the HTTP endpoint at <paramref name="port"/> when the flag was given, or at
	/// <see cref="DefaultPort"/> when configuration names no endpoint of its own.
	/// </summary>
	/// <remarks>
	/// The endpoint used to be overwritten after every other source had been added, so a port or bind address
	/// set in appsettings, a <c>--config</c> file or <c>Kestrel__Endpoints__Http__Url</c> was ignored and the
	/// proxy always listened on every interface (issue #140).
	/// </remarks>
	/// <param name="configuration">Configuration from every source but the flags.</param>
	/// <param name="overrides">The flag overrides, layered over <paramref name="configuration"/>.</param>
	/// <param name="port">The <c>--port</c> flag, or <see langword="null"/> when it was not given.</param>
	[System.Diagnostics.CodeAnalysis.SuppressMessage(
		"Security",
		"S5332:Using clear-text protocols is security-sensitive",
		Justification = "These are the proxy's own listen addresses, not requests it makes. The default endpoint has always been plain HTTP; an HTTPS endpoint is configured through Kestrel:Endpoints, which this method leaves alone.")]
	internal static void ApplyListenPort(IConfiguration configuration, Dictionary<string, string?> overrides, int? port)
	{
		if (port is int requested)
		{
			overrides[HttpEndpointUrlKey] = $"http://*:{requested}";
			return;
		}

		bool hasEndpoint = configuration.GetSection("Kestrel:Endpoints").GetChildren().Any()
			|| !string.IsNullOrWhiteSpace(configuration["urls"])
			|| !string.IsNullOrWhiteSpace(configuration["http_ports"])
			|| !string.IsNullOrWhiteSpace(configuration["https_ports"]);

		if (!hasEndpoint)
		{
			overrides[HttpEndpointUrlKey] = $"http://*:{DefaultPort}";
		}
	}

	private static void ApplyDefaults(ConfigurationManager configuration, Dictionary<string, string?> overrides)
	{
		bool hasStore = overrides.ContainsKey("GitLfsCache:Store:Root")
			|| !string.IsNullOrWhiteSpace(configuration[StoreRootKey]);

		if (!hasStore)
		{
			overrides[StoreRootKey] =
				UserDirectories.GetApplicationDataDirectory("ktsu", "GitLfsCache");
		}

		bool hasKey = overrides.ContainsKey("GitLfsCache:TokenKeys:0")
			|| !string.IsNullOrWhiteSpace(configuration[TokenKeyKey]);

		if (!hasKey)
		{
			overrides[TokenKeyKey] = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));

			Console.Error.WriteLine(
				"warning: no --token-key given, so a key was generated for this run. Transfer URLs already "
				+ "handed out will stop working when this process restarts, and a second instance cannot "
				+ "serve them. Set a key explicitly for anything beyond a single local process.");
		}
	}
}
