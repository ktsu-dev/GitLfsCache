// Copyright (c) 2023-2026 ktsu-dev contributors

namespace ktsu.GitLfsCache.Endpoints;

using System.Diagnostics.CodeAnalysis;

/// <summary>
/// Splits a request path into the upstream key and the Git LFS endpoint it addresses.
/// </summary>
/// <remarks>
/// A repository path has variable depth (<c>owner/repo.git/info/lfs</c> against
/// <c>org/project/_git/repo/info/lfs</c>), and ASP.NET routing only allows a catch-all as the final
/// segment, so <c>{**repositoryPath}/objects/batch</c> is not a route it can express. One catch-all
/// route plus this parser handles it instead, which also makes the dispatch rules directly testable.
/// <para>
/// Anything not recognized becomes a relay rather than a failure. That is what lets a Git LFS feature
/// this proxy does not understand degrade to plain proxying.
/// </para>
/// </remarks>
public static class LfsRouteParser
{
	private const string ObjectsSegment = "objects";
	private const string BatchSegment = "batch";
	private const string VerifySegment = "verify";
	private const string LocksSegment = "locks";
	private const string UnlockSegment = "unlock";
	private const int OidLength = 64;

	/// <summary>
	/// Parses a request path.
	/// </summary>
	/// <param name="path">The request path, with or without a leading slash.</param>
	/// <param name="route">The parsed route, or null when there is no upstream segment at all.</param>
	/// <returns><see langword="true"/> when the path carries an upstream key.</returns>
	public static bool TryParse(string? path, [NotNullWhen(true)] out LfsRoute? route)
	{
		route = null;

		if (string.IsNullOrWhiteSpace(path))
		{
			return false;
		}

		// A backslash is refused for the same reason as the dot segments below. Uri treats '\' as '/'
		// in an http or https URL before it removes dot segments, so "owner\..\..\other" contains
		// no dot segment when split on '/' here, yet climbs above the base URL's prefix once Uri builds
		// it. Kestrel passes both a raw '\' and an encoded %5C through to Request.Path as a literal
		// backslash. No git or forge repository path contains one.
		if (path.Contains('\\', StringComparison.Ordinal))
		{
			return false;
		}

		// A '?' or '#' is refused too. Kestrel decodes %3F and %23 into Request.Path, and the allow-list
		// matches the whole path, but Uri reads the first '?' as the start of the query and the first '#'
		// as the start of the fragment while building the upstream URL. The allow-list would approve one
		// path and upstream would be asked about a shorter one (issue #90). No git or forge repository
		// path contains either character.
		if (path.AsSpan().IndexOfAny('?', '#') >= 0)
		{
			return false;
		}

		string[] segments = path.Split('/', StringSplitOptions.RemoveEmptyEntries);

		if (segments.Length == 0)
		{
			return false;
		}

		// A dot segment is refused rather than relayed. The upstream URL is built by joining this
		// path to the configured base URL and handing the result to Uri, which removes dot segments,
		// so a path containing them can climb above a base URL that carries a path prefix. That
		// prefix is a tenancy boundary for the documented Azure DevOps shape
		// (https://dev.azure.com/myorg), and no legitimate repository path contains a segment that
		// is "." or "..", because git cannot name one.
		//
		// That includes a percent-encoded one. Kestrel decodes the request path once, so a client
		// sending %252E%252E arrives here as %2E%2E, and Uri decodes that again before it removes dot
		// segments. Matching only the literal spelling let such a path pass the allow-list as
		// studio/%2E%2E/anyorg/repo.git and then reach anyorg/repo.git, or climb above the base URL's
		// prefix (issue #123).
		if (segments.Any(IsDotSegment))
		{
			return false;
		}

		string upstream = segments[0];
		string[] rest = segments[1..];
		string relayPath = string.Join('/', rest);

		route = Classify(upstream, rest, relayPath);
		return true;
	}

