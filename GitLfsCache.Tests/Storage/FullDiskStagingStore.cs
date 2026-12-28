// Copyright (c) 2023-2026 ktsu-dev contributors

namespace ktsu.GitLfsCache.Tests.Storage;

using System.IO.Abstractions;
using ktsu.GitLfsCache.Storage;
using ktsu.Semantics.Paths;
using ktsu.Semantics.Strings;

/// <summary>
/// A store that behaves exactly like the one it wraps except that every staging file accepts one
/// write and then fails the rest, the way a volume that fills part way through a transfer does.
/// </summary>
/// <remarks>
/// A real full drive in the mock file system fails the staging flush rather than a write, which is a
/// separate path. This one reaches the store's faulted-handle branch through the tee, as a write that
/// fails mid-transfer does.
/// </remarks>
/// <param name="inner">The store to delegate to.</param>
/// <param name="fileSystem">The file system the staging files are written to.</param>
/// <param name="stagingDirectory">Where the staging files are created.</param>
internal sealed class FullDiskStagingStore(IObjectStore inner, IFileSystem fileSystem, string stagingDirectory) : IObjectStore
{
	public long TotalBytes => inner.TotalBytes;

	public Stream? OpenRead(string upstream, string oid, out long length) => inner.OpenRead(upstream, oid, out length);

	public StagingHandle OpenStaging(string upstream)
	{
		fileSystem.Directory.CreateDirectory(stagingDirectory);
		string path = fileSystem.Path.Combine(stagingDirectory, $"{Guid.NewGuid():N}.tmp");
		Stream file = fileSystem.FileStream.New(path, FileMode.CreateNew, FileAccess.Write, FileShare.Read);
		return new StagingHandle(fileSystem, path.As<AbsoluteFilePath>(), new FailingWriteStream(file, allowedWrites: 1));
	}

	public Task<PublishOutcome> PublishAsync(StagingHandle handle, string upstream, string oid, CancellationToken cancellationToken) =>
		inner.PublishAsync(handle, upstream, oid, cancellationToken);

	public void Touch(string upstream, string oid) => inner.Touch(upstream, oid);

	public bool Exists(string upstream, string oid) => inner.Exists(upstream, oid);

	public IEnumerable<StoredObject> Enumerate() => inner.Enumerate();

	public IEnumerable<StagedFile> EnumerateStaging() => inner.EnumerateStaging();

	public bool TryDelete(StoredObject storedObject) => inner.TryDelete(storedObject);

	public bool TryDiscard(string upstream, string oid) => inner.TryDiscard(upstream, oid);

	public bool TryDeleteStaging(StagedFile staged) => inner.TryDeleteStaging(staged);

	public int RecomputeTotalBytes() => inner.RecomputeTotalBytes();
}
