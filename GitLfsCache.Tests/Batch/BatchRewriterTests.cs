// Copyright (c) 2023-2026 ktsu-dev contributors

namespace ktsu.GitLfsCache.Tests.Batch;

using System.Text.Json;
using System.Text.Json.Nodes;
using ktsu.Essentials.EncryptionProviders.Aes;
using ktsu.GitLfsCache.Batch;
using ktsu.GitLfsCache.Configuration;
using ktsu.GitLfsCache.Tokens;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Microsoft.VisualStudio.TestTools.UnitTesting;

[TestClass]
public class BatchRewriterTests
{
	private static readonly DateTimeOffset Now = new(2026, 8, 18, 12, 0, 0, TimeSpan.Zero);

	private static (BatchRewriter Rewriter, HrefTokenCodec Codec) Create()
	{
		(BatchRewriter rewriter, HrefTokenCodec codec, _) = CreateWithClock();
		return (rewriter, codec);
	}

	private static (BatchRewriter Rewriter, HrefTokenCodec Codec, FakeTimeProvider Time) CreateWithClock()
	{
		GitLfsCacheOptions options = new() { TokenLifetime = TimeSpan.FromHours(1) };
		options.TokenKeys.Add(Convert.ToBase64String(new byte[32]));
		FakeTimeProvider time = new(Now);
		HrefTokenCodec codec = new(new AesEncryptionProvider(), Options.Create(options), time);
		return (new BatchRewriter(codec, Options.Create(options), time), codec, time);
	}

	private static BatchRewriteContext Context() => new()
	{
		Upstream = "github",
		RepositoryPath = "owner/repo.git/info/lfs",
		PublicBaseUrl = new Uri("https://cache.example"),
	};

	private static JsonNode Load(string fileName) =>
		JsonNode.Parse(File.ReadAllText(Path.Combine("TestData", fileName)))!;

	private static JsonObject FirstAction(JsonNode rewritten, string action) =>
		rewritten["objects"]![0]!["actions"]![action]!.AsObject();

	private static HrefToken Decode(HrefTokenCodec codec, JsonObject action)
	{
		string href = action["href"]!.GetValue<string>();
		string encoded = new Uri(href).Query.Replace("?t=", string.Empty, StringComparison.Ordinal);

		Assert.IsTrue(codec.TryDecode(encoded, out HrefToken? token, out string? failure), failure);
		Assert.IsNotNull(token);
		return token;
	}

	[TestMethod]
	public void Rewrite_DownloadHref_PointsAtTheProxy()
	{
		(BatchRewriter rewriter, _) = Create();

		JsonNode rewritten = rewriter.Rewrite(Load("github-download-batch.json"), Context());
		string href = FirstAction(rewritten, "download")["href"]!.GetValue<string>();

		Assert.StartsWith(
			"https://cache.example/github/owner/repo.git/info/lfs/objects/9a1f2b3c4d5e6f708192a3b4c5d6e7f8091a2b3c4d5e6f708192a3b4c5d6e7f8?t=",
			href);
	}

	[TestMethod]
	public void Rewrite_DownloadToken_CarriesTheUpstreamAction()
	{
		(BatchRewriter rewriter, HrefTokenCodec codec) = Create();

		JsonNode rewritten = rewriter.Rewrite(Load("ado-download-batch.json"), Context());
		HrefToken token = Decode(codec, FirstAction(rewritten, "download"));

		Assert.AreEqual("https://dev.azure.com/org/_apis/lfs/objects/1111", token.UpstreamHref);
		Assert.AreEqual("Bearer ado-secret-token", token.UpstreamHeaders["Authorization"]);
		Assert.AreEqual("Suppress", token.UpstreamHeaders["X-TFS-FedAuthRedirect"]);
		Assert.AreEqual(TokenAction.Download, token.Action);
		Assert.AreEqual("github", token.Upstream);
		Assert.AreEqual(500L, token.Size);

		// The fixture's expires_at is exactly the proxy lifetime away, so upstream's, less the margin, wins.
		Assert.AreEqual(Now.AddHours(1) - BatchRewriter.UpstreamExpiryMargin, token.ExpiresAt);
	}

	[TestMethod]
	public void Rewrite_RemovesTheUpstreamCredentialFromTheResponse()
	{
		(BatchRewriter rewriter, _) = Create();

		JsonNode rewritten = rewriter.Rewrite(Load("ado-download-batch.json"), Context());

		Assert.IsFalse(FirstAction(rewritten, "download").ContainsKey("header"));
		Assert.DoesNotContain("ado-secret-token", rewritten.ToJsonString());
	}

