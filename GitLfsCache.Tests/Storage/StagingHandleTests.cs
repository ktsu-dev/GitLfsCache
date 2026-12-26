// Copyright (c) 2023-2026 ktsu-dev contributors

namespace ktsu.GitLfsCache.Tests.Storage;

using System.IO.Abstractions;
using ktsu.GitLfsCache.Storage;
using ktsu.Semantics.Paths;
using ktsu.Semantics.Strings;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Testably.Abstractions.Testing;

[TestClass]
public class StagingHandleTests
{
	[TestMethod]
	public async Task CloseAsync_ForcesTheDataToDiskBeforeTheFileCanBePublished()
	{
		// Publishing renames the staging file into place. Without forcing the data out first, a crash
		// or power loss soon after can leave the renamed file empty or truncated (ktsu-dev/GitLfsCache#165).
		using RecordingFileStream sink = new();
		MockFileSystem fileSystem = new();
		AbsoluteFilePath path = Path.Combine(Path.GetTempPath(), "staging.tmp").As<AbsoluteFilePath>();

		await using StagingHandle handle = new(fileSystem, path, sink);
		await handle.Stream.WriteAsync(new byte[] { 1, 2, 3 });

		await handle.CloseAsync(CancellationToken.None);

		Assert.IsTrue(sink.FlushedToDisk);
	}

	[TestMethod]
	public async Task CloseAsync_OnAPlainFileStream_LeavesTheWrittenBytesInTheFile()
	{
		string file = Path.Combine(Path.GetTempPath(), $"gitlfscache-staging-{Guid.NewGuid():N}.tmp");

		try
		{
			FileStream sink = new(file, FileMode.CreateNew, FileAccess.Write, FileShare.Read);

			await using (StagingHandle handle = new(new MockFileSystem(), file.As<AbsoluteFilePath>(), sink))
			{
				await handle.Stream.WriteAsync(new byte[] { 1, 2, 3 });
				await handle.CloseAsync(CancellationToken.None);
				handle.MarkPublished();
			}

			CollectionAssert.AreEqual(new byte[] { 1, 2, 3 }, await File.ReadAllBytesAsync(file));
		}
		finally
		{
			File.Delete(file);
		}
	}

	private sealed class RecordingFileStream() : FileSystemStream(new MemoryStream(), "staging.tmp", isAsync: false)
	{
		public bool FlushedToDisk { get; private set; }

		public override void Flush(bool flushToDisk)
		{
			FlushedToDisk |= flushToDisk;
			base.Flush(flushToDisk);
		}
	}
}
