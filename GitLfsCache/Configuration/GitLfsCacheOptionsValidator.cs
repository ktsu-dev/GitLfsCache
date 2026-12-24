// Copyright (c) 2023-2026 ktsu-dev contributors

namespace ktsu.GitLfsCache.Configuration;

using Microsoft.Extensions.Options;

/// <summary>
/// Validates <see cref="GitLfsCacheOptions"/> at startup.
/// </summary>
/// <remarks>
/// Every problem is collected rather than reported one at a time, because an operator fixing
/// configuration by trial and error across restarts is a poor use of their afternoon. Store
/// writability is checked separately, since touching the filesystem from an options validator runs
/// at an awkward point in the host lifetime.
/// </remarks>
public sealed class GitLfsCacheOptionsValidator : IValidateOptions<GitLfsCacheOptions>
{
	/// <summary>
	/// The exact decoded length a token key must have.
	/// </summary>
	public const int RequiredKeyLengthBytes = 32;

	/// <summary>
	/// The longest <see cref="LocksOptions.MaxThrottlePause"/> may be, well inside what Task.Delay can wait.
	/// </summary>
	public static readonly TimeSpan MaxThrottlePauseLimit = TimeSpan.FromDays(1);

	/// <summary>
	/// The longest <see cref="FetchOptions.FollowerTimeout"/> and <see cref="LocksOptions.RefreshTimeout"/>
	/// may be. Both are handed to <see cref="Task.WaitAsync(TimeSpan, CancellationToken)"/>, which throws
	/// for anything over about 49.7 days, so a longer value passed validation and then failed every
	/// request that had to wait (ktsu-dev/GitLfsCache#149). A day is already far longer than any fetch
	/// or listing walk should take.
	/// </summary>
	public static readonly TimeSpan MaxWaitTimeoutLimit = TimeSpan.FromDays(1);

	/// <summary>
	/// The longest <see cref="GitLfsCacheOptions.TokenLifetime"/>, <see cref="StoreOptions.StagingMaxAge"/>
	/// and <see cref="LocksOptions.AdmissionTtl"/> may be. Each is added to or subtracted from the current
	/// time, so a "never" value such as <see cref="TimeSpan.MaxValue"/> passed validation and then threw
	/// from that arithmetic: every batch returned 500, or the maintenance sweep faulted and stopped the
	/// host (ktsu-dev/GitLfsCache#153). A hundred years is far longer than any real use and far short of
	/// the roughly two thousand years left before <see cref="DateTimeOffset"/> overflows.
	/// </summary>
	public static readonly TimeSpan MaxLifetimeLimit = TimeSpan.FromDays(36_500);

	/// <summary>
	/// The longest <see cref="StoreOptions.MaintenanceInterval"/> may be: the longest period a
	/// <see cref="PeriodicTimer"/> accepts. A longer one made the maintenance service fault as it
	/// started, which stops the host (ktsu-dev/GitLfsCache#149).
	/// </summary>
	public static readonly TimeSpan MaxMaintenanceIntervalLimit = TimeSpan.FromMilliseconds(uint.MaxValue - 1);

	/// <inheritdoc />
	public ValidateOptionsResult Validate(string? name, GitLfsCacheOptions options)
	{
		Ensure.NotNull(options);

		List<string> failures = [];

		ValidateUpstreams(options, failures);
		ValidateTokens(options, failures);
		ValidateStore(options, failures);
		ValidateFetch(options.Fetch, failures);
		ValidateLocks(options.Locks, failures);

		return failures.Count == 0
			? ValidateOptionsResult.Success
			: ValidateOptionsResult.Fail(failures);
	}

	private static void ValidateUpstreams(GitLfsCacheOptions options, List<string> failures)
	{
		if (options.Upstreams.Count == 0)
		{
			failures.Add($"{GitLfsCacheOptions.SectionName}:Upstreams must contain at least one upstream.");
		}

		foreach ((string key, UpstreamOptions upstream) in options.Upstreams)
		{
			if (!IsAbsoluteHttpUrl(upstream.BaseUrl))
			{
				failures.Add(
					$"{GitLfsCacheOptions.SectionName}:Upstreams:{key}:BaseUrl must be an absolute http or https URL, but was '{upstream.BaseUrl}'.");
			}

			ValidateRepositories(key, upstream, failures);
		}

		if (options.PublicBaseUrl is not null && !IsAbsoluteHttpUrl(options.PublicBaseUrl))
		{
			failures.Add(
				$"{GitLfsCacheOptions.SectionName}:PublicBaseUrl must be an absolute http or https URL when set, but was '{options.PublicBaseUrl}'.");
		}
	}

