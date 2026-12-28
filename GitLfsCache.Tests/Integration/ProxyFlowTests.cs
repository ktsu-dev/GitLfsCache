// Copyright (c) 2023-2026 ktsu-dev contributors

namespace ktsu.GitLfsCache.Tests.Integration;

using System.Diagnostics.Metrics;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using ktsu.GitLfsCache.Observability;
using ktsu.GitLfsCache.Storage;
using ktsu.GitLfsCache.Tests.Storage;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.VisualStudio.TestTools.UnitTesting;

[TestClass]
public class ProxyFlowTests
{
	private const string LfsPath = "/github/owner/repo.git/info/lfs";

	private static (byte[] Content, string Oid) Object(string text)
	{
		byte[] content = Encoding.UTF8.GetBytes(text);
		return (content, Convert.ToHexStringLower(SHA256.HashData(content)));
	}

	private static StringContent BatchRequest(string operation, string oid, long size) =>
		new(
			$$"""{"operation":"{{operation}}","transfers":["basic"],"objects":[{"oid":"{{oid}}","size":{{size}}}],"hash_algo":"sha256"}""",
			Encoding.UTF8,
			"application/vnd.git-lfs+json");

	private static async Task<JsonNode> PostBatchAsync(
		ProxyFixture fixture,
		string operation,
		string oid,
		long size,
		string? authorization = "Basic dXNlcjp0b2tlbg==",
		string lfsPath = LfsPath)
	{
		using HttpClient client = fixture.Client;

		using StringContent body = BatchRequest(operation, oid, size);

		using HttpRequestMessage request = new(HttpMethod.Post, $"{lfsPath}/objects/batch")
		{
			Content = body,
		};

		if (authorization is not null)
		{
			request.Headers.TryAddWithoutValidation("Authorization", authorization);
		}

		using HttpResponseMessage response = await client.SendAsync(request);

		Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
		return (await response.Content.ReadFromJsonAsync<JsonNode>())!;
	}

	private static string HrefOf(JsonNode batch, string action) =>
		batch["objects"]![0]!["actions"]![action]!["href"]!.GetValue<string>();

	/// <summary>Turns a rewritten absolute href into a relative URL the test client can request.</summary>
	private static string Relative(string href) => new Uri(href).PathAndQuery;

	[TestMethod]
	public async Task Batch_IsRelayedUpstreamWithTheClientCredential()
	{
		await using ProxyFixture fixture = await ProxyFixture.StartAsync();
		(byte[] content, string oid) = Object("relayed batch");
		fixture.Upstream.AddObject(oid, content);

		await PostBatchAsync(fixture, "download", oid, content.Length);

		StubUpstream.RecordedRequest batch = fixture.Upstream.Requests.Single();
		Assert.AreEqual("POST", batch.Method);
		Assert.EndsWith("/owner/repo.git/info/lfs/objects/batch", batch.Path);
		Assert.AreEqual("Basic dXNlcjp0b2tlbg==", batch.Authorization);
	}

	[TestMethod]
	public async Task Batch_RewritesTheHrefToPointAtTheProxyAndHidesTheUpstreamCredential()
	{
		await using ProxyFixture fixture = await ProxyFixture.StartAsync();
		(byte[] content, string oid) = Object("rewritten");
		fixture.Upstream.AddObject(oid, content);

		JsonNode batch = await PostBatchAsync(fixture, "download", oid, content.Length);

		Assert.StartsWith($"https://cache.example/github/owner/repo.git/info/lfs/objects/{oid}?t=", HrefOf(batch, "download"));
		Assert.DoesNotContain("upstream-download-secret", batch.ToJsonString());
		Assert.IsFalse(batch["objects"]![0]!["actions"]!["download"]!.AsObject().ContainsKey("header"));
	}

	[TestMethod]
	public async Task Batch_PreservesUpstreamPropertiesTheProxyDoesNotModel()
	{
		await using ProxyFixture fixture = await ProxyFixture.StartAsync();
		(byte[] content, string oid) = Object("preserved");
		fixture.Upstream.AddObject(oid, content);

		JsonNode batch = await PostBatchAsync(fixture, "download", oid, content.Length);

		Assert.AreEqual("sha256", batch["hash_algo"]!.GetValue<string>());
		Assert.IsTrue(batch["objects"]![0]!["authenticated"]!.GetValue<bool>());
	}

	[TestMethod]
	public async Task Batch_UpstreamRefusal_IsRelayedVerbatim()
	{
		await using ProxyFixture fixture = await ProxyFixture.StartAsync();
		fixture.Upstream.BatchStatus = HttpStatusCode.Forbidden;
		(byte[] content, string oid) = Object("denied");
		using HttpClient client = fixture.Client;

		using StringContent body = BatchRequest("download", oid, content.Length);

		using HttpResponseMessage response = await client.PostAsync($"{LfsPath}/objects/batch", body);

		// Upstream is the authority on access, so its answer reaches the client unchanged.
		Assert.AreEqual(HttpStatusCode.Forbidden, response.StatusCode);
		Assert.Contains("Repository not found", await response.Content.ReadAsStringAsync());
	}