	private static LfsRoute Classify(string upstream, string[] rest, string relayPath)
	{
		// .../objects/batch
		if (rest.Length >= 2
			&& rest[^1] == BatchSegment
			&& rest[^2] == ObjectsSegment)
		{
			return new LfsRoute(
				LfsRouteKind.Batch,
				upstream,
				string.Join('/', rest[..^2]),
				Oid: null,
				relayPath);
		}

		// .../objects/{oid}/verify
		if (rest.Length >= 3
			&& rest[^1] == VerifySegment
			&& rest[^3] == ObjectsSegment
			&& IsOid(rest[^2]))
		{
			return new LfsRoute(
				LfsRouteKind.Verify,
				upstream,
				string.Join('/', rest[..^3]),
				rest[^2],
				relayPath);
		}

		// .../objects/{oid}
		if (rest.Length >= 2
			&& rest[^2] == ObjectsSegment
			&& IsOid(rest[^1]))
		{
			return new LfsRoute(
				LfsRouteKind.Transfer,
				upstream,
				string.Join('/', rest[..^2]),
				rest[^1],
				relayPath);
		}

		// .../locks/verify
		if (rest.Length >= 2
			&& rest[^1] == VerifySegment
			&& rest[^2] == LocksSegment)
		{
			return new LfsRoute(
				LfsRouteKind.LocksVerify,
				upstream,
				string.Join('/', rest[..^2]),
				Oid: null,
				relayPath);
		}

		// .../locks/batch
		if (rest.Length >= 2
			&& rest[^1] == BatchSegment
			&& rest[^2] == LocksSegment)
		{
			return new LfsRoute(
				LfsRouteKind.LocksBatch,
				upstream,
				string.Join('/', rest[..^2]),
				Oid: null,
				relayPath);
		}

		// .../locks/{id}/unlock. The id is opaque and forge-assigned, so unlike an object id there is
		// nothing to validate it against: any single segment in that position is one.
		if (rest.Length >= 3
			&& rest[^1] == UnlockSegment
			&& rest[^3] == LocksSegment)
		{
			return new LfsRoute(
				LfsRouteKind.LocksUnlock,
				upstream,
				string.Join('/', rest[..^3]),
				Oid: null,
				relayPath,
				rest[^2]);
		}

		// .../locks, which is the listing on GET and creation on POST. The parser sees no method, so
		// the two share a kind and the handler tells them apart.
		if (rest.Length >= 1 && rest[^1] == LocksSegment)
		{
			return new LfsRoute(
				LfsRouteKind.Locks,
				upstream,
				string.Join('/', rest[..^1]),
				Oid: null,
				relayPath);
		}

		return new LfsRoute(LfsRouteKind.Relay, upstream, string.Empty, Oid: null, relayPath);
	}

	/// <summary>
	/// Reports whether a segment is "." or "..", however many times it was percent-encoded.
	/// </summary>
	/// <remarks>
	/// Decoding repeats until nothing changes, rather than once to match what <see cref="Uri"/> does
	/// today, so the guard does not depend on how many decoding passes lie between here and the wire.
	/// Each pass that changes the text makes it shorter, so the loop ends.
	/// </remarks>
	private static bool IsDotSegment(string segment)
	{
		string decoded = segment;
		while (decoded.Contains('%', StringComparison.Ordinal))
		{
			string next = Uri.UnescapeDataString(decoded);
			if (next == decoded)
			{
				break;
			}

			decoded = next;
		}

		return decoded is "." or "..";
	}

	/// <summary>
	/// Reports whether a segment is exactly 64 lowercase hex characters.
	/// </summary>
	/// <remarks>
	/// Uppercase is rejected so one object never has two spellings, which would otherwise produce two
	/// store entries for identical bytes. Git LFS emits lowercase.
	/// </remarks>
	private static bool IsOid(string segment)
	{
		if (segment.Length != OidLength)
		{
			return false;
		}

		return segment.All(character => character is (>= '0' and <= '9') or (>= 'a' and <= 'f'));
	}
}