	/// <summary>
	/// Requires each upstream to say which repository paths it may be used for.
	/// </summary>
	/// <remarks>
	/// Required rather than defaulting to everything, so that a proxy which caches whatever it is
	/// pointed at has to be asked for. The message names the wildcard, because an operator who does
	/// want every repository should be able to say so in one edit rather than go looking.
	/// </remarks>
	private static void ValidateRepositories(string key, UpstreamOptions upstream, List<string> failures)
	{
		if (upstream.Repositories.Count == 0)
		{
			failures.Add(
				$"{GitLfsCacheOptions.SectionName}:Upstreams:{key}:Repositories must contain at least one path pattern, for example 'studio/**'. Use '**' to allow every repository.");
			return;
		}

		for (int index = 0; index < upstream.Repositories.Count; index++)
		{
			if (string.IsNullOrWhiteSpace(upstream.Repositories[index]))
			{
				failures.Add(
					$"{GitLfsCacheOptions.SectionName}:Upstreams:{key}:Repositories[{index}] must not be empty.");
			}
		}
	}

	private static void ValidateTokens(GitLfsCacheOptions options, List<string> failures)
	{
		if (options.TokenKeys.Count == 0)
		{
			failures.Add(
				$"{GitLfsCacheOptions.SectionName}:TokenKeys must contain at least one base64 encoded {RequiredKeyLengthBytes} byte key.");
		}

		for (int index = 0; index < options.TokenKeys.Count; index++)
		{
			if (!TryDecodeKey(options.TokenKeys[index], out int length))
			{
				failures.Add($"{GitLfsCacheOptions.SectionName}:TokenKeys[{index}] is not valid base64.");
			}
			else if (length != RequiredKeyLengthBytes)
			{
				failures.Add(
					$"{GitLfsCacheOptions.SectionName}:TokenKeys[{index}] decodes to {length} bytes but must be {RequiredKeyLengthBytes} bytes.");
			}
		}

		if (options.TokenLifetime <= TimeSpan.Zero || options.TokenLifetime > MaxLifetimeLimit)
		{
			failures.Add($"{GitLfsCacheOptions.SectionName}:TokenLifetime must be greater than zero and at most {MaxLifetimeLimit}.");
		}
	}

	/// <summary>
	/// Validates the object store, or the absence of one.
	/// </summary>
	/// <remarks>
	/// A metadata-only deployment has no root, no budget and no sweep, so none of those settings are
	/// required or checked. What is required is that it has something left to do: relaying every route
	/// with nothing terminated is a proxy that only adds a hop.
	/// </remarks>
	private static void ValidateStore(GitLfsCacheOptions options, List<string> failures)
	{
		StoreOptions store = options.Store;

		if (!store.Enabled)
		{
			if (!options.Locks.Enabled)
			{
				failures.Add(
					$"{GitLfsCacheOptions.SectionName}:Store:Enabled and {GitLfsCacheOptions.SectionName}:Locks:Enabled are both false, which leaves nothing for this proxy to do but add a network hop. Enable one of them.");
			}

			return;
		}

		if (string.IsNullOrWhiteSpace(store.Root))
		{
			failures.Add($"{GitLfsCacheOptions.SectionName}:Store:Root must be set to an absolute directory path.");
		}
		else if (!Path.IsPathFullyQualified(store.Root))
		{
			// The store converts this to an AbsoluteDirectoryPath, which refuses a relative or
			// drive-less path. Catching it here turns a constructor exception into a startup message
			// that names the setting and shows the value.
			failures.Add(
				$"{GitLfsCacheOptions.SectionName}:Store:Root must be a fully qualified absolute path for this platform, but was '{store.Root}'.");
		}

		if (!SizeParser.TryParse(store.MaxSize, out long maxSizeBytes) || maxSizeBytes <= 0)
		{
			failures.Add(
				$"{GitLfsCacheOptions.SectionName}:Store:MaxSize must be a positive byte size such as 500GB or 500Gi, but was '{store.MaxSize}'.");
		}

		if (store.LowWaterMark is <= 0 or >= 1)
		{
			failures.Add(
				$"{GitLfsCacheOptions.SectionName}:Store:LowWaterMark must be greater than zero and less than one, but was {store.LowWaterMark}.");
		}

		if (store.StagingMaxAge <= TimeSpan.Zero || store.StagingMaxAge > MaxLifetimeLimit)
		{
			failures.Add($"{GitLfsCacheOptions.SectionName}:Store:StagingMaxAge must be greater than zero and at most {MaxLifetimeLimit}.");
		}

		if (store.MaintenanceInterval <= TimeSpan.Zero || store.MaintenanceInterval > MaxMaintenanceIntervalLimit)
		{
			failures.Add($"{GitLfsCacheOptions.SectionName}:Store:MaintenanceInterval must be greater than zero and at most {MaxMaintenanceIntervalLimit}.");
		}
	}