	[TestMethod]
	[DataRow("<html><body>Sign in to continue</body></html>", "text/html")]
	[DataRow("""{"objects":[{"oid":"aa","size":"123","actions":{"download":{"href":"https://upstream.example/x"}}}]}""", "application/vnd.git-lfs+json")]
	[DataRow("""{"objects":[{"oid":"aa","size":1,"actions":{"download":{"href":"https://upstream.example/x","header":{"X-Count":1}}}}]}""", "application/vnd.git-lfs+json")]
	public async Task Batch_UpstreamSuccessThatCannotBeUsed_IsABadGateway(string upstreamBody, string mediaType)
	{
		// A sign-in or SSO page served with 200, or a field of the wrong type, is upstream's failure.
		// Answering 500 would point operators at the proxy instead.
		await using ProxyFixture fixture = await ProxyFixture.StartAsync();
		fixture.Upstream.BatchSuccessBody = (upstreamBody, mediaType);
		(byte[] content, string oid) = Object("behind a sign-in page");
		using HttpClient client = fixture.Client;

		using StringContent body = BatchRequest("download", oid, content.Length);

		using HttpResponseMessage response = await client.PostAsync($"{LfsPath}/objects/batch", body);

		Assert.AreEqual(HttpStatusCode.BadGateway, response.StatusCode);
	}

	[TestMethod]
	public async Task Download_ColdThenWarm_FetchesUpstreamOnceAndServesFromTheStore()
	{
		await using ProxyFixture fixture = await ProxyFixture.StartAsync();
		(byte[] content, string oid) = Object("clone me twice");
		fixture.Upstream.AddObject(oid, content);

		// First clone: batch, miss, fetch and store on the way through.
		JsonNode firstBatch = await PostBatchAsync(fixture, "download", oid, content.Length);
		using HttpClient client = fixture.Client;
		byte[] firstBody = await client.GetByteArrayAsync(Relative(HrefOf(firstBatch, "download")));

		CollectionAssert.AreEqual(content, firstBody);
		Assert.AreEqual(1, fixture.Upstream.FetchCount(oid));
		Assert.IsTrue(fixture.Store.Exists("github", oid));

		// Second clone: batch is still relayed, but the bytes now come from the store.
		JsonNode secondBatch = await PostBatchAsync(fixture, "download", oid, content.Length);
		byte[] secondBody = await client.GetByteArrayAsync(Relative(HrefOf(secondBatch, "download")));

		CollectionAssert.AreEqual(content, secondBody);
		Assert.AreEqual(1, fixture.Upstream.FetchCount(oid));
	}

	[TestMethod]
	[DataRow(0, DisplayName = "Emptied")]
	[DataRow(5, DisplayName = "Truncated")]
	public async Task Download_StoredObjectShorterThanItsSize_IsRefetchedAndRepairedInsteadOfServed(int keptBytes)
	{
		// What a crash or power loss can leave behind shortly after a publish: the rename survived but
		// the data did not. Serving it would fail every client that asks, for good, because each hit
		// refreshes its access time and keeps it from being evicted (ktsu-dev/GitLfsCache#165).
		await using ProxyFixture fixture = await ProxyFixture.StartAsync();
		(byte[] content, string oid) = Object("survives the crash only in name");
		fixture.Upstream.AddObject(oid, content);

		JsonNode firstBatch = await PostBatchAsync(fixture, "download", oid, content.Length);
		using HttpClient client = fixture.Client;
		await client.GetByteArrayAsync(Relative(HrefOf(firstBatch, "download")));

		string stored = fixture.Store.Enumerate().Single(entry => entry.Oid == oid).Path.ToString();
		await fixture.FileSystem.File.WriteAllBytesAsync(stored, content[..keptBytes]);

		// The restart after the crash recomputes the total from what is on disk.
		fixture.Store.RecomputeTotalBytes();

		JsonNode secondBatch = await PostBatchAsync(fixture, "download", oid, content.Length);
		byte[] body = await client.GetByteArrayAsync(Relative(HrefOf(secondBatch, "download")));

		CollectionAssert.AreEqual(content, body);
		Assert.AreEqual(2, fixture.Upstream.FetchCount(oid), "the damaged copy is a miss, not a hit");
		CollectionAssert.AreEqual(content, await fixture.FileSystem.File.ReadAllBytesAsync(stored), "the store holds the repaired object");
		Assert.AreEqual(content.Length, fixture.Store.TotalBytes);
	}

	[TestMethod]
	public async Task Download_UpstreamKeyCasingDiffers_SharesOneCacheUnderTheConfiguredKey()
	{
		await using ProxyFixture fixture = await ProxyFixture.StartAsync();
		(byte[] content, string oid) = Object("one object, two spellings");
		fixture.Upstream.AddObject(oid, content);
		using HttpClient client = fixture.Client;

		// The fixture configures the upstream as "github"; this client addresses it as "GitHub".
		JsonNode mixedCaseBatch = await PostBatchAsync(fixture, "download", oid, content.Length, lfsPath: "/GitHub/owner/repo.git/info/lfs");
		string mixedCaseHref = HrefOf(mixedCaseBatch, "download");
		CollectionAssert.AreEqual(content, await client.GetByteArrayAsync(Relative(mixedCaseHref)));

		JsonNode configuredBatch = await PostBatchAsync(fixture, "download", oid, content.Length);
		CollectionAssert.AreEqual(content, await client.GetByteArrayAsync(Relative(HrefOf(configuredBatch, "download"))));

		Assert.AreEqual(1, fixture.Upstream.FetchCount(oid), "The second spelling should be served from the first spelling's cache");
		Assert.StartsWith($"https://cache.example/github/owner/repo.git/info/lfs/objects/{oid}?t=", mixedCaseHref);
		Assert.IsTrue(fixture.Store.Exists("github", oid));
	}

