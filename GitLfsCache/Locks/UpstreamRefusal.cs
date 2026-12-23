// Copyright (c) 2023-2026 ktsu-dev contributors

namespace ktsu.GitLfsCache.Locks;

using System.Net;

/// <summary>
/// An upstream refusal, buffered so it can be handed to the client verbatim after the response that
/// carried it is gone.
/// </summary>
/// <remarks>
/// A refused listing walk is shared by single-flight and outlives the upstream response, so the
/// response itself cannot be kept. Its headers matter as much as its status: <c>Retry-After</c> is
/// what stops a client hammering a throttled forge, and <c>LFS-Authenticate</c> is what makes git-lfs
/// prompt for credentials. Refusal bodies are small error documents, so buffering them is cheap.
/// </remarks>
/// <param name="Status">Upstream's status.</param>
/// <param name="Headers">Upstream's response and content headers, in the order it sent them.</param>
/// <param name="Body">Upstream's body.</param>
public sealed record UpstreamRefusal(
	HttpStatusCode Status,
	IReadOnlyList<KeyValuePair<string, string[]>> Headers,
	ReadOnlyMemory<byte> Body)
{
	/// <summary>
	/// Buffers an upstream refusal.
	/// </summary>
	/// <param name="response">The upstream response.</param>
	/// <param name="cancellationToken">Cancels reading the body.</param>
	/// <returns>The buffered refusal.</returns>
	public static async Task<UpstreamRefusal> ReadAsync(HttpResponseMessage response, CancellationToken cancellationToken)
	{
		Ensure.NotNull(response);

		List<KeyValuePair<string, string[]>> headers = [];

		foreach ((string name, IEnumerable<string> values) in response.Headers)
		{
			headers.Add(new(name, [.. values]));
		}

		foreach ((string name, IEnumerable<string> values) in response.Content.Headers)
		{
			headers.Add(new(name, [.. values]));
		}

		byte[] body = await response.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);

		return new UpstreamRefusal(response.StatusCode, headers, body);
	}

	/// <summary>
	/// Rebuilds the refusal as a response, so it can be written by the same relay code as any other
	/// upstream answer.
	/// </summary>
	/// <returns>A new response carrying the refusal's status, headers and body.</returns>
	public HttpResponseMessage ToResponse()
	{
		HttpResponseMessage response = new(Status) { Content = new ReadOnlyMemoryContent(Body) };

		foreach ((string name, string[] values) in Headers)
		{
			if (!response.Headers.TryAddWithoutValidation(name, values))
			{
				response.Content.Headers.TryAddWithoutValidation(name, values);
			}
		}

		return response;
	}
}