	/// <summary>A one-object download batch whose action carries <paramref name="expiry"/> after its href.</summary>
	private static JsonNode DownloadBatch(string expiry) => JsonNode.Parse(
		"""{"objects":[{"oid":"aa","size":1,"actions":{"download":{"href":"https://upstream.example/aa" """
		+ expiry
		+ "}}}]}")!;

	[TestMethod]
	public void Rewrite_ActionWithNoUpstreamExpiry_KeepsTheTokenLifetime()
	{
		(BatchRewriter rewriter, HrefTokenCodec codec) = Create();

		JsonObject action = FirstAction(rewriter.Rewrite(DownloadBatch(string.Empty), Context()), "download");

		Assert.AreEqual(3600, action["expires_in"]!.GetValue<int>());
		Assert.AreEqual(Now.AddHours(1), Decode(codec, action).ExpiresAt);
	}

	[TestMethod]
	public void Rewrite_UpstreamExpiresAtIsTheZeroTime_IsTreatedAsNoExpiry()
	{
		// Go LFS servers emit an unset time.Time as the zero time, which git-lfs reads as no expiry.
		(BatchRewriter rewriter, HrefTokenCodec codec) = Create();
		JsonNode upstream = JsonNode.Parse(
			"""{"objects":[{"oid":"aa","size":1,"actions":{"download":{"href":"https://upstream.example/aa","header":{"Authorization":"Bearer x"},"expires_at":"0001-01-01T00:00:00Z"}}}]}""")!;

		JsonObject action = FirstAction(rewriter.Rewrite(upstream, Context()), "download");

		Assert.StartsWith("https://cache.example/", action["href"]!.GetValue<string>());
		Assert.IsFalse(action.ContainsKey("header"));
		Assert.IsFalse(action.ContainsKey("expires_at"));
		Assert.AreEqual(3600, action["expires_in"]!.GetValue<int>());
		Assert.AreEqual(Now.AddHours(1), Decode(codec, action).ExpiresAt);
	}

	[TestMethod]
	public void Rewrite_UpstreamExpiresInIsZero_IsTreatedAsNoExpiry()
	{
		// git-lfs reads an expires_in of zero as unset, and a Go server with a non-omitempty field sends
		// it for no expiry, so it must not leave the action, and its credential, pointing at upstream.
		(BatchRewriter rewriter, HrefTokenCodec codec) = Create();
		JsonNode upstream = JsonNode.Parse(
			"""{"objects":[{"oid":"aa","size":1,"actions":{"download":{"href":"https://upstream.example/aa","header":{"Authorization":"Bearer x"},"expires_in":0}}}]}""")!;

		JsonObject action = FirstAction(rewriter.Rewrite(upstream, Context()), "download");

		Assert.StartsWith("https://cache.example/", action["href"]!.GetValue<string>());
		Assert.IsFalse(action.ContainsKey("header"));
		Assert.AreEqual(3600, action["expires_in"]!.GetValue<int>());
		Assert.AreEqual(Now.AddHours(1), Decode(codec, action).ExpiresAt);
	}

	[TestMethod]
	public void Rewrite_DropsExpiresAt()
	{
		(BatchRewriter rewriter, _) = Create();

		JsonObject action = FirstAction(rewriter.Rewrite(Load("ado-download-batch.json"), Context()), "download");

		Assert.IsFalse(action.ContainsKey("expires_at"));
	}

	[TestMethod]
	[DataRow(",\"expires_in\":600", DisplayName = "expires_in")]
	[DataRow(",\"expires_at\":\"2026-08-18T12:10:00Z\"", DisplayName = "expires_at")]
	[DataRow(",\"expires_in\":600,\"expires_at\":\"2026-08-18T13:30:00Z\"", DisplayName = "expires_in sooner than expires_at")]
	[DataRow(",\"expires_in\":5400,\"expires_at\":\"2026-08-18T12:10:00Z\"", DisplayName = "expires_at sooner than expires_in")]
	[DataRow(",\"expires_in\":0,\"expires_at\":\"2026-08-18T12:10:00Z\"", DisplayName = "expires_in 0 defers to expires_at")]
	public void Rewrite_UpstreamExpiresSooner_TokenAndExpiresInFollowUpstream(string expiry)
	{
		(BatchRewriter rewriter, HrefTokenCodec codec, FakeTimeProvider time) = CreateWithClock();
		int expected = 600 - (int)BatchRewriter.UpstreamExpiryMargin.TotalSeconds;

		JsonObject action = FirstAction(rewriter.Rewrite(DownloadBatch(expiry), Context()), "download");
		string encoded = new Uri(action["href"]!.GetValue<string>()).Query.Replace("?t=", string.Empty, StringComparison.Ordinal);

		Assert.AreEqual(expected, action["expires_in"]!.GetValue<int>());
		Assert.IsFalse(action.ContainsKey("expires_at"));
		Assert.AreEqual(Now.AddSeconds(expected), Decode(codec, action).ExpiresAt);

		// Upstream's href is dead at 600 s, so the proxy token must already be refused by then.
		time.Advance(TimeSpan.FromSeconds(600));
		Assert.IsFalse(codec.TryDecode(encoded, out _, out _));
	}