	[TestMethod]
	public async Task Download_NeverShortCircuitsTheBatchCall()
	{
		await using ProxyFixture fixture = await ProxyFixture.StartAsync();
		(byte[] content, string oid) = Object("authorization matters");
		fixture.Upstream.AddObject(oid, content);

		JsonNode batch = await PostBatchAsync(fixture, "download", oid, content.Length);
		using HttpClient client = fixture.Client;
		await client.GetByteArrayAsync(Relative(HrefOf(batch, "download")));

		int batchCallsBefore = fixture.Upstream.Requests.Count(request => request.Path.EndsWith("batch", StringComparison.Ordinal));

		await PostBatchAsync(fixture, "download", oid, content.Length);

		int batchCallsAfter = fixture.Upstream.Requests.Count(request => request.Path.EndsWith("batch", StringComparison.Ordinal));

		// A cached object must not let a client skip upstream's access check.
		Assert.AreEqual(batchCallsBefore + 1, batchCallsAfter);
	}

	[TestMethod]
	public async Task Download_CorruptUpstreamContent_IsNeitherServedAsAHitNorStored()
	{
		await using ProxyFixture fixture = await ProxyFixture.StartAsync();
		(byte[] content, string oid) = Object("honest bytes");
		fixture.Upstream.AddObject(oid, content);
		fixture.Upstream.CorruptedContent = Encoding.UTF8.GetBytes("tampered bytes");

		JsonNode batch = await PostBatchAsync(fixture, "download", oid, content.Length);
		using HttpClient client = fixture.Client;
		using HttpResponseMessage response = await client.GetAsync(Relative(HrefOf(batch, "download")));

		Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
		Assert.IsFalse(
			fixture.Store.Exists("github", oid),
			"Content that did not hash to the object id must never enter the store.");
		Assert.AreEqual(1, fixture.Meters.Total("gitlfscache.verification_failures", "github"));
		Assert.AreEqual(0, fixture.Meters.Total("gitlfscache.store_write_failures", "github"));
	}

	[TestMethod]
	public async Task Download_StagingWriteFailsPartWay_IsAStoreWriteFailureNotAVerificationFailure()
	{
		await using ProxyFixture fixture = await ProxyFixture.StartAsync(
			configureServices: (services, fileSystem) =>
			{
				services.RemoveAll<IObjectStore>();
				services.AddSingleton<IObjectStore>(provider => new FullDiskStagingStore(
					ActivatorUtilities.CreateInstance<ObjectStore>(provider),
					fileSystem,
					Path.Combine(ProxyFixture.StoreRoot, "github", "staging")));
			});
		byte[] content = new byte[256 * 1024];
		new Random(125).NextBytes(content);
		string oid = Convert.ToHexStringLower(SHA256.HashData(content));
		fixture.Upstream.AddObject(oid, content);

		JsonNode batch = await PostBatchAsync(fixture, "download", oid, content.Length);
		using HttpClient client = fixture.Client;
		using HttpResponseMessage response = await client.GetAsync(Relative(HrefOf(batch, "download")));

		Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
		CollectionAssert.AreEqual(content, await response.Content.ReadAsByteArrayAsync(), "The client still gets every byte.");
		Assert.IsFalse(fixture.Store.Exists("github", oid));
		Assert.AreEqual(0, fixture.Meters.Total("gitlfscache.verification_failures", "github"), "A failed write says nothing about the content.");
		Assert.AreEqual(1, fixture.Meters.Total("gitlfscache.store_write_failures", "github"));
	}

	[TestMethod]
	public async Task Download_VerifiedObjectCannotBeMovedIntoPlace_IsAStoreWriteFailureNotAVerificationFailure()
	{
		await using ProxyFixture fixture = await ProxyFixture.StartAsync();
		(byte[] content, string oid) = Object("verified but homeless");
		fixture.Upstream.AddObject(oid, content);

		// A file where the object's fan-out directory belongs makes creating it throw an IOException.
		string fanOut = Path.Combine(ProxyFixture.StoreRoot, "github", "objects", oid[..2]);
		fixture.FileSystem.Directory.CreateDirectory(fanOut);
		await fixture.FileSystem.File.WriteAllTextAsync(Path.Combine(fanOut, oid[2..4]), "not a directory");

		JsonNode batch = await PostBatchAsync(fixture, "download", oid, content.Length);
		using HttpClient client = fixture.Client;
		using HttpResponseMessage response = await client.GetAsync(Relative(HrefOf(batch, "download")));

		Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
		CollectionAssert.AreEqual(content, await response.Content.ReadAsByteArrayAsync());
		Assert.IsFalse(fixture.Store.Exists("github", oid));
		Assert.AreEqual(0, fixture.Meters.Total("gitlfscache.verification_failures", "github"), "A failed rename says nothing about the content.");
		Assert.AreEqual(1, fixture.Meters.Total("gitlfscache.store_write_failures", "github"));
	}

	[TestMethod]
	public async Task Download_WithoutAToken_IsRefused()
	{
		await using ProxyFixture fixture = await ProxyFixture.StartAsync();
		(_, string oid) = Object("no token");
		using HttpClient client = fixture.Client;

		using HttpResponseMessage response = await client.GetAsync($"{LfsPath}/objects/{oid}");

		Assert.AreEqual(HttpStatusCode.Forbidden, response.StatusCode);
	}

	[TestMethod]
	public async Task Download_WithAForgedToken_IsRefused()
	{
		await using ProxyFixture fixture = await ProxyFixture.StartAsync();
		(_, string oid) = Object("forged");
		using HttpClient client = fixture.Client;

		using HttpResponseMessage response = await client.GetAsync(
			$"{LfsPath}/objects/{oid}?t=bm90LWEtcmVhbC10b2tlbg");

		Assert.AreEqual(HttpStatusCode.Forbidden, response.StatusCode);
	}

