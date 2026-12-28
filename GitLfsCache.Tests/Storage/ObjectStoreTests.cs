// Copyright (c) 2023-2026 ktsu-dev contributors

namespace ktsu.GitLfsCache.Tests.Storage;

using System.Security.Cryptography;
using System.Text;
using ktsu.GitLfsCache.Configuration;
using ktsu.GitLfsCache.Storage;
using ktsu.Semantics.Paths;
using ktsu.Semantics.Strings;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Testably.Abstractions.Testing;

[TestClass]
public class ObjectStoreTests
{
	private static readonly DateTimeOffset Now = new(2026, 8, 18, 12, 0, 0, TimeSpan.Zero);

	/// <summary>The event id <c>StoreLog.CouldNotPublishObject</c> logs under.</summary>
	private const int CouldNotPublishObject = 1002;

	/// <summary>
	/// An absolute root for whichever platform the suite runs on. AbsoluteDirectoryPath requires a
	/// fully qualified path, so a hard-coded POSIX root would be rejected on Windows.
	/// </summary>
	private static readonly string Root = Path.Combine(
		Path.GetPathRoot(Path.GetTempPath()) ?? Path.DirectorySeparatorChar.ToString(),
		"gitlfscache-tests");

	private static (ObjectStore Store, MockFileSystem FileSystem, FakeTimeProvider Time) Create(
		ILogger<ObjectStore>? logger = null)
	{
		MockFileSystem fileSystem = new();
		fileSystem.Directory.CreateDirectory(Root);

		GitLfsCacheOptions options = new()
		{
			Store = new StoreOptions { Root = Root, MaxSize = "1GB", LowWaterMark = 0.9 },
		};

		FakeTimeProvider time = new(Now);

		ObjectStore store = new(
			fileSystem,
			Options.Create(options),
			time,
			logger ?? NullLogger<ObjectStore>.Instance);

		return (store, fileSystem, time);
	}

	private static (byte[] Content, string Oid) Content(string text)
	{
		byte[] bytes = Encoding.UTF8.GetBytes(text);
		return (bytes, Convert.ToHexStringLower(SHA256.HashData(bytes)));
	}

	private static async Task<string> StoreAsync(ObjectStore store, string upstream, string text)
	{
		(byte[] content, string oid) = Content(text);

		StagingHandle handle = store.OpenStaging(upstream);
		await handle.Stream.WriteAsync(content, CancellationToken.None);
		PublishOutcome outcome = await store.PublishAsync(handle, upstream, oid, CancellationToken.None);

		Assert.AreEqual(PublishOutcome.Published, outcome, "Publishing a correctly hashed object should succeed.");
		return oid;
	}

	[TestMethod]
	public async Task PublishAsync_CorrectHash_MakesTheObjectReadable()
	{
		(ObjectStore store, _, _) = Create();
		(byte[] content, _) = Content("hello lfs");

		string oid = await StoreAsync(store, "github", "hello lfs");

		Stream? stream = store.OpenRead("github", oid, out long length);

		Assert.IsNotNull(stream);
		Assert.AreEqual(content.Length, length);

		await using (stream)
		{
			using MemoryStream read = new();
			await stream.CopyToAsync(read, CancellationToken.None);
			CollectionAssert.AreEqual(content, read.ToArray());
		}
	}

	[TestMethod]
	public async Task PublishAsync_UsesTwoLevelFanOutUnderTheUpstreamKey()
	{
		(ObjectStore store, MockFileSystem fileSystem, _) = Create();

		string oid = await StoreAsync(store, "github", "fan out");

		string expected = fileSystem.Path.Combine(Root, "github", "objects", oid[..2], oid[2..4], oid);

		Assert.IsTrue(fileSystem.File.Exists(expected), $"Expected the object at {expected}.");
	}

	[TestMethod]
	public async Task PublishAsync_HashMismatch_DiscardsStagingAndReturnsFalse()
	{
		(ObjectStore store, MockFileSystem fileSystem, _) = Create();
		const string wrongOid = "0000000000000000000000000000000000000000000000000000000000000000";

		StagingHandle handle = store.OpenStaging("github");
		string stagingPath = handle.Path;
		await handle.Stream.WriteAsync(Encoding.UTF8.GetBytes("not what the oid claims"), CancellationToken.None);

		PublishOutcome outcome = await store.PublishAsync(handle, "github", wrongOid, CancellationToken.None);

		Assert.AreEqual(PublishOutcome.DigestMismatch, outcome);
		Assert.IsFalse(store.Exists("github", wrongOid));
		Assert.IsFalse(fileSystem.File.Exists(stagingPath), "Staging must not survive a mismatch.");
	}

