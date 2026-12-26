// Copyright (c) 2023-2026 ktsu-dev contributors

namespace ktsu.GitLfsCache.Tests.Upstreams;

using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using ktsu.GitLfsCache.Upstreams;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

[TestClass]
public class UpstreamClientCookieTests
{
	[TestMethod]
	public async Task CookieSetForOneRequest_IsNotSentOnTheNext()
	{
		// The registered client pooled a handler with its own cookie jar, so a session cookie upstream
		// set for one user rode along on every later upstream call, anonymous ones included (issue #118).
		await using CookieSettingUpstream upstream = CookieSettingUpstream.Start();
		using ServiceProvider provider = BuildProvider();

		await SendAsync(provider, upstream.Url, authorization: "Basic dXNlci1hOnNlY3JldA==");
		await SendAsync(provider, upstream.Url, authorization: null);

		Assert.HasCount(2, upstream.CookieHeaders);
		Assert.AreEqual(string.Empty, upstream.CookieHeaders.ElementAt(1), "The second request carried the first user's cookie.");
	}

	[TestMethod]
	public async Task CookieHeaderTheRequestCarries_IsStillSent()
	{
		// Turning the jar off must not strip a Cookie header a relay forwards from the client itself.
		await using CookieSettingUpstream upstream = CookieSettingUpstream.Start();
		using ServiceProvider provider = BuildProvider();

		using HttpRequestMessage request = new(HttpMethod.Get, upstream.Url);
		request.Headers.TryAddWithoutValidation("Cookie", "own=value");
		IUpstreamClient client = provider.GetRequiredService<IUpstreamClient>();
		using HttpResponseMessage response = await client.SendAsync(request, CancellationToken.None);

		Assert.AreEqual("own=value", upstream.CookieHeaders.Single());
	}

	private static ServiceProvider BuildProvider()
	{
		IConfiguration configuration = new ConfigurationBuilder().Build();
		ServiceCollection services = new();
		services.AddLogging();
		services.AddGitLfsCache(configuration);
		return services.BuildServiceProvider();
	}

	private static async Task SendAsync(ServiceProvider provider, Uri url, string? authorization)
	{
		// A fresh scope and client each time, the way each proxied request gets one.
		using IServiceScope scope = provider.CreateScope();
		IUpstreamClient client = scope.ServiceProvider.GetRequiredService<IUpstreamClient>();
		using HttpRequestMessage request = new(HttpMethod.Get, url);
		if (authorization is not null)
		{
			request.Headers.TryAddWithoutValidation("Authorization", authorization);
		}

		using HttpResponseMessage response = await client.SendAsync(request, CancellationToken.None);
		Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, "Precondition: the upstream answered.");
	}

	/// <summary>
	/// A real HTTP upstream on loopback that sets a session cookie on every response and records the
	/// Cookie header each request arrived with (empty when it had none).
	/// </summary>
	private sealed class CookieSettingUpstream : IAsyncDisposable
	{
		private readonly HttpListener listener;
		private readonly Task loop;

		private CookieSettingUpstream(HttpListener listener, Uri url)
		{
			this.listener = listener;
			Url = url;
			loop = Task.Run(ServeAsync);
		}

		public Uri Url { get; }

		public ConcurrentQueue<string> CookieHeaders { get; } = new();

		public static CookieSettingUpstream Start()
		{
			int port = FreePort();
			Uri url = new($"http://127.0.0.1:{port}/");
			HttpListener listener = new();
			listener.Prefixes.Add(url.ToString());
			listener.Start();
			return new CookieSettingUpstream(listener, url);
		}

		public async ValueTask DisposeAsync()
		{
			listener.Stop();
			listener.Close();
			try
			{
				await loop.ConfigureAwait(false);
			}
			catch (HttpListenerException)
			{
				// Expected: Stop() fails the GetContextAsync the serve loop is waiting on.
			}
			catch (ObjectDisposedException)
			{
				// Expected: Close() disposes the listener under that same pending GetContextAsync.
			}
		}

		private static int FreePort()
		{
			using TcpListener probe = new(IPAddress.Loopback, 0);
			probe.Start();
			return ((IPEndPoint)probe.LocalEndpoint).Port;
		}

		private async Task ServeAsync()
		{
			while (listener.IsListening)
			{
				HttpListenerContext context = await listener.GetContextAsync().ConfigureAwait(false);
				CookieHeaders.Enqueue(context.Request.Headers["Cookie"] ?? string.Empty);
				context.Response.AppendHeader("Set-Cookie", "VstsSession=user-a-session; Path=/");
				context.Response.StatusCode = 200;
				context.Response.Close();
			}
		}
	}
}
