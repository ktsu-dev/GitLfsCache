// Copyright (c) 2023-2026 ktsu-dev contributors

namespace ktsu.GitLfsCache.Locks;

using System.Globalization;
using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using ktsu.GitLfsCache.Configuration;
using ktsu.GitLfsCache.Observability;
using ktsu.GitLfsCache.Upstreams;
using Microsoft.Extensions.Options;

/// <summary>
/// Issues the individual lock calls of a batched request, in parallel and under a limiter.
/// </summary>
/// <remarks>
/// This is a parallelizer, not a lock authority. Every item is one upstream call carrying the
/// caller's own Authorization header, and upstream grants or refuses each one under the caller's
/// identity exactly as it would have done had git-lfs issued them itself. The proxy decides only the
/// order and the concurrency.
/// <para>
/// The operation is not atomic and cannot be made atomic over an API with no transaction. A caller
/// that disconnects part way through leaves the locks already granted still granted. That is the same
/// property sequential locking has, made visible in a result array instead of hidden in an
/// interrupted loop.
/// </para>
/// </remarks>
/// <param name="upstreamClient">Sends requests upstream.</param>
/// <param name="limiter">Bounds how hard one upstream is pushed.</param>
/// <param name="snapshots">Resolves a path to a lock id when releasing by path.</param>
/// <param name="refresher">Refreshes a snapshot whose ids turned out to be stale.</param>
/// <param name="metrics">Cache counters.</param>
/// <param name="options">The configured options.</param>
/// <param name="timeProvider">Clock, used to turn a date-form Retry-After into a delay.</param>
public sealed class LockFanOut(
	IUpstreamClient upstreamClient,
	IUpstreamLimiter limiter,
	ILockSnapshotStore snapshots,
	ILockListRefresher refresher,
	CacheMetrics metrics,
	IOptions<GitLfsCacheOptions> options,
	TimeProvider timeProvider)
{
	/// <summary>
	/// Runs every item of a batched request.
	/// </summary>
	/// <param name="request">The parsed request.</param>
	/// <param name="key">The repository being operated on.</param>
	/// <param name="upstreamBase">The configured upstream base URL.</param>
	/// <param name="authorization">The caller's Authorization header.</param>
	/// <param name="cancellationToken">Cancellation token.</param>
	/// <returns>One result per item, in the order the client sent them.</returns>
	public async Task<JsonObject> ExecuteAsync(
		LockFanOutRequest request,
		LockSnapshotKey key,
		Uri upstreamBase,
		string? authorization,
		CancellationToken cancellationToken)
	{
		Ensure.NotNull(request);
		Ensure.NotNull(key);

		// Indexed so results can be written back in the order the client sent them, even though they
		// complete in whatever order upstream answers.
		JsonObject?[] results = new JsonObject?[request.Targets.Count];

		try
		{
			await Parallel.ForAsync(
				0,
				request.Targets.Count,
				new ParallelOptions
				{
					MaxDegreeOfParallelism = options.Value.Locks.MaxFanOutConcurrency,
					CancellationToken = cancellationToken,
				},
				async (index, token) =>
				{
					results[index] = await RunOneAsync(
						request,
						request.Targets[index],
						key,
						upstreamBase,
						authorization,
						token).ConfigureAwait(false);
				}).ConfigureAwait(false);
		}
		finally
		{
			// One lock changed means the listing is wrong, and a caller who just locked five hundred files
			// is about to look at them. In a finally because a caller who disconnects part way through
			// still leaves the locks already granted granted, and everyone else has to see them.
			if (results.Any(result => JsonValues.Bool(result?["ok"]) == true))
			{
				snapshots.Invalidate(key.Upstream, key.RepositoryPath);
			}
		}

		JsonArray array = [];

		foreach (JsonObject? result in results)
		{
			array.Add(result ?? Failure(null, null, HttpStatusCode.InternalServerError, "not attempted"));
		}

		return new JsonObject { ["results"] = array };
	}

	private static JsonObject Failure(string? path, string? id, HttpStatusCode status, string message)
	{
		JsonObject result = new()
		{
			["ok"] = false,
			["status"] = (int)status,
			["message"] = message,
		};

		if (path is not null)
		{
			result["path"] = path;
		}

		if (id is not null)
		{
			result["id"] = id;
		}

		return result;
	}

	/// <summary>
	/// The per-item answer for an upstream refusal, carrying upstream's own <c>lock</c> object when it
	/// sent one.
	/// </summary>
	/// <remarks>
	/// A create conflict answers 409 with the lock already held, and its owner is what tells the caller
	/// who to talk to. Dropping it would send the caller back to <c>GET locks?path=</c> for each conflict,
	/// putting back the round trips the fan-out exists to remove.
	/// </remarks>
	private static JsonObject Refusal(string? path, string? id, HttpStatusCode status, string body)
	{
		JsonObject result = Failure(path, id, status, Describe(body, status));

		if (LockOf(body) is JsonNode held)
		{
			result["lock"] = held;
		}

		return result;
	}

	private static JsonNode? LockOf(string body)
	{
		try
		{
			return JsonNode.Parse(body) is JsonObject parsed && parsed["lock"] is JsonObject held
				? held.DeepClone()
				: null;
		}
		catch (JsonException)
		{
			return null;
		}
	}

	private async Task<JsonObject> RunOneAsync(
		LockFanOutRequest request,
		LockFanOutTarget target,
		LockSnapshotKey key,
		Uri upstreamBase,
		string? authorization,
		CancellationToken cancellationToken)
	{
		string? id = target.Id;

		if (request.Operation == LockFanOutOperation.Unlock && id is null)
		{
			id = ResolveId(key, target.Path!);

			if (id is null)
			{
				// The snapshot may simply be older than the lock. One refresh, then one more look,
				// before telling the caller a lock they can see does not exist.
				try
				{
					await RefreshForResolutionAsync(key, upstreamBase, authorization, cancellationToken)
						.ConfigureAwait(false);
				}
				catch (Exception exception) when (IsTransportFailure(exception, cancellationToken))
				{
					return Unreachable(target.Path, null);
				}

				id = ResolveId(key, target.Path!);
			}

			if (id is null)
			{
				return Failure(target.Path, null, HttpStatusCode.NotFound, "no lock is held on that path");
			}
		}

		return await SendWithRetriesAsync(
			request,
			target,
			id,
			key,
			upstreamBase,
			authorization,
			cancellationToken).ConfigureAwait(false);
	}

	private async Task<JsonObject> SendWithRetriesAsync(
		LockFanOutRequest request,
		LockFanOutTarget target,
		string? id,
		LockSnapshotKey key,
		Uri upstreamBase,
		string? authorization,
		CancellationToken cancellationToken)
	{
		int attempts = options.Value.Locks.MaxFanOutRetries + 1;

		// What upstream last throttled with: 429, or 403 for a GitHub secondary rate limit.
		HttpStatusCode throttledWith = HttpStatusCode.TooManyRequests;

		for (int attempt = 0; attempt < attempts; attempt++)
		{
			metrics.RecordLockFanOutItem(key.Upstream);

			using IDisposable slot = await limiter
				.AcquireAsync(key.Upstream, cancellationToken)
				.ConfigureAwait(false);

			using HttpRequestMessage message = Build(request, target, id, key, upstreamBase, authorization);

			using HttpResponseMessage? response = await TrySendAsync(message, cancellationToken).ConfigureAwait(false);

			if (response is null)
			{
				// Not retried: the call may have reached upstream before the connection failed, and a
				// lock created that way would answer the retry with a conflict against the caller's own lock.
				return Unreachable(target.Path, id);
			}

			if (TryGetThrottle(response, timeProvider.GetUtcNow(), out TimeSpan retryAfter))
			{
				// The whole upstream pauses, not just this item. A forge that throttled one call is
				// describing its own state, and pushing the rest through would earn a longer ban.
				metrics.RecordLockFanOutThrottled(key.Upstream);
				throttledWith = response.StatusCode;
				TimeSpan ceiling = options.Value.Locks.MaxThrottlePause;

				if (retryAfter > ceiling)
				{
					// Waiting that long would hold this request, and every other one to this upstream,
					// far past any client's patience. Pause for the ceiling and answer this item now.
					limiter.Throttle(key.Upstream, ceiling);
					string? refusal = await TryReadAsync(response, cancellationToken).ConfigureAwait(false);
					return refusal is null
						? Unreachable(target.Path, id)
						: Refusal(target.Path, id, response.StatusCode, refusal);
				}

				limiter.Throttle(key.Upstream, retryAfter);
				continue;
			}

			string? body = await TryReadAsync(response, cancellationToken).ConfigureAwait(false);

			if (body is null)
			{
				// The answer was cut off, so whether upstream applied the change is unknown. Say so
				// rather than guess from a status line.
				return Unreachable(target.Path, id);
			}

			if (!response.IsSuccessStatusCode)
			{
				return Refusal(target.Path, id, response.StatusCode, body);
			}

			metrics.RecordLockFanOutSucceeded(key.Upstream);
			return Success(target.Path, id, body);
		}

		return Failure(
			target.Path,
			id,
			throttledWith,
			"upstream kept throttling this call");
	}

	/// <summary>
	/// Sends one call upstream, or returns null when upstream cannot be reached.
	/// </summary>
	private async Task<HttpResponseMessage?> TrySendAsync(HttpRequestMessage message, CancellationToken cancellationToken)
	{
		try
		{
			return await upstreamClient.SendAsync(message, cancellationToken).ConfigureAwait(false);
		}
		catch (Exception exception) when (IsTransportFailure(exception, cancellationToken))
		{
			return null;
		}
	}

	/// <summary>
	/// Reads a response body, or returns null when the connection fails part way through it.
	/// </summary>
	private static async Task<string?> TryReadAsync(HttpResponseMessage response, CancellationToken cancellationToken)
	{
		try
		{
			return await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
		}
		catch (Exception exception) when (IsTransportFailure(exception, cancellationToken))
		{
			return null;
		}
	}

	/// <summary>
	/// Reads whether an exception is upstream being unreachable, as opposed to the caller going away.
	/// </summary>
	/// <remarks>
	/// A cancellation is a transport failure only when the request's own token was not cancelled: that
	/// is an HttpClient timeout. A cancelled token is the client disconnecting, which must still stop
	/// the fan-out.
	/// </remarks>
	private static bool IsTransportFailure(Exception exception, CancellationToken cancellationToken) =>
		exception is HttpRequestException or IOException
		|| (exception is OperationCanceledException && !cancellationToken.IsCancellationRequested);

	/// <summary>
	/// The per-item answer for a call that never got a complete answer from upstream.
	/// </summary>
	/// <remarks>
	/// Reported per item rather than thrown, because one reset connection must not turn the whole
	/// fan-out into a 500 and discard the locks upstream already granted.
	/// </remarks>
	private static JsonObject Unreachable(string? path, string? id) =>
		Failure(path, id, HttpStatusCode.BadGateway, "upstream could not be reached");

	private static HttpRequestMessage Build(
		LockFanOutRequest request,
		LockFanOutTarget target,
		string? id,
		LockSnapshotKey key,
		Uri upstreamBase,
		string? authorization)
	{
		JsonObject body = [];

		if (request.Ref is string name)
		{
			body["ref"] = new JsonObject { ["name"] = name };
		}

		if (request.Operation == LockFanOutOperation.Lock)
		{
			body["path"] = target.Path;

			return UpstreamRequests.BuildLockCreateRequest(
				upstreamBase,
				key.RepositoryPath,
				body.ToJsonString(),
				authorization);
		}

		body["force"] = request.Force;

		return UpstreamRequests.BuildUnlockRequest(
			upstreamBase,
			key.RepositoryPath,
			id!,
			body.ToJsonString(),
			authorization);
	}

	private string? ResolveId(LockSnapshotKey key, string path)
	{
		LockSnapshot? snapshot = snapshots.Read(key);

		return snapshot?.Filter(path, id: null) is [LockEntry entry, ..]
			? entry.Id
			: null;
	}

	private async Task RefreshForResolutionAsync(
		LockSnapshotKey key,
		Uri upstreamBase,
		string? authorization,
		CancellationToken cancellationToken)
	{
		LockRefreshResult result = await refresher
			.RefreshAsync(key, upstreamBase, authorization, cancellationToken)
			.ConfigureAwait(false);

		if (result.Outcome == LockRefreshOutcome.Succeeded)
		{
			snapshots.Publish(key, result.Snapshot!);
		}
	}

	private static JsonObject Success(string? path, string? id, string body)
	{
		JsonObject result = new() { ["ok"] = true };

		if (path is not null)
		{
			result["path"] = path;
		}

		if (id is not null)
		{
			result["id"] = id;
		}

		// Upstream's own lock object is passed straight through, so a client learns the id, the owner
		// and anything else the forge reports without the proxy modelling it.
		try
		{
			if (JsonNode.Parse(body) is JsonObject parsed && parsed["lock"] is JsonNode held)
			{
				result["lock"] = held.DeepClone();
			}
		}
		catch (JsonException)
		{
			// A success with a body the proxy cannot read is still a success. Upstream said so.
		}

		return result;
	}

	private static string Describe(string body, HttpStatusCode status)
	{
		try
		{
			if (JsonNode.Parse(body) is JsonObject parsed
				&& JsonValues.String(parsed["message"]) is string message)
			{
				return message;
			}
		}
		catch (JsonException)
		{
			// Fall through to the status.
		}

		return status.ToString();
	}

	/// <summary>
	/// Reads whether an upstream answer is a throttle, and how long it asks the caller to wait.
	/// </summary>
	/// <param name="response">The upstream response.</param>
	/// <param name="now">The current time, against which a date-form Retry-After is measured.</param>
	/// <param name="retryAfter">The delay to pause for; zero for a date already past.</param>
	/// <returns>True if the response is a 429 or 403 carrying a usable Retry-After.</returns>
	internal static bool TryGetThrottle(HttpResponseMessage response, DateTimeOffset now, out TimeSpan retryAfter)
	{
		retryAfter = TimeSpan.Zero;

		// 403 as well as 429, because GitHub answers a secondary rate limit with 403 and a Retry-After
		// rather than with 429. Only when it carries the header: a plain 403 is a real refusal and
		// retrying it would be pointless.
		if (response.StatusCode is not (HttpStatusCode.TooManyRequests or HttpStatusCode.Forbidden))
		{
			return false;
		}

		if (response.Headers.RetryAfter?.Delta is TimeSpan delta)
		{
			retryAfter = delta;
			return true;
		}

		// RFC 9110 also allows an HTTP-date. A date already past still means "slow down": the call is
		// retried at once, but it goes through the limiter like any other throttle.
		if (response.Headers.RetryAfter?.Date is DateTimeOffset date)
		{
			retryAfter = date > now ? date - now : TimeSpan.Zero;
			return true;
		}

		if (response.Headers.TryGetValues("Retry-After", out IEnumerable<string>? values)
			&& int.TryParse(
				values.FirstOrDefault(),
				NumberStyles.None,
				CultureInfo.InvariantCulture,
				out int seconds))
		{
			retryAfter = TimeSpan.FromSeconds(seconds);
			return true;
		}

		return false;
	}
}