	[TestMethod]
	public void Rewrite_UpstreamExpiresLater_KeepsTheTokenLifetime()
	{
		(BatchRewriter rewriter, HrefTokenCodec codec) = Create();

		JsonObject action = FirstAction(rewriter.Rewrite(DownloadBatch(",\"expires_in\":86400"), Context()), "download");

		Assert.AreEqual(3600, action["expires_in"]!.GetValue<int>());
		Assert.AreEqual(Now.AddHours(1), Decode(codec, action).ExpiresAt);
	}

	[TestMethod]
	[DataRow(",\"expires_in\":\"600\"", DisplayName = "string expires_in")]
	[DataRow(",\"expires_at\":600", DisplayName = "numeric expires_at")]
	[DataRow(",\"expires_at\":\"not a date\"", DisplayName = "unparseable expires_at")]
	[DataRow(",\"expires_in\":9223372036854775807", DisplayName = "huge expires_in")]
	public void Rewrite_UnusableUpstreamExpiry_IsIgnored(string expiry)
	{
		(BatchRewriter rewriter, _) = Create();

		JsonObject action = FirstAction(rewriter.Rewrite(DownloadBatch(expiry), Context()), "download");

		Assert.AreEqual(3600, action["expires_in"]!.GetValue<int>());
	}

	[TestMethod]
	[DataRow(",\"expires_in\":20", 10, DisplayName = "expires_in 20 s")]
	[DataRow(",\"expires_in\":30", 15, DisplayName = "expires_in 30 s")]
	[DataRow(",\"expires_at\":\"2026-08-18T12:00:12Z\"", 6, DisplayName = "expires_at 12 s ahead")]
	public void Rewrite_UpstreamExpiresWithinTheMargin_IssuesALiveTokenWithAPositiveExpiry(string expiry, int expected)
	{
		(BatchRewriter rewriter, HrefTokenCodec codec) = Create();

		JsonObject action = FirstAction(rewriter.Rewrite(DownloadBatch(expiry), Context()), "download");

		Assert.AreEqual(expected, action["expires_in"]!.GetValue<int>());
		Assert.AreEqual(Now.AddSeconds(expected), Decode(codec, action).ExpiresAt);
	}

	[TestMethod]
	[DataRow(",\"expires_in\":1", DisplayName = "expires_in 1 s")]
	[DataRow(",\"expires_in\":-5", DisplayName = "negative expires_in")]
	[DataRow(",\"expires_at\":\"2026-08-18T11:59:00Z\"", DisplayName = "expires_at in the past")]
	[DataRow(",\"expires_in\":10", DisplayName = "expires_in 10 s")]
	[DataRow(",\"expires_in\":11", DisplayName = "expires_in 11 s")]
	[DataRow(",\"expires_at\":\"2026-08-18T12:00:10Z\"", DisplayName = "expires_at 10 s ahead")]
	public void Rewrite_TokenWouldExpireWithinTheClientWindow_LeavesTheActionPointingAtUpstream(string expiry)
	{
		(BatchRewriter rewriter, _) = Create();
		JsonNode upstream = JsonNode.Parse(
			"""{"objects":[{"oid":"aa","size":1,"actions":{"download":{"href":"https://upstream.example/aa","header":{"Authorization":"Bearer x"}"""
			+ expiry
			+ "}}}]}")!;

		JsonNode rewritten = rewriter.Rewrite(upstream, Context());

		Assert.IsTrue(JsonNode.DeepEquals(upstream, rewritten), rewritten.ToJsonString());
	}

