// Copyright (c) 2023-2026 ktsu-dev contributors

namespace ktsu.GitLfsCache.Tests.Tool;

using System.Text;
using ktsu.GitLfsCache.Configuration;
using ktsu.GitLfsCache.Tool;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

/// <summary>
/// A higher-precedence configuration source replaces each list it sets, rather than patching it by
/// index, so a <c>--config</c> file or the environment can shorten an allow-list or retire a token key (#184).
/// </summary>
[TestClass]
public class ConfigSourceListTests
{
	private const string AppSettings = """
		{
		  "GitLfsCache": {
		    "TokenKeys": ["A", "B"],
		    "Upstreams": {
		      "github": { "BaseUrl": "https://github.com", "Repositories": ["studio/game/**", "**"] },
		      "ado": { "BaseUrl": "https://dev.azure.com/org", "Repositories": ["project/**", "other/**"] }
		    }
		  }
		}
		""";

	private const string ConfigFile = """
		{
		  "GitLfsCache": {
		    "TokenKeys": ["C"],
		    "Upstreams": {
		      "GitHub": { "Repositories": ["studio/game/**"] }
		    }
		  }
		}
		""";

	/// <summary>
	/// Binds the options the way the tool does: the working directory's file, the <c>--config</c> file
	/// over it, then any in-memory overrides (the flags) over both.
	/// </summary>
	private static GitLfsCacheOptions Bind(string[] sources, Dictionary<string, string?>? overrides = null, params string[] allows)
	{
		Assert.IsTrue(
			Program.TryParseAllows(allows, out Dictionary<string, List<string>> allowLists, out string? invalid),
			invalid);

		ConfigurationBuilder builder = new();
		List<MemoryStream> streams = [];
		foreach (string source in sources)
		{
			MemoryStream stream = new(Encoding.UTF8.GetBytes(source));
			streams.Add(stream);
			builder.AddJsonStream(stream);
		}

		if (overrides is not null)
		{
			builder.AddInMemoryCollection(overrides);
		}

		IConfigurationRoot configuration = builder.Build();
		foreach (MemoryStream stream in streams)
		{
			stream.Dispose();
		}

		Dictionary<string, List<string>> resolvedAllowLists = Program.ResolveAllowLists(configuration, allowLists);
		List<string>? resolvedTokenKeys = Program.ResolveWholeList(configuration, Program.TokenKeysPath);

		ServiceCollection services = new();
		services.AddOptions<GitLfsCacheOptions>().Bind(configuration.GetSection(GitLfsCacheOptions.SectionName));
		services.PostConfigure<GitLfsCacheOptions>(options =>
		{
			Program.ReplaceAllowLists(options, resolvedAllowLists);
			Program.ReplaceTokenKeys(options, resolvedTokenKeys);
		});

		using ServiceProvider provider = services.BuildServiceProvider();
		return provider.GetRequiredService<IOptions<GitLfsCacheOptions>>().Value;
	}

	private static void AssertRepositories(GitLfsCacheOptions options, string upstream, params string[] expected) =>
		CollectionAssert.AreEqual(expected, options.Upstreams[upstream].Repositories.ToArray());

	private static void AssertTokenKeys(GitLfsCacheOptions options, params string[] expected) =>
		CollectionAssert.AreEqual(expected, options.TokenKeys.ToArray());

	[TestMethod]
	public void ConfigFile_ShorterAllowList_ReplacesTheAppSettingsList()
	{
		GitLfsCacheOptions options = Bind([AppSettings, ConfigFile]);

		AssertRepositories(options, "github", "studio/game/**");
	}

	[TestMethod]
	public void ConfigFile_UpstreamItDoesNotName_KeepsTheAppSettingsList()
	{
		GitLfsCacheOptions options = Bind([AppSettings, ConfigFile]);

		AssertRepositories(options, "ado", "project/**", "other/**");
	}

	[TestMethod]
	public void ConfigFile_ShorterTokenKeyList_RetiresTheAppSettingsKeys()
	{
		GitLfsCacheOptions options = Bind([AppSettings, ConfigFile]);

		AssertTokenKeys(options, "C");
	}

	[TestMethod]
	public void TokenKeyFlag_ReplacesEveryConfiguredKey()
	{
		// --token-key writes only the first entry, but its source wins the whole list.
		GitLfsCacheOptions options = Bind(
			[AppSettings],
			new(StringComparer.Ordinal) { [Program.TokenKeysPath + ":0"] = "new" });

		AssertTokenKeys(options, "new");
	}

	[TestMethod]
	public void ConfigFile_EmptyAllowList_WinsTheListRatherThanFallingThrough()
	{
		const string emptied = """{ "GitLfsCache": { "Upstreams": { "github": { "Repositories": [] } } } }""";

		GitLfsCacheOptions options = Bind([AppSettings, emptied]);

		AssertRepositories(options, "github");
	}

	[TestMethod]
	public void AllowFlag_BeatsEverySource()
	{
		GitLfsCacheOptions options = Bind([AppSettings, ConfigFile], null, "github=only/**");

		AssertRepositories(options, "github", "only/**");
	}

	[TestMethod]
	public void LongerListFromALaterSource_IsTakenInIndexOrder()
	{
		const string longer = """{ "GitLfsCache": { "TokenKeys": ["k0", "k1", "k2", "k3", "k4", "k5", "k6", "k7", "k8", "k9", "k10"] } }""";

		GitLfsCacheOptions options = Bind([AppSettings, longer]);

		AssertTokenKeys(options, "k0", "k1", "k2", "k3", "k4", "k5", "k6", "k7", "k8", "k9", "k10");
	}

	[TestMethod]
	public void NoSourceSetsTheTokenKeys_ResolvesToNull()
	{
		IConfigurationRoot configuration = new ConfigurationBuilder().Build();

		Assert.IsNull(Program.ResolveWholeList(configuration, Program.TokenKeysPath));
	}
}