	[TestMethod]
	[DataRow(60_000, 0, DisplayName = "Single chunk, and it fails")]
	[DataRow(100_000, 1, DisplayName = "Two chunks, and the last one fails")]
	public async Task PublishAsync_StagingWriteFailedOnTheLastChunk_DoesNotPublish(int size, int allowedWrites)
	{
		(ObjectStore store, MockFileSystem fileSystem, _) = Create();
		byte[] content = new byte[size];

		for (int index = 0; index < size; index++)
		{
			content[index] = (byte)(index % 251);
		}

		string oid = Convert.ToHexStringLower(SHA256.HashData(content));

		// The failing write is the last one the tee makes, so nothing after it could make the digest
		// disagree with the oid. Only knowing that a write failed can stop the short file publishing.
		string stagingPath = fileSystem.Path.Combine(Root, "staging.tmp");
		Stream file = fileSystem.FileStream.New(stagingPath, FileMode.CreateNew, FileAccess.Write, FileShare.Read);
		await using StagingHandle handle = new(
			fileSystem,
			stagingPath.As<AbsoluteFilePath>(),
			new FailingWriteStream(file, allowedWrites));

		using MemoryStream source = new(content);
		using MemoryStream client = new();
		await StreamTee.CopyAsync(source, client, handle.Stream, null, CancellationToken.None);

		PublishOutcome outcome = await store.PublishAsync(handle, "github", oid, CancellationToken.None);

		CollectionAssert.AreEqual(content, client.ToArray(), "The client still gets every byte.");
		Assert.AreEqual(PublishOutcome.Incomplete, outcome, "A staging file that missed a write is incomplete and must not publish.");
		Assert.IsFalse(store.Exists("github", oid));
		Assert.IsFalse(fileSystem.File.Exists(stagingPath), "Staging must not survive a failed write.");
	}

	[TestMethod]
	public async Task PublishAsync_ObjectAlreadyPresent_SucceedsAndRemovesStaging()
	{
		(ObjectStore store, MockFileSystem fileSystem, _) = Create();
		string oid = await StoreAsync(store, "github", "duplicate");
		(byte[] content, _) = Content("duplicate");

		StagingHandle second = store.OpenStaging("github");
		string stagingPath = second.Path;
		await second.Stream.WriteAsync(content, CancellationToken.None);

		PublishOutcome outcome = await store.PublishAsync(second, "github", oid, CancellationToken.None);

		Assert.AreEqual(PublishOutcome.AlreadyPresent, outcome);
		Assert.IsFalse(fileSystem.File.Exists(stagingPath));
	}

	[TestMethod]
	public async Task PublishAsync_ObjectArrivesBetweenTheCheckAndTheMove_SucceedsWithoutReportingAFailure()
	{
		RecordingLogger logger = new();
		(ObjectStore store, MockFileSystem fileSystem, _) = Create(logger);
		(byte[] content, string oid) = Content("published twice at once");
		string destination = fileSystem.Path.Combine(Root, "github", "objects", oid[..2], oid[2..4], oid);

		StagingHandle handle = store.OpenStaging("github");
		string stagingPath = handle.Path;
		await handle.Stream.WriteAsync(content, CancellationToken.None);

		// Two uploads of one blob are not coordinated, so both can pass the exists check and then both
		// rename. Publishing the winner's copy from inside this one's rename puts the object in place
		// in exactly that window, which is what the loser of the real race finds.
		bool raced = false;
		fileSystem.Intercept.Event(
			_ =>
			{
				raced = true;
				fileSystem.File.WriteAllBytes(destination, content);
			},
			change => !raced
				&& change.ChangeType == WatcherChangeTypes.Renamed
				&& string.Equals(change.Path, fileSystem.Path.GetFullPath(destination), StringComparison.Ordinal));

		PublishOutcome outcome = await store.PublishAsync(handle, "github", oid, CancellationToken.None);

		Assert.IsTrue(raced, "The other publisher never ran, so the race was not reproduced.");
		Assert.AreEqual(PublishOutcome.AlreadyPresent, outcome, "Losing the race to a byte-identical object is not a publish failure.");
		Assert.IsTrue(store.Exists("github", oid));
		Assert.IsFalse(fileSystem.File.Exists(stagingPath), "Staging must not survive the race.");
		CollectionAssert.DoesNotContain(
			logger.Events,
			CouldNotPublishObject,
			"A duplicate publish must not be reported as a publish failure.");
	}

