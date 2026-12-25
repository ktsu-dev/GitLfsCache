// Copyright (c) 2023-2026 ktsu-dev contributors

namespace ktsu.GitLfsCache.Storage;

/// <summary>
/// What <see cref="IObjectStore.PublishAsync"/> did with a staging file.
/// </summary>
/// <remarks>
/// Only <see cref="DigestMismatch"/> says anything about the content. The other failures are the
/// store failing to keep bytes it was given, which is a disk problem, not an integrity one, and an
/// operator alerting on one must not be sent looking for the other.
/// </remarks>
public enum PublishOutcome
{
	/// <summary>The content hashed to its object id and is now in the store.</summary>
	Published,

	/// <summary>The content was verified, but another request had already published the same object.</summary>
	AlreadyPresent,

	/// <summary>The content did not hash to its object id, so it was discarded.</summary>
	DigestMismatch,

	/// <summary>A staging write failed, for example on a full disk, so the file is short and was discarded.</summary>
	Incomplete,

	/// <summary>The verified file could not be moved into place, or the store does not keep objects.</summary>
	StoreError,

	/// <summary>The upstream key or object id is not one the store can name, so nothing was attempted.</summary>
	InvalidKey,
}