	[TestMethod]
	public async Task Download_TokenForADifferentObject_IsRefused()
	{
		await using ProxyFixture fixture = await ProxyFixture.StartAsync();
		(byte[] content, string oid) = Object("bound to one object");
		fixture.Upstream.AddObject(oid, content);
		JsonNode batch = await PostBatchAsync(fixture, "download", oid, content.Length);

		string token = new Uri(HrefOf(batch, "download")).Query;
		string otherOid = new('c', 64);
		using HttpClient client = fixture.Client;

		using HttpResponseMessage response = await client.GetAsync(
			$"{LfsPath}/objects/{otherOid}{token}");

		Assert.AreEqual(HttpStatusCode.Forbidden, response.StatusCode);
	}

	[TestMethod]
	public async Task Download_UploadTokenOnTheDownloadPath_IsRefused()
	{
		await using ProxyFixture fixture = await ProxyFixture.StartAsync();
		(byte[] content, string oid) = Object("wrong action");
		JsonNode batch = await PostBatchAsync(fixture, "upload", oid, content.Length);

		string uploadHref = Relative(HrefOf(batch, "upload"));
		using HttpClient client = fixture.Client;

		// Download and upload share a path and differ only by method, so the token names its action.
		using HttpResponseMessage response = await client.GetAsync(uploadHref);

		Assert.AreEqual(HttpStatusCode.Forbidden, response.StatusCode);
	}

	[TestMethod]
	public async Task Download_UnknownUpstream_IsNotFound()
	{
		await using ProxyFixture fixture = await ProxyFixture.StartAsync();
		using HttpClient client = fixture.Client;

		using StringContent body = BatchRequest("download", new string('d', 64), 10);

		using HttpResponseMessage response = await client.PostAsync(
			"/gitlab/owner/repo.git/info/lfs/objects/batch",
			body);

		Assert.AreEqual(HttpStatusCode.NotFound, response.StatusCode);
	}

	[TestMethod]
	public async Task Download_RangeRequestOnAMiss_IsStreamedWithoutStoring()
	{
		await using ProxyFixture fixture = await ProxyFixture.StartAsync();
		(byte[] content, string oid) = Object("range on a miss");
		fixture.Upstream.AddObject(oid, content);

		JsonNode batch = await PostBatchAsync(fixture, "download", oid, content.Length);
		using HttpClient client = fixture.Client;

		using HttpRequestMessage request = new(HttpMethod.Get, Relative(HrefOf(batch, "download")));
		request.Headers.Range = new System.Net.Http.Headers.RangeHeaderValue(0, 3);

		using HttpResponseMessage response = await client.SendAsync(request);

		Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
		Assert.IsFalse(
			fixture.Store.Exists("github", oid),
			"A partial response must never be published as a whole object.");
		Assert.AreEqual("bytes=0-3", fixture.Upstream.Requests.Last().Range);
	}

	/// <summary>Stores an object through a whole download, then returns a fresh download href for it.</summary>
	private static async Task<string> WarmAsync(ProxyFixture fixture, byte[] content, string oid)
	{
		fixture.Upstream.AddObject(oid, content);
		JsonNode coldBatch = await PostBatchAsync(fixture, "download", oid, content.Length);
		using HttpClient client = fixture.Client;
		await client.GetByteArrayAsync(Relative(HrefOf(coldBatch, "download")));
		Assert.IsTrue(fixture.Store.Exists("github", oid));

		JsonNode warmBatch = await PostBatchAsync(fixture, "download", oid, content.Length);
		return Relative(HrefOf(warmBatch, "download"));
	}

	[TestMethod]
	[DataRow(10L, 19L, 10, 10, DisplayName = "Closed range")]
	[DataRow(null, 5L, 31, 5, DisplayName = "Suffix range")]
	[DataRow(30L, null, 30, 6, DisplayName = "Open range")]
	public async Task Download_RangeRequestOnAHit_ReturnsPartialContentFromTheStore(
		long? from,
		long? to,
		int expectedStart,
		int expectedLength)
	{
		await using ProxyFixture fixture = await ProxyFixture.StartAsync();
		(byte[] content, string oid) = Object("0123456789abcdefghijklmnopqrstuvwxyz");
		string href = await WarmAsync(fixture, content, oid);
		using HttpClient client = fixture.Client;

		using HttpRequestMessage request = new(HttpMethod.Get, href);
		request.Headers.Range = new System.Net.Http.Headers.RangeHeaderValue(from, to);

		using HttpResponseMessage response = await client.SendAsync(request);

		Assert.AreEqual(HttpStatusCode.PartialContent, response.StatusCode);
		CollectionAssert.AreEqual(
			content.Skip(expectedStart).Take(expectedLength).ToArray(),
			await response.Content.ReadAsByteArrayAsync());
		Assert.AreEqual(
			$"bytes {expectedStart}-{expectedStart + expectedLength - 1}/{content.Length}",
			response.Content.Headers.ContentRange?.ToString());
		Assert.AreEqual(1, fixture.Upstream.FetchCount(oid), "A ranged hit must be served from the store");
	}