	[TestMethod]
	public async Task StagingHandle_DisposedWithoutPublishing_DeletesTheFile()
	{
		(ObjectStore store, MockFileSystem fileSystem, _) = Create();

		StagingHandle handle = store.OpenStaging("github");
		string path = handle.Path;
		await handle.Stream.WriteAsync(Encoding.UTF8.GetBytes("abandoned"), CancellationToken.None);
		await handle.DisposeAsync();

		Assert.IsFalse(fileSystem.File.Exists(path));
	}

	[TestMethod]
	public void TryOpenRead_MissingObject_ReturnsFalse()
	{
		(ObjectStore store, _, _) = Create();

		using Stream? stream = store.OpenRead("github", new string('a', 64), out long length);

		Assert.IsNull(stream);
		Assert.AreEqual(0L, length);
	}

	[TestMethod]
	public async Task Upstreams_AreNamespacedSeparately()
	{
		(ObjectStore store, _, _) = Create();

		string oid = await StoreAsync(store, "github", "shared bytes");

		Assert.IsTrue(store.Exists("github", oid));
		Assert.IsFalse(store.Exists("ado", oid), "Object trees must not be shared between upstreams.");
	}

	[TestMethod]
	[DataRow("../../etc/passwd")]
	[DataRow("abc")]
	[DataRow("")]
	[DataRow("ZZZZ111111111111111111111111111111111111111111111111111111111111")]
	[DataRow("9A1F2B3C4D5E6F708192A3B4C5D6E7F8091A2B3C4D5E6F708192A3B4C5D6E7F8")]
	public void TryOpenRead_MalformedOid_ReturnsFalse(string oid)
	{
		(ObjectStore store, _, _) = Create();

		using Stream? stream = store.OpenRead("github", oid, out long _);

		Assert.IsNull(stream);
	}

	[TestMethod]
	public void OpenStaging_EmptyUpstream_Throws()
	{
		(ObjectStore store, _, _) = Create();

		Assert.ThrowsExactly<ArgumentException>(() => store.OpenStaging(string.Empty));
	}

	[TestMethod]
	[DataRow("gitlab.com")]
	[DataRow("../escape")]
	[DataRow("with/slash")]
	[DataRow("with\\backslash")]
	[DataRow("..")]
	[DataRow("dé.example")]
	public async Task AnyNonEmptyUpstream_IsStoredInOneDirectoryUnderTheRootAndReadBack(string upstream)
	{
		(ObjectStore store, MockFileSystem fileSystem, _) = Create();

		string oid = await StoreAsync(store, upstream, $"stored under {upstream}");

		Assert.IsTrue(store.Exists(upstream, oid));
		using (Stream? read = store.OpenRead(upstream, oid, out _))
		{
			Assert.IsNotNull(read);
		}

		string directory = fileSystem.Directory.EnumerateDirectories(Root).Single();
		Assert.AreEqual(Root, fileSystem.Path.GetDirectoryName(directory), "The key must not name a directory outside the root.");
		Assert.AreEqual(ObjectStore.DirectoryNameFor(upstream), fileSystem.Path.GetFileName(directory));
		Assert.AreEqual(upstream, store.Enumerate().Single().Upstream);
	}

	[TestMethod]
	public void DirectoryNameFor_DottedKey_EscapesOnlyTheDot()
	{
		Assert.AreEqual("gitlab%2Ecom", ObjectStore.DirectoryNameFor("gitlab.com"));
	}

	[TestMethod]
	[DataRow("github")]
	[DataRow("My_Upstream-2")]
	public void DirectoryNameFor_PlainKey_IsTheKeyItself(string upstream)
	{
		// The layout a store written before escaping existed already has, so it stays readable.
		Assert.AreEqual(upstream, ObjectStore.DirectoryNameFor(upstream));
	}

