// Copyright (c) 2023-2026 ktsu-dev contributors

namespace ktsu.GitLfsCache.Storage;

/// <summary>
/// Reads a <see cref="PublishOutcome"/>.
/// </summary>
public static class PublishOutcomeExtensions
{
	/// <summary>Reports whether the object is in the store after the publish.</summary>
	/// <param name="outcome">The outcome.</param>
	/// <returns><see langword="true"/> for <see cref="PublishOutcome.Published"/> and <see cref="PublishOutcome.AlreadyPresent"/>.</returns>
	public static bool IsStored(this PublishOutcome outcome) =>
		outcome is PublishOutcome.Published or PublishOutcome.AlreadyPresent;
}