	[TestMethod]
	public async Task Download_UnsatisfiableRangeOnAHit_Returns416()
	{
		await using ProxyFixture fixture = await ProxyFixture.StartAsync();
		(byte[] content, string oid) = Object("too short for that range");
		string href = await WarmAsync(fixture, content, oid);
		using HttpClient client = fixture.Client;

		using HttpRequestMessage request = new(HttpMethod.Get, href);
		request.Headers.Range = new System.Net.Http.Headers.RangeHeaderValue(1000, 2000);

		using HttpResponseMessage response = await client.SendAsync(request);

		Assert.AreEqual(HttpStatusCode.RequestedRangeNotSatisfiable, response.StatusCode);
		Assert.AreEqual($"bytes */{content.Length}", response.Content.Headers.ContentRange?.ToString());
	}

	[TestMethod]
	public async Task Download_RangeRequestOnAHit_CountsOnlyTheBytesSent()
	{
		await using ProxyFixture fixture = await ProxyFixture.StartAsync();
		(byte[] content, string oid) = Object("0123456789abcdefghijklmnopqrstuvwxyz");
		string href = await WarmAsync(fixture, content, oid);
		using HttpClient client = fixture.Client;

		using HttpRequestMessage request = new(HttpMethod.Get, href);
		request.Headers.Range = new System.Net.Http.Headers.RangeHeaderValue(30, null);

		using HttpResponseMessage response = await client.SendAsync(request);
		byte[] body = await response.Content.ReadAsByteArrayAsync();

		Assert.AreEqual(HttpStatusCode.PartialContent, response.StatusCode);
		Assert.AreEqual(6, body.Length);
		Assert.AreEqual(1, fixture.Meters.Count("gitlfscache.hits", "github"));
		Assert.AreEqual(6, fixture.Meters.Total("gitlfscache.cache_bytes_served", "github"), "A resumed download sends only the rest of the object");
	}

	[TestMethod]
	public async Task Download_UnsatisfiableRangeOnAHit_IsNotCountedAsAHit()
	{
		await using ProxyFixture fixture = await ProxyFixture.StartAsync();
		(byte[] content, string oid) = Object("too short for that range");
		string href = await WarmAsync(fixture, content, oid);
		using HttpClient client = fixture.Client;

		using HttpRequestMessage request = new(HttpMethod.Get, href);
		request.Headers.Range = new System.Net.Http.Headers.RangeHeaderValue(1000, 2000);

		using HttpResponseMessage response = await client.SendAsync(request);

		Assert.AreEqual(HttpStatusCode.RequestedRangeNotSatisfiable, response.StatusCode);
		Assert.AreEqual(0, fixture.Meters.Count("gitlfscache.hits", "github"));
		Assert.AreEqual(0, fixture.Meters.Total("gitlfscache.cache_bytes_served", "github"));
	}

	[TestMethod]
	public async Task Download_HitWithoutARange_CountsTheWholeObject()
	{
		await using ProxyFixture fixture = await ProxyFixture.StartAsync();
		(byte[] content, string oid) = Object("whole object please");
		string href = await WarmAsync(fixture, content, oid);
		using HttpClient client = fixture.Client;

		using HttpResponseMessage response = await client.GetAsync(href);
		_ = await response.Content.ReadAsByteArrayAsync();

		Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
		Assert.AreEqual(1, fixture.Meters.Count("gitlfscache.hits", "github"));
		Assert.AreEqual(content.Length, fixture.Meters.Total("gitlfscache.cache_bytes_served", "github"));
	}

	[TestMethod]
	public async Task Download_HitWithoutARange_ReturnsTheWholeObjectAndAdvertisesRanges()
	{
		await using ProxyFixture fixture = await ProxyFixture.StartAsync();
		(byte[] content, string oid) = Object("whole object please");
		string href = await WarmAsync(fixture, content, oid);
		using HttpClient client = fixture.Client;

		using HttpResponseMessage response = await client.GetAsync(href);

		Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
		CollectionAssert.AreEqual(content, await response.Content.ReadAsByteArrayAsync());
		Assert.AreEqual(content.Length, response.Content.Headers.ContentLength);
		Assert.AreEqual("application/octet-stream", response.Content.Headers.ContentType?.MediaType);
		CollectionAssert.Contains(response.Headers.AcceptRanges.ToList(), "bytes");
	}

	[TestMethod]
	public async Task Download_ObjectUpstreamDoesNotHave_ReportsTheErrorPerObject()
	{
		await using ProxyFixture fixture = await ProxyFixture.StartAsync();
		string missing = new('e', 64);

		JsonNode batch = await PostBatchAsync(fixture, "download", missing, 10);
		JsonNode entry = batch["objects"]![0]!;

		Assert.AreEqual(404, entry["error"]!["code"]!.GetValue<int>());
		Assert.IsFalse(entry.AsObject().ContainsKey("actions"));
	}

	[TestMethod]
	public async Task Upload_IsRelayedUpstreamAndStoredOnTheWayThrough()
	{
		await using ProxyFixture fixture = await ProxyFixture.StartAsync();
		(byte[] content, string oid) = Object("pushed object");

		JsonNode batch = await PostBatchAsync(fixture, "upload", oid, content.Length);
		using HttpClient client = fixture.Client;

		using ByteArrayContent body = new(content);

		using HttpResponseMessage response = await client.PutAsync(Relative(HrefOf(batch, "upload")), body);

		Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
		CollectionAssert.AreEqual(content, fixture.Upstream.Uploaded[oid]);
		Assert.IsTrue(fixture.Store.Exists("github", oid), "A pushed object should be cached for the next fetch.");
	}