	[TestMethod]
	public void DirectoryNameFor_KeysThatLookAlikeOnceEscaped_StayDistinct()
	{
		string[] keys = ["gitlab.com", "gitlab%2Ecom", "gitlab%252Ecom", "gitlab_com", "gitlab-com"];

		string[] names = [.. keys.Select(ObjectStore.DirectoryNameFor)];

		Assert.HasCount(keys.Length, names.Distinct(StringComparer.Ordinal).ToList());
		CollectionAssert.AreEqual(keys, names.Select(ObjectStore.UpstreamFor).ToArray());
	}

	[TestMethod]
	public async Task Touch_UpdatesLastAccessTime()
	{
		(ObjectStore store, _, FakeTimeProvider time) = Create();
		await StoreAsync(store, "github", "touch me");

		time.Advance(TimeSpan.FromHours(3));
		store.Touch("github", store.Enumerate().Single().Oid);

		StoredObject stored = store.Enumerate().Single();
		Assert.AreEqual(Now.AddHours(3).UtcDateTime, stored.LastAccessUtc.UtcDateTime);
	}

	[TestMethod]
	public void Touch_MissingObject_DoesNotThrow()
	{
		(ObjectStore store, _, _) = Create();

		store.Touch("github", new string('b', 64));
	}

	[TestMethod]
	public async Task Enumerate_ReturnsEveryStoredObjectAcrossUpstreams()
	{
		(ObjectStore store, _, _) = Create();
		await StoreAsync(store, "github", "one");
		await StoreAsync(store, "github", "two");
		await StoreAsync(store, "ado", "three");

		Assert.HasCount(3, store.Enumerate().ToList());
	}

	[TestMethod]
	public async Task Enumerate_ReportsSizeUpstreamAndOid()
	{
		(ObjectStore store, _, _) = Create();
		(byte[] content, _) = Content("measured");
		string oid = await StoreAsync(store, "github", "measured");

		StoredObject stored = store.Enumerate().Single();

		Assert.AreEqual(oid, stored.Oid);
		Assert.AreEqual("github", stored.Upstream);
		Assert.AreEqual(content.Length, stored.Size);
	}

	[TestMethod]
	public async Task Enumerate_IgnoresFilesThatAreNotNamedLikeAnObjectId()
	{
		(ObjectStore store, MockFileSystem fileSystem, _) = Create();
		await StoreAsync(store, "github", "real object");
		string strayDirectory = fileSystem.Path.Combine(Root, "github", "objects", "zz", "zz");
		fileSystem.Directory.CreateDirectory(strayDirectory);
		await fileSystem.File.WriteAllTextAsync(
			fileSystem.Path.Combine(strayDirectory, "notes.txt"),
			"dropped by hand",
			CancellationToken.None);

		Assert.HasCount(1, store.Enumerate().ToList());
	}

	[TestMethod]
	public async Task TotalBytes_TracksPublishAndDelete()
	{
		(ObjectStore store, _, _) = Create();
		(byte[] content, _) = Content("accounted for");

		await StoreAsync(store, "github", "accounted for");
		Assert.AreEqual(content.Length, store.TotalBytes);

		Assert.IsTrue(store.TryDelete(store.Enumerate().Single()));
		Assert.AreEqual(0L, store.TotalBytes);
	}

	[TestMethod]
	public async Task RecomputeTotalBytes_RebuildsTheCounterFromDisk()
	{
		(ObjectStore store, _, _) = Create();
		(byte[] content, _) = Content("rebuilt");
		await StoreAsync(store, "github", "rebuilt");

		store.RecomputeTotalBytes();

		Assert.AreEqual(content.Length, store.TotalBytes);
	}