	[TestMethod]
	public void Rewrite_AnyShortUpstreamExpiry_PassesThroughOrAdvertisesMoreThanTheClientWindow()
	{
		// git-lfs refuses an action expiring within 5 s, so a proxy href with expires_in 1..5 would be
		// re-batched until the transfer fails, even where upstream's own href would have been used
		// (ktsu-dev/GitLfsCache#148). Every short expiry must leave upstream's action exactly as sent, or
		// give the client a proxy href it will actually use.
		(BatchRewriter rewriter, _) = Create();

		for (int seconds = 0; seconds <= 60; seconds++)
		{
			foreach (string expiry in new[]
			{
				$",\"expires_in\":{seconds}",
				$",\"expires_at\":\"{Now.AddSeconds(seconds):yyyy-MM-ddTHH:mm:ssZ}\"",
			})
			{
				JsonNode upstream = DownloadBatch(expiry);
				JsonNode original = upstream.DeepClone();
				JsonObject action = FirstAction(rewriter.Rewrite(upstream, Context()), "download");

				if (action["href"]!.GetValue<string>().StartsWith("https://cache.example/", StringComparison.Ordinal))
				{
					Assert.IsGreaterThan(
						(int)BatchRewriter.ClientExpiryWindow.TotalSeconds,
						action["expires_in"]!.GetValue<int>(),
						expiry);
				}
				else
				{
					Assert.IsTrue(JsonNode.DeepEquals(FirstAction(original, "download"), action), expiry);
				}
			}
		}
	}

	[TestMethod]
	public void Rewrite_UpstreamExpiresInTenSeconds_LeavesTheActionPointingAtUpstream()
	{
		// Halving 10 s would give the client expires_in 5, which git-lfs treats as already expired.
		(BatchRewriter rewriter, _) = Create();

		JsonObject action = FirstAction(rewriter.Rewrite(DownloadBatch(",\"expires_in\":10"), Context()), "download");

		Assert.AreEqual("https://upstream.example/aa", action["href"]!.GetValue<string>());
		Assert.AreEqual(10, action["expires_in"]!.GetValue<int>());
	}

	[TestMethod]
	public void Rewrite_UpstreamExpiresInFortySeconds_StillProxiesAndExpiresFirst()
	{
		(BatchRewriter rewriter, HrefTokenCodec codec) = Create();

		JsonObject action = FirstAction(rewriter.Rewrite(DownloadBatch(",\"expires_in\":40"), Context()), "download");

		Assert.StartsWith("https://cache.example/", action["href"]!.GetValue<string>());
		Assert.IsGreaterThan((int)BatchRewriter.ClientExpiryWindow.TotalSeconds, action["expires_in"]!.GetValue<int>());
		Assert.IsLessThan(Now.AddSeconds(40), Decode(codec, action).ExpiresAt);
	}

	[TestMethod]
	public void Rewrite_PreservesUnknownProperties()
	{
		(BatchRewriter rewriter, _) = Create();

		JsonNode rewritten = rewriter.Rewrite(Load("github-download-batch.json"), Context());

		Assert.AreEqual("sha256", rewritten["hash_algo"]!.GetValue<string>());
		Assert.AreEqual("basic", rewritten["transfer"]!.GetValue<string>());
		Assert.IsTrue(rewritten["objects"]![0]!["authenticated"]!.GetValue<bool>());
		Assert.AreEqual(12345L, rewritten["objects"]![0]!["size"]!.GetValue<long>());
	}

	[TestMethod]
	public void Rewrite_UploadAndVerify_BothPointAtTheProxyWithDistinctRoutes()
	{
		(BatchRewriter rewriter, _) = Create();

		JsonNode rewritten = rewriter.Rewrite(Load("github-upload-batch.json"), Context());
		string upload = FirstAction(rewritten, "upload")["href"]!.GetValue<string>();
		string verify = FirstAction(rewritten, "verify")["href"]!.GetValue<string>();

		const string oid = "2222222222222222222222222222222222222222222222222222222222222222";
		Assert.StartsWith($"https://cache.example/github/owner/repo.git/info/lfs/objects/{oid}?t=", upload);
		Assert.StartsWith($"https://cache.example/github/owner/repo.git/info/lfs/objects/{oid}/verify?t=", verify);
	}

	[TestMethod]
	public void Rewrite_UploadAndVerifyTokens_CarryDistinctActions()
	{
		(BatchRewriter rewriter, HrefTokenCodec codec) = Create();

		JsonNode rewritten = rewriter.Rewrite(Load("github-upload-batch.json"), Context());

		Assert.AreEqual(TokenAction.Upload, Decode(codec, FirstAction(rewritten, "upload")).Action);
		Assert.AreEqual(TokenAction.Verify, Decode(codec, FirstAction(rewritten, "verify")).Action);
	}

	[TestMethod]
	public void Rewrite_ObjectWithAnError_PassesThroughUntouched()
	{
		(BatchRewriter rewriter, _) = Create();

		JsonNode rewritten = rewriter.Rewrite(Load("mixed-error-batch.json"), Context());
		JsonNode failed = rewritten["objects"]![1]!;

		Assert.AreEqual(404, failed["error"]!["code"]!.GetValue<int>());
		Assert.AreEqual("Object does not exist", failed["error"]!["message"]!.GetValue<string>());
		Assert.IsFalse(failed.AsObject().ContainsKey("actions"));
	}