	[TestMethod]
	public async Task DottedUpstreamKey_DownloadsAndUploadsAreStored()
	{
		const string dottedPath = "/gitlab.com/owner/repo.git/info/lfs";
		await using ProxyFixture fixture = await ProxyFixture.StartAsync(new(StringComparer.Ordinal)
		{
			["GitLfsCache:Upstreams:gitlab.com:BaseUrl"] = "https://upstream.example",
			["GitLfsCache:Upstreams:gitlab.com:Repositories:0"] = "**",
		});
		using HttpClient client = fixture.Client;

		(byte[] downloaded, string downloadOid) = Object("fetched through a dotted upstream");
		fixture.Upstream.AddObject(downloadOid, downloaded);
		JsonNode downloadBatch = await PostBatchAsync(fixture, "download", downloadOid, downloaded.Length, lfsPath: dottedPath);

		using HttpResponseMessage download = await client.GetAsync(Relative(HrefOf(downloadBatch, "download")));

		Assert.AreEqual(HttpStatusCode.OK, download.StatusCode);
		CollectionAssert.AreEqual(downloaded, await download.Content.ReadAsByteArrayAsync());
		Assert.IsTrue(fixture.Store.Exists("gitlab.com", downloadOid));

		(byte[] uploaded, string uploadOid) = Object("pushed through a dotted upstream");
		JsonNode uploadBatch = await PostBatchAsync(fixture, "upload", uploadOid, uploaded.Length, lfsPath: dottedPath);
		using ByteArrayContent body = new(uploaded);

		using HttpResponseMessage upload = await client.PutAsync(Relative(HrefOf(uploadBatch, "upload")), body);

		Assert.AreEqual(HttpStatusCode.OK, upload.StatusCode);
		CollectionAssert.AreEqual(uploaded, fixture.Upstream.Uploaded[uploadOid]);
		Assert.IsTrue(fixture.Store.Exists("gitlab.com", uploadOid));
	}

	/// <summary>
	/// Stands in for Kestrel's body size limit, which <see cref="Microsoft.AspNetCore.TestHost.TestServer"/> does not enforce.
	/// </summary>
	private sealed class BodySizeLimit : IHttpMaxRequestBodySizeFeature
	{
		public bool IsReadOnly => false;

		public long? MaxRequestBodySize { get; set; } = 30_000_000;
	}

	[TestMethod]
	public async Task Upload_LiftsTheServersRequestBodyLimit()
	{
		await using ProxyFixture fixture = await ProxyFixture.StartAsync();
		(byte[] content, string oid) = Object("pushed past the server's default body limit");
		BodySizeLimit limit = new();

		JsonNode batch = await PostBatchAsync(fixture, "upload", oid, content.Length);
		Uri href = new(HrefOf(batch, "upload"));

		HttpContext context = await fixture.Server.SendAsync(context =>
		{
			context.Features.Set<IHttpMaxRequestBodySizeFeature>(limit);
			context.Request.Method = HttpMethods.Put;
			context.Request.Path = href.AbsolutePath;
			context.Request.QueryString = new QueryString(href.Query);
			context.Request.Body = new MemoryStream(content);
			context.Request.ContentLength = content.Length;
		});

		Assert.AreEqual(StatusCodes.Status200OK, context.Response.StatusCode);
		Assert.IsNull(limit.MaxRequestBodySize, "An LFS object routinely exceeds Kestrel's 30,000,000-byte default.");
		CollectionAssert.AreEqual(content, fixture.Upstream.Uploaded[oid]);
	}

	[TestMethod]
	public async Task Batch_KeepsTheServersRequestBodyLimit()
	{
		await using ProxyFixture fixture = await ProxyFixture.StartAsync();
		(byte[] content, string oid) = Object("only the transfer route is unbounded");
		BodySizeLimit limit = new();
		using StringContent request = BatchRequest("upload", oid, content.Length);
		byte[] body = await request.ReadAsByteArrayAsync();

		HttpContext context = await fixture.Server.SendAsync(context =>
		{
			context.Features.Set<IHttpMaxRequestBodySizeFeature>(limit);
			context.Request.Method = HttpMethods.Post;
			context.Request.Path = $"{LfsPath}/objects/batch";
			context.Request.Headers.Authorization = "Basic dXNlcjp0b2tlbg==";
			context.Request.ContentType = "application/vnd.git-lfs+json";
			context.Request.Body = new MemoryStream(body);
			context.Request.ContentLength = body.Length;
		});

		Assert.AreEqual(StatusCodes.Status200OK, context.Response.StatusCode);
		Assert.AreEqual(30_000_000, limit.MaxRequestBodySize);
	}

	/// <summary>
	/// Puts a file where the upstream's staging directory belongs, so no staging file can be opened.
	/// </summary>
	/// <remarks>
	/// Stands in for every way the store can stop accepting writes after the startup probe passed:
	/// a permissions change, a read-only remount, inode exhaustion.
	/// </remarks>
	private static void BlockStaging(ProxyFixture fixture)
	{
		string upstreamDirectory = Path.Combine(ProxyFixture.StoreRoot, "github");
		fixture.FileSystem.Directory.CreateDirectory(upstreamDirectory);
		fixture.FileSystem.File.WriteAllText(Path.Combine(upstreamDirectory, "staging"), "not a directory");
	}

	/// <summary>Counts <c>gitlfscache.staging_failures</c> recorded while the listener is alive.</summary>
	private sealed class StagingFailureCounter : IDisposable
	{
		private readonly MeterListener _listener = new();
		private long _count;

		public StagingFailureCounter()
		{
			_listener.InstrumentPublished = (instrument, listener) =>
			{
				if (instrument.Meter.Name == CacheMetrics.MeterName && instrument.Name == "gitlfscache.staging_failures")
				{
					listener.EnableMeasurementEvents(instrument);
				}
			};

			_listener.SetMeasurementEventCallback<long>((_, value, _, _) => Interlocked.Add(ref _count, value));
			_listener.Start();
		}

