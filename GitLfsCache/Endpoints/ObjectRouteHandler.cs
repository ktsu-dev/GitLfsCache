// Copyright (c) 2023-2026 ktsu-dev contributors

namespace ktsu.GitLfsCache.Endpoints;

using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;
using ktsu.GitLfsCache.Batch;
using ktsu.GitLfsCache.Configuration;
using ktsu.GitLfsCache.Fetching;
using ktsu.GitLfsCache.Observability;
using ktsu.GitLfsCache.Storage;
using ktsu.GitLfsCache.Tokens;
using ktsu.GitLfsCache.Upstreams;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

/// <summary>
/// Handles the object routes: batch, transfer and verify.
/// </summary>
/// <remarks>
/// These three stay together because they genuinely share their front half — validate the transfer
/// token and decide whether the bytes come from the store or from upstream — which is the argument
/// the original single handler was built on. What they never shared was the lock subsystem, which now
/// lives in <see cref="LockRouteHandler"/>.
/// </remarks>
/// <param name="upstreamClient">Sends requests upstream.</param>
/// <param name="codec">Decodes transfer tokens.</param>
/// <param name="rewriter">Rewrites batch responses.</param>
/// <param name="store">The local object store.</param>
/// <param name="coalescer">Keeps concurrent misses to one upstream fetch.</param>
/// <param name="publicUrls">Resolves the base URL rewritten hrefs point at.</param>
/// <param name="metrics">Cache counters.</param>
/// <param name="options">The configured options.</param>
/// <param name="logger">Logger.</param>
internal sealed class ObjectRouteHandler(
	IUpstreamClient upstreamClient,
	IHrefTokenCodec codec,
	BatchRewriter rewriter,
	IObjectStore store,
	IFetchCoalescer coalescer,
	PublicUrlResolver publicUrls,
	CacheMetrics metrics,
	IOptions<GitLfsCacheOptions> options,
	ILogger<ObjectRouteHandler> logger)
{
	private const string OctetStream = "application/octet-stream";
	private const string TokenQueryParameter = "t";

	/// <summary>
	/// How many leaders a follower waits for before it fetches for itself, so a run of failing or
	/// stalled leaders cannot keep a request waiting indefinitely.
	/// </summary>
	private const int MaxFollowerAttempts = 3;

	/// <summary>
	/// Answers a Batch API call, rewriting the hrefs upstream returns to point back here.
	/// </summary>
	/// <param name="context">The request context.</param>
	/// <param name="route">The parsed route.</param>
	/// <param name="upstreamBase">The resolved upstream base URL.</param>
	/// <param name="cancellationToken">Cancels the call.</param>
	/// <returns>A task that completes when the response has been written.</returns>
	public async Task BatchAsync(
		HttpContext context,
		LfsRoute route,
		Uri upstreamBase,
		CancellationToken cancellationToken)
	{
		Ensure.NotNull(context);
		Ensure.NotNull(route);

		using HttpRequestMessage request = UpstreamRequests.BuildBatchRequest(
			upstreamBase,
			route.RepositoryPath,
			context.Request.Body,
			context.Request.Headers.Authorization.ToString());

		using HttpResponseMessage response = await upstreamClient
			.SendAsync(request, cancellationToken)
			.ConfigureAwait(false);

		// Upstream is the authority on access. A refusal is relayed exactly as it arrived, so the
		// client sees upstream's real answer rather than a proxy interpretation of it.
		if (!response.IsSuccessStatusCode)
		{
			await UpstreamRelay.CopyResponseAsync(response, context, cancellationToken).ConfigureAwait(false);
			return;
		}

		JsonNode? upstreamBody;
		JsonNode rewritten;

		Stream batchBody = await response.Content
			.ReadAsStreamAsync(cancellationToken)
			.ConfigureAwait(false);

		// A success status with a body this proxy cannot use (a sign-in page served with 200, or a
		// field of the wrong type) is upstream's failure, not the proxy's, so it is a 502 rather than
		// an unhandled exception and a 500 that points operators at the wrong component.
		try
		{
			await using (batchBody.ConfigureAwait(false))
			{
				upstreamBody = await JsonNode.ParseAsync(batchBody, cancellationToken: cancellationToken)
					.ConfigureAwait(false);
			}

			if (upstreamBody is null)
			{
				context.Response.StatusCode = StatusCodes.Status502BadGateway;
				return;
			}

			rewritten = rewriter.Rewrite(upstreamBody, new BatchRewriteContext
			{
				Upstream = route.Upstream,
				RepositoryPath = route.RepositoryPath,
				PublicBaseUrl = publicUrls.Resolve(context.Request),
			});
		}
		catch (System.Text.Json.JsonException)
		{
			context.Response.StatusCode = StatusCodes.Status502BadGateway;
			return;
		}

		context.Response.StatusCode = StatusCodes.Status200OK;
		context.Response.ContentType = UpstreamRequests.LfsMediaType;
		await context.Response
			.WriteAsync(ResponseJson.Write(rewritten), cancellationToken)
			.ConfigureAwait(false);
	}

	/// <summary>
	/// Opens the stored copy of an object, or returns null when there is none or it is damaged.
	/// </summary>
	/// <remarks>
	/// A copy whose length is not the size the token carries cannot be the object: a crash or power
	/// loss soon after a publish can leave the rename on disk without the data. It is discarded, so
	/// the request goes on as a miss and the fetch replaces it, rather than serving it as a hit, which
	/// would also refresh its access time and keep it from ever being evicted (ktsu-dev/GitLfsCache#165).
	/// </remarks>
	private Stream? OpenIntact(string upstream, HrefToken token, out long length)
	{
		Stream? cached = store.OpenRead(upstream, token.Oid, out length);

		if (cached is null || length == token.Size)
		{
			return cached;
		}

		cached.Dispose();
		EndpointLog.DamagedObjectDiscarded(logger, token.Oid, upstream, length, token.Size);
		store.TryDiscard(upstream, token.Oid);
		length = 0;
		return null;
	}

	/// <summary>
	/// Serves an object, from the store when it is there and from upstream when it is not.
	/// </summary>
	/// <param name="context">The request context.</param>
	/// <param name="route">The parsed route.</param>
	/// <param name="cancellationToken">Cancels the transfer.</param>
	/// <returns>A task that completes when the response has been written.</returns>
	public async Task DownloadAsync(HttpContext context, LfsRoute route, CancellationToken cancellationToken)
	{
		Ensure.NotNull(context);
		Ensure.NotNull(route);

		if (!TryGetToken(context, route, TokenAction.Download, out HrefToken? token))
		{
			return;
		}

		string range = context.Request.Headers.Range.ToString();

		Stream? cached = OpenIntact(route.Upstream, token, out long length);

		if (cached is not null)
		{
			await using (cached.ConfigureAwait(false))
			{
				store.Touch(route.Upstream, token.Oid);
				EndpointLog.ServedFromCache(logger, token.Oid, route.Upstream);

				await ServeHitAsync(context, cached, route.Upstream, length).ConfigureAwait(false);
			}

			return;
		}

		if (!string.IsNullOrEmpty(range))
		{
			// A partial response cannot be stored as a whole object, so the range is forwarded and the
			// result streamed straight through. Rare enough not to be worth partial-object bookkeeping.
			EndpointLog.RangeRequestNotStored(logger, token.Oid);
			await StreamFromUpstreamAsync(context, route, token, range, storeLocally: false, cancellationToken)
				.ConfigureAwait(false);
			return;
		}

		IFetchTicket ticket = coalescer.Acquire(route.Upstream, token.Oid);

		try
		{
			if (!ticket.IsLeader)
			{
				metrics.RecordCoalescedWait(route.Upstream);
			}

			// A follower released without the object, because the leader's client went away or the
			// leader stalled, queues again: one of the released followers becomes the new leader and
			// the rest wait for it, rather than every one of them fetching the same object at once.
			int attempt = 0;

			while (!ticket.IsLeader)
			{
				attempt++;
				EndpointLog.WaitingForLeader(logger, token.Oid, route.Upstream);

				bool published = await ticket
					.WaitForLeaderAsync(options.Value.Fetch.FollowerTimeout, cancellationToken)
					.ConfigureAwait(false);

				long nowLength = 0;
				Stream? nowCached = published
					? OpenIntact(route.Upstream, token, out nowLength)
					: null;

				if (nowCached is not null)
				{
					await using (nowCached.ConfigureAwait(false))
					{
						store.Touch(route.Upstream, token.Oid);
						await ServeHitAsync(context, nowCached, route.Upstream, nowLength).ConfigureAwait(false);
					}

					return;
				}

				EndpointLog.LeaderDidNotFinish(logger, token.Oid);

				if (attempt >= MaxFollowerAttempts)
				{
					break;
				}

				ticket.Dispose();
				ticket = coalescer.Acquire(route.Upstream, token.Oid);
			}

			bool stored = await StreamFromUpstreamAsync(
				context,
				route,
				token,
				range: null,
				storeLocally: true,
				cancellationToken).ConfigureAwait(false);

			if (ticket.IsLeader)
			{
				ticket.Complete(stored);
			}
		}
		finally
		{
			ticket.Dispose();
		}
	}

	/// <summary>
	/// Removes the server's request body size limit for this request.
	/// </summary>
	/// <remarks>
	/// LFS objects are routinely larger than Kestrel's default 30,000,000-byte limit, and a body the
	/// server refuses part way through surfaces as a 500 from the upstream relay rather than a 413.
	/// The limit is lifted here, in the library, so every host is covered, and only for an upload
	/// whose token has already been checked, so batch and lock bodies keep the server's bound.
	/// </remarks>
	/// <param name="context">The request context.</param>
	private static void LiftRequestBodyLimit(HttpContext context)
	{
		IHttpMaxRequestBodySizeFeature? limit = context.Features.Get<IHttpMaxRequestBodySizeFeature>();

		if (limit is { IsReadOnly: false })
		{
			limit.MaxRequestBodySize = null;
		}
	}

	/// <summary>
	/// Sends an upload upstream, keeping a copy on the way through.
	/// </summary>
	/// <param name="context">The request context.</param>
	/// <param name="route">The parsed route.</param>
	/// <param name="cancellationToken">Cancels the upload.</param>
	/// <returns>A task that completes when the response has been written.</returns>
	public async Task UploadAsync(HttpContext context, LfsRoute route, CancellationToken cancellationToken)
	{
		Ensure.NotNull(context);
		Ensure.NotNull(route);

		if (!TryGetToken(context, route, TokenAction.Upload, out HrefToken? token))
		{
			return;
		}

		LiftRequestBodyLimit(context);

		// Without a staging file the upload is still relayed, through a tee into nothing so the relayed
		// byte count is kept. Failing the push because the cache cannot take a copy would make the
		// cache the reason a push failed.
		StagingHandle? staging = TryOpenStaging(route.Upstream, token.Oid);

		try
		{
			ReadTeeStream teed = new(
				context.Request.Body,
				staging?.Stream ?? Stream.Null,
				failure => EndpointLog.StoreSinkFailed(logger, failure, token.Oid));

			await using ConfiguredAsyncDisposable teedDisposal = teed.ConfigureAwait(false);

			using HttpRequestMessage request = UpstreamRequests.BuildUploadRequest(
				token,
				teed,
				context.Request.ContentLength);

			using HttpResponseMessage response = await upstreamClient
				.SendAsync(request, cancellationToken)
				.ConfigureAwait(false);

			metrics.RecordUpload(route.Upstream, teed.BytesRead);

			// The object is published only after upstream accepts it. Caching an upload upstream
			// rejected would serve bytes no one can verify against the real remote.
			if (staging is not null && response.IsSuccessStatusCode && teed.SinkIsLive)
			{
				PublishOutcome outcome = await store
					.PublishAsync(staging, route.Upstream, token.Oid, cancellationToken)
					.ConfigureAwait(false);

				RecordPublish(route.Upstream, outcome);
			}

			await UpstreamRelay.CopyResponseAsync(response, context, cancellationToken).ConfigureAwait(false);
		}
		finally
		{
			if (staging is not null)
			{
				await staging.DisposeAsync().ConfigureAwait(false);
			}
		}
	}

	/// <summary>
	/// Passes an upload verification upstream, which is the authority on whether it succeeded.
	/// </summary>
	/// <param name="context">The request context.</param>
	/// <param name="route">The parsed route.</param>
	/// <param name="cancellationToken">Cancels the verification.</param>
	/// <returns>A task that completes when the response has been written.</returns>
	public async Task VerifyAsync(HttpContext context, LfsRoute route, CancellationToken cancellationToken)
	{
		Ensure.NotNull(context);
		Ensure.NotNull(route);

		if (!TryGetToken(context, route, TokenAction.Verify, out HrefToken? token))
		{
			return;
		}

		using HttpRequestMessage request = UpstreamRequests.BuildVerifyRequest(token, context.Request.Body);
		using HttpResponseMessage response = await upstreamClient
			.SendAsync(request, cancellationToken)
			.ConfigureAwait(false);

		await UpstreamRelay.CopyResponseAsync(response, context, cancellationToken).ConfigureAwait(false);
	}

	private async Task<bool> StreamFromUpstreamAsync(
		HttpContext context,
		LfsRoute route,
		HrefToken token,
		string? range,
		bool storeLocally,
		CancellationToken cancellationToken)
	{
		EndpointLog.FetchingUpstream(logger, token.Oid, route.Upstream);

		using HttpRequestMessage request = UpstreamRequests.BuildObjectRequest(token, range);
		using HttpResponseMessage response = await upstreamClient
			.SendAsync(request, cancellationToken)
			.ConfigureAwait(false);

		if (!response.IsSuccessStatusCode)
		{
			EndpointLog.UpstreamRefusedTransfer(logger, (int)response.StatusCode, token.Oid);
			await UpstreamRelay.CopyResponseAsync(response, context, cancellationToken).ConfigureAwait(false);
			return false;
		}

		CopyTransferHeaders(response, context);

		Stream upstreamBody = await response.Content
			.ReadAsStreamAsync(cancellationToken)
			.ConfigureAwait(false);

		await using ConfiguredAsyncDisposable upstreamBodyDisposal = upstreamBody.ConfigureAwait(false);

		// By now upstream's status and headers are already on the response, so a staging file that
		// cannot be opened has to fall back to relaying: throwing here would turn an object upstream
		// served into a 500.
		StagingHandle? staging = storeLocally ? TryOpenStaging(route.Upstream, token.Oid) : null;

		if (staging is null)
		{
			long streamed = await StreamTee
				.CopyAsync(upstreamBody, context.Response.Body, null, null, cancellationToken)
				.ConfigureAwait(false);

			metrics.RecordMiss(route.Upstream, streamed);
			return false;
		}

		await using (staging.ConfigureAwait(false))
		{
			long streamed = await StreamTee.CopyAsync(
				upstreamBody,
				context.Response.Body,
				staging.Stream,
				failure => EndpointLog.StoreSinkFailed(logger, failure, token.Oid),
				cancellationToken).ConfigureAwait(false);

			metrics.RecordMiss(route.Upstream, streamed);

			PublishOutcome outcome = await store
				.PublishAsync(staging, route.Upstream, token.Oid, cancellationToken)
				.ConfigureAwait(false);

			RecordPublish(route.Upstream, outcome);
			return outcome.IsStored();
		}
	}

	/// <summary>
	/// Opens a staging file, or reports why the transfer has to go uncached.
	/// </summary>
	/// <remarks>
	/// The startup probe only proves the store was writable when the process started. A permissions
	/// change, a read-only remount, inode exhaustion or a stray file where the staging directory
	/// belongs all appear later, and each one should cost a cold cache rather than a failed transfer.
	/// </remarks>
	/// <param name="upstream">The upstream key the object belongs to.</param>
	/// <param name="oid">The object id, for the log.</param>
	/// <returns>The open staging file, or null when one could not be opened.</returns>
	private StagingHandle? TryOpenStaging(string upstream, string oid)
	{
		try
		{
			return store.OpenStaging(upstream);
		}
		catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException)
		{
			EndpointLog.StagingUnavailable(logger, exception, oid, upstream);
			metrics.RecordStagingFailure(upstream);
			return null;
		}
	}

	private bool TryGetToken(
		HttpContext context,
		LfsRoute route,
		string expectedAction,
		[NotNullWhen(true)] out HrefToken? token)
	{
		token = null;
		string? encoded = context.Request.Query[TokenQueryParameter];

		if (!codec.TryDecode(encoded, out HrefToken? decoded, out string? failureReason))
		{
			metrics.RecordRejectedToken();
			EndpointLog.RejectedToken(logger, route.Oid ?? "(none)", failureReason ?? "unspecified");

			// No detail in the response: telling a caller which part of a token it got wrong only
			// helps a caller who is guessing.
			context.Response.StatusCode = StatusCodes.Status403Forbidden;
			return false;
		}

		if (decoded.Action != expectedAction)
		{
			metrics.RecordRejectedToken();
			EndpointLog.TokenActionMismatch(logger, decoded.Action, expectedAction);
			context.Response.StatusCode = StatusCodes.Status403Forbidden;
			return false;
		}

		// A token is bound to one object, so it cannot be replayed against a different path.
		if (decoded.Oid != route.Oid || decoded.Upstream != route.Upstream)
		{
			metrics.RecordRejectedToken();
			EndpointLog.RejectedToken(logger, route.Oid ?? "(none)", "token does not match the requested object");
			context.Response.StatusCode = StatusCodes.Status403Forbidden;
			return false;
		}

		token = decoded;
		return true;
	}

	// Only content that hashed to the wrong id is a verification failure. A short staging file or a
	// failed rename is the store failing to keep good bytes, usually a full or unwritable volume, and
	// counting it as a verification failure would send an operator looking for upstream corruption.
	private void RecordPublish(string upstream, PublishOutcome outcome)
	{
		switch (outcome)
		{
			case PublishOutcome.Published:
			case PublishOutcome.AlreadyPresent:
				metrics.RecordStored(upstream);
				break;
			case PublishOutcome.DigestMismatch:
				metrics.RecordVerificationFailure(upstream);
				break;
			case PublishOutcome.Incomplete:
			case PublishOutcome.StoreError:
			case PublishOutcome.InvalidKey:
			default:
				metrics.RecordStoreWriteFailure(upstream);
				break;
		}
	}

	// A hit is recorded once the response is chosen, so it counts what was sent rather than the whole
	// object: range processing answers a resumed download with 206 and only the requested bytes, and
	// an unsatisfiable range with 416 and none, which is not a hit at all.
	private async Task ServeHitAsync(HttpContext context, Stream cached, string upstream, long length)
	{
		try
		{
			await ServeFromStoreAsync(context, cached).ConfigureAwait(false);
		}
		finally
		{
			if (context.Response.StatusCode != StatusCodes.Status416RangeNotSatisfiable)
			{
				long served = context.Response.StatusCode == StatusCodes.Status206PartialContent
					&& context.Response.ContentLength is long partial
						? partial
						: length;

				metrics.RecordHit(upstream, served);
			}
		}
	}

	// ASP.NET Core's range processing answers a Range with 206 and Content-Range, an unsatisfiable
	// one with 416, and advertises Accept-Ranges: bytes. That is what lets git-lfs resume an
	// interrupted download of a cached object instead of starting it over.
	private static Task ServeFromStoreAsync(HttpContext context, Stream cached) =>
		Results.Stream(cached, OctetStream, enableRangeProcessing: true).ExecuteAsync(context);

	private static void CopyTransferHeaders(HttpResponseMessage response, HttpContext context)
	{
		context.Response.StatusCode = (int)response.StatusCode;
		context.Response.ContentType = response.Content.Headers.ContentType?.ToString() ?? OctetStream;

		if (response.Content.Headers.ContentLength is long length)
		{
			context.Response.ContentLength = length;
		}

		if (response.Content.Headers.ContentRange is not null)
		{
			context.Response.Headers.ContentRange = response.Content.Headers.ContentRange.ToString();
		}

		if (response.Headers.AcceptRanges.Count > 0)
		{
			context.Response.Headers.AcceptRanges = string.Join(", ", response.Headers.AcceptRanges);
		}
	}
}