	[TestMethod]
	public void Rewrite_ObjectWithAnError_DoesNotStopTheOthers()
	{
		(BatchRewriter rewriter, _) = Create();

		JsonNode rewritten = rewriter.Rewrite(Load("mixed-error-batch.json"), Context());

		Assert.StartsWith("https://cache.example/", FirstAction(rewritten, "download")["href"]!.GetValue<string>());
	}

	[TestMethod]
	public void Rewrite_ResponseWithNoObjectsArray_IsReturnedUnchanged()
	{
		(BatchRewriter rewriter, _) = Create();
		JsonNode input = JsonNode.Parse("""{"message":"Repository not found","documentation_url":"x"}""")!;

		JsonNode rewritten = rewriter.Rewrite(input, Context());

		Assert.AreEqual("Repository not found", rewritten["message"]!.GetValue<string>());
	}

	[TestMethod]
	public void Rewrite_ObjectWithEmptyActions_IsLeftAlone()
	{
		(BatchRewriter rewriter, _) = Create();
		JsonNode input = JsonNode.Parse("""{"objects":[{"oid":"aa","size":1,"actions":{}}]}""")!;

		JsonNode rewritten = rewriter.Rewrite(input, Context());

		Assert.HasCount(0, rewritten["objects"]![0]!["actions"]!.AsObject());
	}

	[TestMethod]
	public void Rewrite_UnknownActionName_IsLeftUntouched()
	{
		(BatchRewriter rewriter, _) = Create();
		JsonNode input = JsonNode.Parse(
			"""{"objects":[{"oid":"aa","size":1,"actions":{"custom":{"href":"https://upstream.example/x"}}}]}""")!;

		JsonNode rewritten = rewriter.Rewrite(input, Context());

		Assert.AreEqual(
			"https://upstream.example/x",
			rewritten["objects"]![0]!["actions"]!["custom"]!["href"]!.GetValue<string>());
	}

	[TestMethod]
	public void Rewrite_ActionWithNoHref_IsLeftAlone()
	{
		(BatchRewriter rewriter, _) = Create();
		JsonNode input = JsonNode.Parse("""{"objects":[{"oid":"aa","size":1,"actions":{"download":{}}}]}""")!;

		JsonNode rewritten = rewriter.Rewrite(input, Context());

		Assert.HasCount(0, FirstAction(rewritten, "download"));
	}

	[TestMethod]
	[DataRow("""{"objects":[{"oid":1,"size":1,"actions":{"download":{"href":"https://upstream.example/x"}}}]}""")]
	[DataRow("""{"objects":[{"oid":"aa","size":"123","actions":{"download":{"href":"https://upstream.example/x"}}}]}""")]
	[DataRow("""{"objects":[{"oid":"aa","size":1.5,"actions":{"download":{"href":"https://upstream.example/x"}}}]}""")]
	[DataRow("""{"objects":[{"oid":"aa","size":1,"actions":{"download":{"href":7}}}]}""")]
	[DataRow("""{"objects":[{"oid":"aa","size":1,"actions":{"download":{"href":"https://upstream.example/x","header":{"X-Count":1}}}}]}""")]
	public void Rewrite_FieldOfTheWrongType_IsRefusedAsMalformed(string json)
	{
		// Neither rewritable nor safe to pass through with upstream's credentials still in it.
		(BatchRewriter rewriter, _) = Create();
		JsonNode input = JsonNode.Parse(json)!;

		Assert.ThrowsExactly<JsonException>(() => rewriter.Rewrite(input, Context()));
	}

	[TestMethod]
	public void Rewrite_DoesNotMutateTheInputNode()
	{
		(BatchRewriter rewriter, _) = Create();
		JsonNode input = Load("ado-download-batch.json");
		string before = input.ToJsonString();

		rewriter.Rewrite(input, Context());

		Assert.AreEqual(before, input.ToJsonString());
	}

	[TestMethod]
	public void Rewrite_PublicBaseUrlWithTrailingSlash_DoesNotDoubleTheSeparator()
	{
		(BatchRewriter rewriter, _) = Create();
		BatchRewriteContext context = Context() with { PublicBaseUrl = new Uri("https://cache.example/") };

		JsonNode rewritten = rewriter.Rewrite(Load("github-download-batch.json"), context);

		Assert.StartsWith("https://cache.example/github/", FirstAction(rewritten, "download")["href"]!.GetValue<string>());
	}
}
