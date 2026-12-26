// Copyright (c) 2023-2026 ktsu-dev contributors

namespace ktsu.GitLfsCache.Locks;

using System.Globalization;

/// <summary>
/// Identifies the lock listing of one repository.
/// </summary>
/// <remarks>
/// <paramref name="Ref"/> is part of the identity because the locking API's specification states the
/// <c>ref</c> property exists for authentication, which means two callers presenting different refs
/// may legitimately receive different answers from upstream. Sharing one entry between them would
/// serve one caller the other's view.
/// <para>
/// <paramref name="RepositoryPath"/> keeps the caller's spelling, because that is what the upstream
/// call is made with, but identity compares <see cref="CanonicalRepositoryPath"/>. The allow-list
/// admits any casing and forges resolve <c>Owner/Repo.git</c> and <c>owner/repo</c> to one repository,
/// so keying by the raw spelling gave each its own snapshot, and a lock taken through one stayed
/// missing from the other's listing for a whole <c>ListTtl</c> (ktsu-dev/GitLfsCache#158).
/// </para>
/// </remarks>
/// <param name="Upstream">The upstream key.</param>
/// <param name="RepositoryPath">The path between the upstream key and <c>/locks</c>.</param>
/// <param name="Ref">The ref the caller presented, or null when it presented none.</param>
public sealed record LockSnapshotKey(string Upstream, string RepositoryPath, string? Ref)
{
	private const string GitSuffix = ".GIT";
	private const string LfsSuffix = "/INFO/LFS";

	/// <summary>
	/// Gets the repository path in the form every spelling of the same repository shares.
	/// </summary>
	public string CanonicalRepositoryPath => Canonicalize(RepositoryPath);

	/// <summary>
	/// Folds a repository path to the form every spelling of the same repository shares: case-folded,
	/// with a trailing <c>.git</c> dropped from the repository's own segment.
	/// </summary>
	/// <param name="repositoryPath">The path as the client spelled it.</param>
	/// <returns>The canonical form, for comparison only; never send it upstream.</returns>
	public static string Canonicalize(string repositoryPath)
	{
		Ensure.NotNull(repositoryPath);

		string folded = repositoryPath.ToUpperInvariant();
		string lfs = string.Empty;

		if (folded.EndsWith(LfsSuffix, StringComparison.Ordinal))
		{
			lfs = LfsSuffix;
			folded = folded[..^LfsSuffix.Length];
		}

		if (folded.EndsWith(GitSuffix, StringComparison.Ordinal) && folded.Length > GitSuffix.Length)
		{
			folded = folded[..^GitSuffix.Length];
		}

		return folded + lfs;
	}

	/// <inheritdoc />
	public bool Equals(LockSnapshotKey? other) =>
		other is not null
		&& string.Equals(Upstream, other.Upstream, StringComparison.Ordinal)
		&& string.Equals(CanonicalRepositoryPath, other.CanonicalRepositoryPath, StringComparison.Ordinal)
		&& string.Equals(Ref, other.Ref, StringComparison.Ordinal);

	/// <inheritdoc />
	public override int GetHashCode() => HashCode.Combine(
		StringComparer.Ordinal.GetHashCode(Upstream),
		StringComparer.Ordinal.GetHashCode(CanonicalRepositoryPath),
		Ref is null ? 0 : StringComparer.Ordinal.GetHashCode(Ref));

	/// <summary>
	/// Renders this key for use as a single-flight key.
	/// </summary>
	/// <remarks>
	/// Newline separated because it cannot appear in an upstream key, a repository path, or a ref
	/// name, so no two different keys can render identically.
	/// </remarks>
	/// <returns>The key as one string.</returns>
	public string ToFlightKey() => string.Create(
		CultureInfo.InvariantCulture,
		$"{Upstream}\n{CanonicalRepositoryPath}\n{Ref}");
}