	private static void ValidateFetch(FetchOptions fetch, List<string> failures)
	{
		if (fetch.FollowerTimeout <= TimeSpan.Zero || fetch.FollowerTimeout > MaxWaitTimeoutLimit)
		{
			failures.Add($"{GitLfsCacheOptions.SectionName}:Fetch:FollowerTimeout must be greater than zero and at most {MaxWaitTimeoutLimit}.");
		}
	}

	private static void ValidateLocks(LocksOptions locks, List<string> failures)
	{
		if (locks.ListTtl <= TimeSpan.Zero)
		{
			failures.Add($"{GitLfsCacheOptions.SectionName}:Locks:ListTtl must be greater than zero.");
		}

		if (locks.AdmissionTtl <= TimeSpan.Zero || locks.AdmissionTtl > MaxLifetimeLimit)
		{
			failures.Add($"{GitLfsCacheOptions.SectionName}:Locks:AdmissionTtl must be greater than zero and at most {MaxLifetimeLimit}.");
		}

		// A listing older than the authorization proving it may be read would mean serving data that
		// outlives the only evidence the caller was ever allowed to see it.
		if (locks.ListTtl > locks.AdmissionTtl)
		{
			failures.Add(
				$"{GitLfsCacheOptions.SectionName}:Locks:ListTtl ({locks.ListTtl}) must not exceed Locks:AdmissionTtl ({locks.AdmissionTtl}), or a listing could outlive the authorization that permits reading it.");
		}

		if (locks.RefreshTimeout <= TimeSpan.Zero || locks.RefreshTimeout > MaxWaitTimeoutLimit)
		{
			failures.Add($"{GitLfsCacheOptions.SectionName}:Locks:RefreshTimeout must be greater than zero and at most {MaxWaitTimeoutLimit}.");
		}

		if (locks.MaxSnapshotLocks <= 0)
		{
			failures.Add($"{GitLfsCacheOptions.SectionName}:Locks:MaxSnapshotLocks must be greater than zero.");
		}

		if (locks.MaxSnapshots <= 0)
		{
			failures.Add($"{GitLfsCacheOptions.SectionName}:Locks:MaxSnapshots must be greater than zero.");
		}

		if (locks.MaxFanOutConcurrency <= 0)
		{
			failures.Add($"{GitLfsCacheOptions.SectionName}:Locks:MaxFanOutConcurrency must be greater than zero.");
		}

		if (locks.MaxFanOutPaths <= 0)
		{
			failures.Add($"{GitLfsCacheOptions.SectionName}:Locks:MaxFanOutPaths must be greater than zero.");
		}

		if (locks.MaxFanOutRetries < 0)
		{
			failures.Add($"{GitLfsCacheOptions.SectionName}:Locks:MaxFanOutRetries must not be negative.");
		}

		if (locks.MaxThrottlePause <= TimeSpan.Zero || locks.MaxThrottlePause > MaxThrottlePauseLimit)
		{
			failures.Add($"{GitLfsCacheOptions.SectionName}:Locks:MaxThrottlePause must be greater than zero and at most {MaxThrottlePauseLimit}.");
		}
	}

	/// <summary>
	/// Reports whether a bound URL is absolute and addressable over HTTP.
	/// </summary>
	/// <remarks>
	/// The configuration binder accepts almost any string as a relative URI, so a typo lands here as
	/// a relative value rather than failing during binding. That is deliberate: it means the
	/// operator gets this message, naming the setting, rather than a binder exception.
	/// </remarks>
	private static bool IsAbsoluteHttpUrl(Uri? candidate) =>
		candidate is not null
		&& candidate.IsAbsoluteUri
		&& (candidate.Scheme == Uri.UriSchemeHttp || candidate.Scheme == Uri.UriSchemeHttps);

	/// <summary>
	/// Decodes a candidate key to learn its length.
	/// </summary>
	/// <remarks>
	/// A key longer than the buffer reports as invalid base64 rather than reporting its length. That
	/// is acceptable: the message still refuses the key and names the setting it came from.
	/// </remarks>
	private static bool TryDecodeKey(string candidate, out int length)
	{
		length = 0;
		Span<byte> buffer = stackalloc byte[64];

		if (Convert.TryFromBase64String(candidate, buffer, out int written))
		{
			length = written;
			return true;
		}

		return false;
	}
}