		public long Count => Interlocked.Read(ref _count);

		public void Dispose() => _listener.Dispose();
	}

	[TestMethod]
	public async Task Download_StagingCannotBeOpened_IsServedFromUpstreamWithoutCaching()
	{
		await using ProxyFixture fixture = await ProxyFixture.StartAsync();
		using StagingFailureCounter failures = new();
		(byte[] content, string oid) = Object("pulled while the store is broken");
		fixture.Upstream.AddObject(oid, content);
		BlockStaging(fixture);

		JsonNode batch = await PostBatchAsync(fixture, "download", oid, content.Length);
		using HttpClient client = fixture.Client;
		using HttpResponseMessage response = await client.GetAsync(Relative(HrefOf(batch, "download")));

		Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
		CollectionAssert.AreEqual(content, await response.Content.ReadAsByteArrayAsync());
		Assert.AreEqual(1, fixture.Upstream.FetchCount(oid));
		Assert.IsFalse(fixture.Store.Exists("github", oid));
		Assert.AreEqual(1, failures.Count);
	}

	[TestMethod]
	public async Task Upload_StagingCannotBeOpened_IsStillRelayedUpstream()
	{
		await using ProxyFixture fixture = await ProxyFixture.StartAsync();
		using StagingFailureCounter failures = new();
		(byte[] content, string oid) = Object("pushed while the store is broken");
		BlockStaging(fixture);

		JsonNode batch = await PostBatchAsync(fixture, "upload", oid, content.Length);
		using HttpClient client = fixture.Client;
		using ByteArrayContent body = new(content);
		using HttpResponseMessage response = await client.PutAsync(Relative(HrefOf(batch, "upload")), body);

		Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
		CollectionAssert.AreEqual(content, fixture.Upstream.Uploaded[oid]);
		Assert.IsFalse(fixture.Store.Exists("github", oid));
		Assert.AreEqual(1, failures.Count);
	}

	[TestMethod]
	public async Task Upload_ThenDownload_IsServedFromTheStoreWithoutFetchingUpstream()
	{
		await using ProxyFixture fixture = await ProxyFixture.StartAsync();
		(byte[] content, string oid) = Object("push then pull");

		JsonNode uploadBatch = await PostBatchAsync(fixture, "upload", oid, content.Length);
		using HttpClient client = fixture.Client;
		using ByteArrayContent pushBody = new(content);
		using HttpResponseMessage pushResponse = await client.PutAsync(
			Relative(HrefOf(uploadBatch, "upload")),
			pushBody);

		// Upstream now knows the object too, so a download batch returns a real action for it.
		fixture.Upstream.AddObject(oid, content);
		JsonNode downloadBatch = await PostBatchAsync(fixture, "download", oid, content.Length);
		byte[] fetched = await client.GetByteArrayAsync(Relative(HrefOf(downloadBatch, "download")));

		CollectionAssert.AreEqual(content, fetched);
		Assert.AreEqual(0, fixture.Upstream.FetchCount(oid), "The store-on-write copy should have served this.");
	}

	[TestMethod]
	public async Task Upload_UpstreamRejects_IsNotCached()
	{
		await using ProxyFixture fixture = await ProxyFixture.StartAsync();
		fixture.Upstream.UploadStatus = HttpStatusCode.Forbidden;
		(byte[] content, string oid) = Object("rejected push");

		JsonNode batch = await PostBatchAsync(fixture, "upload", oid, content.Length);
		using HttpClient client = fixture.Client;

		using ByteArrayContent body = new(content);

		using HttpResponseMessage response = await client.PutAsync(Relative(HrefOf(batch, "upload")), body);

		Assert.AreEqual(HttpStatusCode.Forbidden, response.StatusCode);
		Assert.IsFalse(
			fixture.Store.Exists("github", oid),
			"Caching an upload upstream refused would serve bytes the real remote does not have.");
	}

	[TestMethod]
	public async Task Verify_IsRelayedUpstream()
	{
		await using ProxyFixture fixture = await ProxyFixture.StartAsync();
		fixture.Upstream.IncludeVerifyAction = true;
		(byte[] content, string oid) = Object("verify me");

		JsonNode batch = await PostBatchAsync(fixture, "upload", oid, content.Length);
		string verifyHref = Relative(HrefOf(batch, "verify"));
		using HttpClient client = fixture.Client;

		using StringContent body = new($$"""{"oid":"{{oid}}","size":{{content.Length}}}""");

		using HttpResponseMessage response = await client.PostAsync(verifyHref, body);

		Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
		Assert.EndsWith("/verify", fixture.Upstream.Requests.Last().Path);
	}

	[TestMethod]
	public async Task Verify_ActionPointsAtTheProxyNotUpstream()
	{
		await using ProxyFixture fixture = await ProxyFixture.StartAsync();
		fixture.Upstream.IncludeVerifyAction = true;
		(byte[] content, string oid) = Object("client needs no upstream access");

		JsonNode batch = await PostBatchAsync(fixture, "upload", oid, content.Length);

		Assert.StartsWith("https://cache.example/", HrefOf(batch, "verify"));
		Assert.DoesNotContain("upstream-verify-secret", batch.ToJsonString());
	}

