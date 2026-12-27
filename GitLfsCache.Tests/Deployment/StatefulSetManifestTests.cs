// Copyright (c) 2023-2026 ktsu-dev contributors

namespace ktsu.GitLfsCache.Tests.Deployment;

using Microsoft.VisualStudio.TestTools.UnitTesting;

/// <summary>
/// Checks the shipped Kubernetes manifest against the container image it runs.
/// </summary>
/// <remarks>
/// The image is built on <c>aspnet:10.0-noble-chiseled</c>, which runs as the non-root <c>app</c>
/// user, UID and GID 1654. A freshly formatted block-storage volume (EBS, PD, Azure Disk) is owned by
/// root with mode 0755, so unless the pod sets <c>fsGroup</c> kubelet leaves it that way, the store
/// startup check cannot write its probe file, and the pod crash-loops. kind and minikube hand out
/// world-writable directories, so a local smoke test never shows it.
/// </remarks>
[TestClass]
public class StatefulSetManifestTests
{
	private const string ImageUserId = "1654";

	private static string[] ReadPodSecurityContext()
	{
		string manifest = Path.Combine(FindRepositoryRoot(), "deploy", "k8s", "statefulset.yaml");
		string[] lines = File.ReadAllLines(manifest);

		// The pod-level securityContext sits directly under the template's spec, at six spaces. The
		// container's own securityContext is deeper and does not count: fsGroup is pod-only.
		int start = Array.FindIndex(lines, line => line == "      securityContext:");
		Assert.IsGreaterThanOrEqualTo(0, start, "statefulset.yaml has no pod-level securityContext");

		return [.. lines
			.Skip(start + 1)
			.TakeWhile(line => line.StartsWith("        ", StringComparison.Ordinal))
			.Select(line => line.Trim())];
	}

	private static string FindRepositoryRoot()
	{
		for (DirectoryInfo? directory = new(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
		{
			if (File.Exists(Path.Combine(directory.FullName, "GitLfsCache.slnx")))
			{
				return directory.FullName;
			}
		}

		throw new InvalidOperationException("Could not find GitLfsCache.slnx above the test output directory.");
	}

	[TestMethod]
	public void PodSecurityContext_SetsFsGroupToTheImageUser()
	{
		string[] context = ReadPodSecurityContext();

		CollectionAssert.Contains(context, $"fsGroup: {ImageUserId}");
	}

	[TestMethod]
	public void PodSecurityContext_NamesTheImageUserExplicitly()
	{
		string[] context = ReadPodSecurityContext();

		CollectionAssert.Contains(context, $"runAsUser: {ImageUserId}");
		CollectionAssert.Contains(context, $"runAsGroup: {ImageUserId}");
	}

	[TestMethod]
	public void PodSecurityContext_OnlyReownsTheVolumeWhenItsRootIsWrong()
	{
		string[] context = ReadPodSecurityContext();

		// Without this, kubelet re-chowns every file in a 60Gi cache on each pod start.
		CollectionAssert.Contains(context, "fsGroupChangePolicy: OnRootMismatch");
	}
}