	[TestMethod]
	public async Task EnumerateStaging_OrphanedFile_IsReportedAndCanBeDeleted()
	{
		(ObjectStore store, _, _) = Create();
		StagingHandle handle = store.OpenStaging("github");
		await handle.Stream.WriteAsync(Encoding.UTF8.GetBytes("orphan"), CancellationToken.None);

		// Close without publishing and without disposing, which is what a crashed write leaves
		// behind: a staging file on disk that no live request holds.
		await handle.CloseAsync(CancellationToken.None);

		StagedFile staged = store.EnumerateStaging().Single();

		// Creation time comes from the filesystem rather than the injected clock, because orphan
		// cleanup has to work across a restart where the process clock tells it nothing. So this
		// asserts the stamp is recent, not that it matches the fake clock.
		Assert.IsTrue(
			DateTimeOffset.UtcNow - staged.CreatedUtc < TimeSpan.FromMinutes(1),
			$"Expected a recent creation stamp but got {staged.CreatedUtc:O}.");
		Assert.IsTrue(store.TryDeleteStaging(staged));
		Assert.HasCount(0, store.EnumerateStaging().ToList());
	}

	[TestMethod]
	public async Task TryDeleteStaging_FileStillBeingWritten_DoesNotDeleteIt()
	{
		(ObjectStore store, _, _) = Create();
		StagingHandle handle = store.OpenStaging("github");

		await using (handle)
		{
			await handle.Stream.WriteAsync(Encoding.UTF8.GetBytes("in flight"), CancellationToken.None);

			StagedFile staged = store.EnumerateStaging().Single();

			// Cleanup must never pull a staging file out from under a transfer that is still writing
			// to it. Reporting false and retrying later is the correct outcome.
			Assert.IsFalse(store.TryDeleteStaging(staged));
		}
	}

	[TestMethod]
	public void EnumerateStaging_NoStoreYet_ReturnsNothing()
	{
		MockFileSystem fileSystem = new();
		GitLfsCacheOptions options = new() { Store = new StoreOptions { Root = Root, MaxSize = "1GB" } };
		ObjectStore store = new(
			fileSystem,
			Options.Create(options),
			new FakeTimeProvider(Now),
			NullLogger<ObjectStore>.Instance);

		Assert.HasCount(0, store.Enumerate().ToList());
		Assert.HasCount(0, store.EnumerateStaging().ToList());
	}

	/// <summary>
	/// Records the event ids the store logs, so a test can assert on what it did not report as well
	/// as on what it did.
	/// </summary>
	private sealed class RecordingLogger : ILogger<ObjectStore>
	{
		public List<int> Events { get; } = [];

		public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

		public bool IsEnabled(LogLevel logLevel) => true;

		public void Log<TState>(
			LogLevel logLevel,
			EventId eventId,
			TState state,
			Exception? exception,
			Func<TState, Exception?, string> formatter) => Events.Add(eventId.Id);
	}

	[TestMethod]
	public async Task TryDiscard_StoredObject_DeletesItAndReducesTheTotalByItsLengthOnDisk()
	{
		(ObjectStore store, MockFileSystem fileSystem, _) = Create();
		string oid = await StoreAsync(store, "github", "damaged after a crash");
		string path = store.Enumerate().Single().Path.ToString();

		// What a crash can leave behind, counted as the restart after it would count it.
		await fileSystem.File.WriteAllBytesAsync(path, new byte[3]);
		store.RecomputeTotalBytes();

		Assert.IsTrue(store.TryDiscard("github", oid));
		Assert.IsFalse(store.Exists("github", oid));
		Assert.AreEqual(0, store.TotalBytes);
	}

	[TestMethod]
	public void TryDiscard_ObjectNotStored_ReturnsFalse()
	{
		(ObjectStore store, _, _) = Create();
		(_, string oid) = Content("never stored");

		Assert.IsFalse(store.TryDiscard("github", oid));
		Assert.AreEqual(0, store.TotalBytes);
	}

	[TestMethod]
	[DataRow("", "0000000000000000000000000000000000000000000000000000000000000000", DisplayName = "No upstream")]
	[DataRow("github", "../escape", DisplayName = "Not an object id")]
	public void TryDiscard_InvalidIdentity_ReturnsFalse(string upstream, string oid)
	{
		(ObjectStore store, _, _) = Create();

		Assert.IsFalse(store.TryDiscard(upstream, oid));
	}

	[TestMethod]
	public void NullObjectStore_TryDiscard_HasNothingToDiscard()
	{
		(_, string oid) = Content("metadata only");

		Assert.IsFalse(new NullObjectStore().TryDiscard("github", oid));
	}
}