	[TestMethod]
	public async Task UnrecognizedPath_IsRelayedUpstream()
	{
		await using ProxyFixture fixture = await ProxyFixture.StartAsync();
		using HttpClient client = fixture.Client;

		using StringContent body = new("{}");

		using HttpResponseMessage response = await client.PostAsync($"{LfsPath}/locks/verify", body);

		// A Git LFS feature the proxy does not model degrades to plain proxying.
		Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
		Assert.Contains("relayed", await response.Content.ReadAsStringAsync());
		Assert.EndsWith("/locks/verify", fixture.Upstream.Requests.Last().Path);
	}

	[TestMethod]
	[DataRow("POST", "/locks")]
	[DataRow("POST", "/locks/871/unlock")]
	public async Task LockChangeRoutes_AreStillRelayedUnchanged(string method, string suffix)
	{
		// Creation and release are never terminated, because upstream is the only thing that may grant
		// or release a lock. Listing and the batch extension are terminated and have their own tests.
		await using ProxyFixture fixture = await ProxyFixture.StartAsync();
		using HttpClient client = fixture.Client;

		using HttpRequestMessage request = new(new HttpMethod(method), $"{LfsPath}{suffix}")
		{
			Content = new StringContent("{}", Encoding.UTF8, "application/vnd.git-lfs+json"),
		};

		using HttpResponseMessage response = await client.SendAsync(request);

		// Upstream's own status, whatever it is: creation answers 201 rather than 200.
		Assert.IsTrue(response.IsSuccessStatusCode, $"{(int)response.StatusCode}");
		Assert.EndsWith(suffix, fixture.Upstream.Requests.Last().Path);
	}

	[TestMethod]
	public async Task HealthProbes_ReportLiveAndReady()
	{
		await using ProxyFixture fixture = await ProxyFixture.StartAsync();
		using HttpClient client = fixture.Client;

		using HttpResponseMessage live = await client.GetAsync("/healthz");
		using HttpResponseMessage ready = await client.GetAsync("/readyz");

		Assert.AreEqual(HttpStatusCode.OK, live.StatusCode);
		Assert.AreEqual(HttpStatusCode.OK, ready.StatusCode);
		Assert.AreEqual("ready", await ready.Content.ReadAsStringAsync());
	}

	[TestMethod]
	public async Task ConcurrentMissesForOneObject_ProduceASingleUpstreamFetch()
	{
		await using ProxyFixture fixture = await ProxyFixture.StartAsync();
		(byte[] content, string oid) = Object(new string('x', 200_000));
		fixture.Upstream.AddObject(oid, content);

		JsonNode batch = await PostBatchAsync(fixture, "download", oid, content.Length);
		string href = Relative(HrefOf(batch, "download"));
		using HttpClient client = fixture.Client;

		byte[][] bodies = await Task.WhenAll(
			Enumerable.Range(0, 8).Select(_ => client.GetByteArrayAsync(href)));

		foreach (byte[] body in bodies)
		{
			CollectionAssert.AreEqual(content, body);
		}

		// This is the property the whole cache exists for: eight clients, one upstream transfer.
		Assert.AreEqual(1, fixture.Upstream.FetchCount(oid));
	}

	[TestMethod]
	public async Task AbortedLeader_HandsTheFetchToOneFollowerInsteadOfEveryFollowerFetching()
	{
		const int Followers = 5;
		await using ProxyFixture fixture = await ProxyFixture.StartAsync();
		using CoalescedWaitCounter waits = new();
		(byte[] content, string oid) = Object(new string('y', 200_000));
		fixture.Upstream.AddObject(oid, content);
		fixture.Upstream.ObjectGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

		JsonNode batch = await PostBatchAsync(fixture, "download", oid, content.Length);
		string href = Relative(HrefOf(batch, "download"));
		using HttpClient client = fixture.Client;

		// The leader's fetch is held at upstream, and the followers queue behind it.
		using CancellationTokenSource leaderAbort = new();
		Task<HttpResponseMessage> leader = client.GetAsync(href, leaderAbort.Token);
		await WaitUntilAsync(() => fixture.Upstream.FetchCount(oid) == 1);
		Task<byte[]>[] followers = [.. Enumerable.Range(0, Followers).Select(_ => client.GetByteArrayAsync(href))];
		await WaitUntilAsync(() => waits.Count == Followers);

		// The leader's client goes away mid-transfer, then upstream is allowed to answer.
		await leaderAbort.CancelAsync();
		await Assert.ThrowsAsync<OperationCanceledException>(() => leader);
		fixture.Upstream.ObjectGate.SetResult();

		foreach (byte[] body in await Task.WhenAll(followers))
		{
			CollectionAssert.AreEqual(content, body);
		}

		// The aborted fetch plus a single replacement, not one fetch per follower.
		Assert.AreEqual(2, fixture.Upstream.FetchCount(oid));
	}

	private static async Task WaitUntilAsync(Func<bool> condition)
	{
		using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(10));
		while (!condition())
		{
			await Task.Delay(10, timeout.Token);
		}
	}

	/// <summary>Counts <c>gitlfscache.coalesced_waits</c> recorded while the listener is alive.</summary>
	private sealed class CoalescedWaitCounter : IDisposable
	{
		private readonly MeterListener _listener = new();
		private long _count;

		public CoalescedWaitCounter()
		{
			_listener.InstrumentPublished = (instrument, listener) =>
			{
				if (instrument.Meter.Name == CacheMetrics.MeterName && instrument.Name == "gitlfscache.coalesced_waits")
				{
					listener.EnableMeasurementEvents(instrument);
				}
			};

			_listener.SetMeasurementEventCallback<long>((_, value, _, _) => Interlocked.Add(ref _count, value));
			_listener.Start();
		}

		public long Count => Interlocked.Read(ref _count);

		public void Dispose() => _listener.Dispose();
	}
}
