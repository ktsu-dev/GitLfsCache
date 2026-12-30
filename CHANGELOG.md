## v1.16.3-pre.1 (prerelease)

Changes since v1.16.2:

- Bump the ktsu group with 2 updates (dependabot[bot])

## v1.16.2 (patch)

Changes since v1.16.1:

- Merge main into claude/gitlfscache-148-client-expiry-window (Claude)
- Drop the .gitignore change the build wrote (Claude)
- Pass upstream's action through when a token would expire within git-lfs's 5 s window [patch] (Claude)

## v1.16.1 (patch)

Changes since v1.16.0:

- Keep waiting when the starting host accepts but does not answer yet (Claude)

## v1.16.1-pre.1 (prerelease)

Changes since v1.16.0:

- Bump Polyfill from 12.1.0 to 12.2.0 (dependabot[bot])
- Bump the ktsu group with 4 updates (dependabot[bot])

## v1.16.0 (minor)

Changes since v1.15.0:

- Merge remote-tracking branch 'refs/remotes/origin/main' into claude/gitlfscache-125-store-write-failures ([@matt-edmondson](https://github.com/matt-edmondson))
- Count a full or unwritable store as a store-write failure, not a verification failure [minor] (Claude)
- Count only the bytes a ranged hit sends, and no hit for a 416 [patch] (Claude)
- Merge remote-tracking branch 'origin/main' into fix/78-failure-keeps-lock-and-status (Claude)
- Keep upstream's lock and throttle status on a failed lock item [patch] (Claude)

## v1.15.1 (patch)

Changes since v1.15.0:

- Count only the bytes a ranged hit sends, and no hit for a 416 [patch] (Claude)

## v1.15.0 (minor)

Changes since v1.14.0:

- Merge remote-tracking branch 'origin/main' into claude/gitlfscache-123-encoded-dot-segments (Claude)
- Set fsGroup on the k8s StatefulSet so block-storage volumes are writable (Claude)
- Say why the test upstream's teardown ignores its two exceptions (Claude)
- Refuse a request path containing a decoded ? or # [patch] (Claude)
- Refuse a percent-encoded dot segment in a request path [patch] (Claude)
- Leave .gitignore as main has it (Claude)
- Keep no cookie jar on the upstream client [patch] (Claude)
- Cover TryDiscard and the plain FileStream flush in tests (Claude)
- Refetch a stored object whose length is not its size, and fsync staging before publish [minor] (Claude)
- Share one lock snapshot across every spelling of a repository [patch] (Claude)
- Cap TokenLifetime, StagingMaxAge and AdmissionTtl at 100 years [patch] (Claude)

## v1.14.2 (patch)

Changes since v1.14.1:

- Merge remote-tracking branch 'origin/main' into claude/gitlfscache-123-encoded-dot-segments (Claude)
- Refuse a percent-encoded dot segment in a request path [patch] (Claude)

## v1.14.1 (patch)

Changes since v1.14.0:

- Set fsGroup on the k8s StatefulSet so block-storage volumes are writable (Claude)
- Say why the test upstream's teardown ignores its two exceptions (Claude)
- Refuse a request path containing a decoded ? or # [patch] (Claude)
- Leave .gitignore as main has it (Claude)
- Keep no cookie jar on the upstream client [patch] (Claude)

## v1.14.1-pre.1 (prerelease)

Changes since v1.14.0:

- Bump the ktsu group with 2 updates (dependabot[bot])

## v1.14.0 (minor)

Changes since v1.13.0:

- Return a refused lock listing verbatim, headers and body included [minor] (Claude)
- Report a transport error on one lock item per item, not as a 500 [patch] (Claude)
- Take each list whole from the configuration source that wins it [patch] (Claude)
- Match allow-list patterns in linear time, and refuse a timed-out match [patch] (Claude)
- Keep transfer URL tokens out of the request logs [patch] (#170) (matt-edmondson)
- Stop the tool watching its working directory for appsettings.json changes [patch] (#171) (matt-edmondson)

## v1.13.2-pre.8 (prerelease)

Changes since v1.13.2-pre.7:

- Bump Polyfill from 12.0.0 to 12.1.0 (dependabot[bot])

## v1.13.2-pre.7 (prerelease)

Changes since v1.13.2-pre.6:

- Bump the ktsu group with 2 updates (dependabot[bot])

## v1.13.2-pre.6 (prerelease)

Changes since v1.13.2-pre.5:

- Bump the ktsu group with 7 updates (dependabot[bot])

## v1.13.2-pre.5 (prerelease)

Changes since v1.13.2-pre.4:

- Bump Testably.Abstractions.Testing from 8.1.2 to 8.1.3 (dependabot[bot])

## v1.13.2-pre.4 (prerelease)

Changes since v1.13.2-pre.3:

- Bump the system group with 1 update (dependabot[bot])
- Bump the microsoft group with 2 updates (dependabot[bot])

## v1.13.2-pre.3 (prerelease)

Changes since v1.13.2-pre.2:

- Bump Testably.Abstractions.Testing from 8.1.1 to 8.1.2 (dependabot[bot])

## v1.13.2-pre.2 (prerelease)

Changes since v1.13.2-pre.1:

- Bump Testably.Abstractions.Testing from 8.0.0 to 8.1.1 (dependabot[bot])
- Bump Testably.Abstractions.FileSystem.Interface from 11.0.0 to 11.1.0 (dependabot[bot])
- Bump Polyfill from 11.4.5 to 12.0.0 (dependabot[bot])
- Bump the microsoft group with 1 update (dependabot[bot])

## v1.13.2-pre.1 (prerelease)

Changes since v1.13.1:

- Bump the ktsu group with 4 updates (dependabot[bot])

## v1.13.1 (patch)

Changes since v1.13.0:

- Keep transfer URL tokens out of the request logs [patch] (#170) (matt-edmondson)
- Stop the tool watching its working directory for appsettings.json changes [patch] (#171) (matt-edmondson)

## v1.13.1-pre.2 (prerelease)

Changes since v1.13.1-pre.1:

- Bump MSTest.Sdk from 4.5.2 to 4.5.3 (dependabot[bot])

## v1.13.1-pre.1 (prerelease)

Changes since v1.13.0:

- Bump Testably.Abstractions.FileSystem.Interface from 10.4.0 to 11.0.0 (dependabot[bot])
- Bump Testably.Abstractions.Testing from 7.2.0 to 8.0.0 (dependabot[bot])
- Bump the system group with 1 update (dependabot[bot])
- Bump the microsoft group with 2 updates (dependabot[bot])
- Bump the ktsu group with 4 updates (dependabot[bot])

## v1.13.0 (minor)

Changes since v1.12.0:

- Refuse an out-of-range --port with one line instead of a Kestrel stack trace [patch] (#155) (matt-edmondson)
- Rewrite an action whose upstream expires_in is 0, as git-lfs reads it as unset [patch] (#157) (matt-edmondson)
- Keep a configured Kestrel endpoint unless --port is given [patch] (#141) (matt-edmondson)
- Refuse a follower timeout, refresh timeout or maintenance interval a timer can't hold [patch] (#151) (matt-edmondson)
- Record each lock snapshot's size and count walks over the lock ceiling [minor] (#145) (matt-edmondson)
- Count the bytes and objects each eviction sweep deletes [minor] (#144) (matt-edmondson)
- Treat a zero-time expires_at as no expiry when rewriting batch actions [patch] (Claude)
- Merge remote-tracking branch 'origin/main' into fix/retry-after-http-date (matt-edmondson)
- Cap the upstream throttle pause so one Retry-After cannot stall batched locking [patch] (matt-edmondson)
- Treat an HTTP-date Retry-After as a throttle in the lock fan-out [patch] (matt-edmondson)
- Never advertise expires_in 0 for a short-lived upstream action [patch] (matt-edmondson)
- Relay a body with its length, and keep a lock time's plus sign unescaped [patch] (matt-edmondson)
- Refuse a backslash in the request path so it cannot escape the upstream prefix [patch] (Claude)
- Raise ktsu.Essentials to 2.10.7 and Testably interface to 10.4.0 (Claude)
- Merge main into dependabot/nuget/Testably.Abstractions.Testing-7.1.1 (Claude)
- Count follower attempts in a while loop so its condition and counter agree (Claude)
- Merge remote-tracking branch 'origin/main' into fix/62-range-on-cache-hit (Claude)
- Hand an aborted leader's fetch to one follower instead of all of them [patch] (Claude)
- Store objects for an upstream key with a dot in it, such as gitlab.com [patch] (Claude)
- Expire a batch action's proxy token no later than upstream's href [patch] (Claude)
- Serve a Range request for a cached object as 206 instead of the whole object [patch] (Claude)
- Cover the --store override inside the command action (Claude)
- Answer 502, not 500, when upstream's 2xx batch body cannot be used [patch] (Claude)
- Resolve a relative --store path instead of aborting startup [patch] (Claude)
- Refuse a locks/batch ref that is not an object with 400 instead of 500 [patch] (Claude)
- Lift the request body limit on the transfer route so large pushes go through [patch] (Claude)

## v1.12.7 (patch)

Changes since v1.12.6:

- Merge remote-tracking branch 'origin/main' into fix/retry-after-http-date (matt-edmondson)
- Cap the upstream throttle pause so one Retry-After cannot stall batched locking [patch] (matt-edmondson)
- Treat an HTTP-date Retry-After as a throttle in the lock fan-out [patch] (matt-edmondson)
- Never advertise expires_in 0 for a short-lived upstream action [patch] (matt-edmondson)

## v1.12.7-pre.3 (prerelease)

Changes since v1.12.7-pre.2:

- Bump Testably.Abstractions.Testing from 7.1.1 to 7.1.2 (dependabot[bot])

## v1.12.7-pre.2 (prerelease)

Changes since v1.12.7-pre.1:

- Bump MSTest.Sdk from 4.5.1 to 4.5.2 (dependabot[bot])

## v1.12.7-pre.1 (prerelease)

Changes since v1.12.6:

- Bump the system group with 1 update (dependabot[bot])
- Bump the microsoft group with 1 update (dependabot[bot])

## v1.12.6 (patch)

Changes since v1.12.5:

- Relay a body with its length, and keep a lock time's plus sign unescaped [patch] (matt-edmondson)

## v1.12.5 (patch)

Changes since v1.12.4:

- Refuse a backslash in the request path so it cannot escape the upstream prefix [patch] (Claude)

## v1.12.5-pre.2 (prerelease)

Changes since v1.12.5-pre.1:

- Bump Polyfill from 11.4.4 to 11.4.5 (dependabot[bot])
- Bump the system group with 1 update (dependabot[bot])
- Bump the microsoft group with 2 updates (dependabot[bot])
- Bump the ktsu group with 2 updates (dependabot[bot])

## v1.12.5-pre.1 (prerelease)

Changes since v1.12.4:

- Bump Polyfill from 11.4.3 to 11.4.4 (dependabot[bot])
- Bump the ktsu group with 5 updates (dependabot[bot])

## v1.12.4 (patch)

Changes since v1.12.3:

- Raise ktsu.Essentials to 2.10.7 and Testably interface to 10.4.0 (Claude)
- Merge main into dependabot/nuget/Testably.Abstractions.Testing-7.1.1 (Claude)

## v1.12.3 (patch)

Changes since v1.12.2:

- Count follower attempts in a while loop so its condition and counter agree (Claude)
- Merge remote-tracking branch 'origin/main' into fix/62-range-on-cache-hit (Claude)
- Serve a Range request for a cached object as 206 instead of the whole object [patch] (Claude)

## v1.12.2 (patch)

Changes since v1.12.1:

- Hand an aborted leader's fetch to one follower instead of all of them [patch] (Claude)
- Store objects for an upstream key with a dot in it, such as gitlab.com [patch] (Claude)
- Expire a batch action's proxy token no later than upstream's href [patch] (Claude)
- Cover the --store override inside the command action (Claude)
- Answer 502, not 500, when upstream's 2xx batch body cannot be used [patch] (Claude)
- Resolve a relative --store path instead of aborting startup [patch] (Claude)
- Refuse a locks/batch ref that is not an object with 400 instead of 500 [patch] (Claude)

## v1.12.1 (patch)

Changes since v1.12.0:

- Lift the request body limit on the transfer route so large pushes go through [patch] (Claude)

## v1.12.1-pre.1 (prerelease)

Changes since v1.12.0:

- Bump MSTest.Sdk from 4.4.1 to 4.5.1 (dependabot[bot])
- Bump the ktsu group with 5 updates (dependabot[bot])

## v1.12.0 (minor)

Changes since v1.11.0:

- Evict stale and excess lock snapshots [minor] (Claude)

## v1.11.1-pre.1 (prerelease)

Changes since v1.11.0:

- Bump the ktsu group with 5 updates (dependabot[bot])

## v1.11.0 (minor)

Changes since v1.10.0:

- Key the cache by the configured upstream spelling, not the request's [minor] (Claude)
- Move CI onto the shared ci-shared.yml pipeline (Claude)

## v1.10.2-pre.2 (prerelease)

Changes since v1.10.2-pre.1:

- Bump Polyfill from 11.4.1 to 11.4.2 (dependabot[bot])
- Bump the ktsu group with 2 updates (dependabot[bot])

## v1.10.2-pre.1 (prerelease)

Changes since v1.10.1:

- Bump the ktsu group with 5 updates (dependabot[bot])

## v1.10.1 (patch)

Changes since v1.10.0:

- Move CI onto the shared ci-shared.yml pipeline (Claude)

## v1.10.0 (minor)

Changes since v1.9.0:

- Relay transfers uncached when no staging file can be opened (Claude)
- Make --allow replace an upstream's configured allow-list (Claude)
- Merge main into fix/lock-list-forwards-refspec (Claude)
- Merge remote-tracking branch 'origin/main' into fix/lock-list-forwards-refspec (Claude)
- Forward the client's refspec on cached lock walks and probes (Claude)

## v1.9.0 (minor)

Changes since v1.8.0:

- Filter the invalidated keys with Where (Claude)
- Discard the ignored Position value in FailingWriteStream (Claude)
- Invalidate every ref's lock snapshot when a relayed lock changes (Claude)
- Refuse to publish a staging file whose write failed (Claude)
- Gate Dependabot auto-merge on CI actually being green (Claude)
- refactor: split the lock routes into their own handler [patch] (matt-edmondson)
- fix: treat a lost publish race as the duplicate it is [patch] (matt-edmondson)
- ci: adopt the consolidated .NET workflow [patch] (Claude)
- fix: guard staging files in the store rather than relying on the host [patch] (matt-edmondson)
- ci: make the SonarQube quality gate opt in [patch] (matt-edmondson)
- ci: adopt the unified dotnet workflow [patch] (matt-edmondson)
- [patch] Reduce complexity in the tool entry point and the fan-out parser (matt-edmondson)
- [patch] Clear the Sonar findings from the locks work (matt-edmondson)

## v1.8.31 (patch)

Changes since v1.8.30:

- Bump the ktsu group with 5 updates (dependabot[bot])

## v1.8.30 (patch)

Changes since v1.8.29:

- Bump the ktsu group with 7 updates (dependabot[bot])

## v1.8.29 (patch)

Changes since v1.8.28:

- Bump the ktsu group with 5 updates (dependabot[bot])

## v1.8.28 (patch)

Changes since v1.8.27:

- Bump the ktsu group with 4 updates (dependabot[bot])

## v1.8.27 (patch)

Changes since v1.8.26:

- Bump Polyfill from 11.3.0 to 11.4.0 (dependabot[bot])
- Bump the ktsu group with 5 updates (dependabot[bot])

## v1.8.26 (patch)

Changes since v1.8.25:

- Bump the ktsu group with 2 updates (dependabot[bot])

## v1.8.25 (patch)

Changes since v1.8.24:

- Bump MSTest.Sdk from 4.4.0 to 4.4.1 (dependabot[bot])
- Bump the ktsu group with 5 updates (dependabot[bot])

## v1.8.24 (patch)

Changes since v1.8.23:

- Bump the ktsu group with 7 updates (dependabot[bot])

## v1.8.23 (patch)

Changes since v1.8.22:

- Gate Dependabot auto-merge on CI actually being green (Claude)
- refactor: split the lock routes into their own handler [patch] (matt-edmondson)

## v1.8.22 (patch)

Changes since v1.8.21:

- fix: treat a lost publish race as the duplicate it is [patch] (matt-edmondson)

## v1.8.21 (patch)

Changes since v1.8.20:

- Bump the ktsu group with 7 updates (dependabot[bot])

## v1.8.20 (patch)

Changes since v1.8.19:

- ci: adopt the consolidated .NET workflow [patch] (Claude)

## v1.8.19 (patch)

Changes since v1.8.18:

- Bump Polyfill from 11.2.0 to 11.3.0 (dependabot[bot])
- Bump the ktsu group with 2 updates (dependabot[bot])

## v1.8.18 (patch)

Changes since v1.8.17:

- Bump the microsoft group with 1 update (dependabot[bot])
- Bump the ktsu group with 2 updates (dependabot[bot])

## v1.8.17 (patch)

Changes since v1.8.16:

- Bump the system group with 1 update (dependabot[bot])
- Bump the microsoft group with 1 update (dependabot[bot])
- Bump the ktsu group with 2 updates (dependabot[bot])

## v1.8.16 (patch)

Changes since v1.8.15:

- Bump the ktsu group with 5 updates (dependabot[bot])

## v1.8.15 (patch)

Changes since v1.8.14:

- Bump the ktsu group with 2 updates (dependabot[bot])

## v1.8.14 (patch)

Changes since v1.8.13:

- Bump the ktsu group with 2 updates (dependabot[bot])

## v1.8.13 (patch)

Changes since v1.8.12:

- Bump MSTest.Sdk from 4.3.3 to 4.4.0 (dependabot[bot])
- Bump the ktsu group with 2 updates (dependabot[bot])

## v1.8.12 (patch)

Changes since v1.8.11:

- Bump the ktsu group with 2 updates (dependabot[bot])

## v1.8.11 (patch)

Changes since v1.8.10:

- Bump the ktsu group with 2 updates (dependabot[bot])

## v1.8.10 (patch)

No significant changes detected since v1.8.9.

## v1.8.9 (patch)

Changes since v1.8.8:

- Bump the ktsu group with 2 updates (dependabot[bot])

## v1.8.8 (patch)

Changes since v1.8.7:

- Bump the ktsu group with 3 updates (dependabot[bot])

## v1.8.7 (patch)

Changes since v1.8.6:

- fix: guard staging files in the store rather than relying on the host [patch] (matt-edmondson)
- ci: make the SonarQube quality gate opt in [patch] (matt-edmondson)
- ci: adopt the unified dotnet workflow [patch] (matt-edmondson)

## v1.8.6 (patch)

Changes since v1.8.5:

- Bump the ktsu group with 2 updates (dependabot[bot])

## v1.8.5 (patch)

No significant changes detected since v1.8.4.

## v1.8.4 (patch)

Changes since v1.8.3:

- Bump the ktsu group with 5 updates (dependabot[bot])

## v1.8.3 (patch)

Changes since v1.8.2:

- Bump the ktsu group with 7 updates (dependabot[bot])

## v1.8.2 (patch)

Changes since v1.8.1:

- [patch] Reduce complexity in the tool entry point and the fan-out parser (matt-edmondson)

## v1.8.1 (patch)

Changes since v1.8.0:

- [patch] Clear the Sonar findings from the locks work (matt-edmondson)

## v1.8.0 (minor)

Changes since v1.7.0:

- docs: scope build badge to the default branch (matt-edmondson)
- [minor] Add metadata-only mode (matt-edmondson)
- [patch] Document the locks subsystem (matt-edmondson)
- [minor] Add batched locking as a proxy extension (matt-edmondson)
- [minor] Cache the Git LFS lock listing and require a repository allow-list (matt-edmondson)
- [patch] Add designs for the locks subsystem and a branch state cache (matt-edmondson)
- docs: correct README, DESCRIPTION and TAGS metadata (matt-edmondson)
- Add mailmap (matt-edmondson)
- Add mailmap (matt-edmondson)

## v1.7.1 (patch)

Changes since v1.7.0:

- Add mailmap (matt-edmondson)
- Add mailmap (matt-edmondson)

## v1.7.0 (minor)

Changes since v1.6.0:

- [minor] Split the container host into GitLfsCache.Service (matt-edmondson)
- [patch] Set PackageProjectUrl explicitly so packaging and container publish work (matt-edmondson)
- [patch] Mark the implementation plan complete and correct its wrong assumptions (matt-edmondson)
- [patch] Address the SonarQube findings from CI (matt-edmondson)
- [patch] Write the README and record the as-built deviations in the spec (matt-edmondson)

## v1.6.2 (patch)

Changes since v1.6.1:

- [patch] Set PackageProjectUrl explicitly so packaging and container publish work (matt-edmondson)

## v1.6.1 (patch)

Changes since v1.6.0:

- [patch] Mark the implementation plan complete and correct its wrong assumptions (matt-edmondson)
- [patch] Address the SonarQube findings from CI (matt-edmondson)
- [patch] Write the README and record the as-built deviations in the spec (matt-edmondson)

## v1.6.0 (minor)

Changes since v1.5.0:

- [minor] Add kustomize base and container publish job (matt-edmondson)
- [minor] Add the gitlfscache tool host with friendly flags (matt-edmondson)

## v1.5.0 (minor)

Changes since v1.4.0:

- [minor] Add endpoints, DI wiring, metrics, and end-to-end integration tests (matt-edmondson)

## v1.4.0 (minor)

Changes since v1.3.0:

- [minor] Add fetch coalescer so one upstream fetch serves concurrent misses (matt-edmondson)
- [minor] Add upstream client and pure request builders (matt-edmondson)

## v1.3.0 (minor)

Changes since v1.2.0:

- [minor] Add least-recently-used eviction, store maintenance, and startup checks (matt-edmondson)

## v1.2.0 (minor)

Changes since v1.1.0:

- [minor] Add content-addressed object store with verify-before-publish (matt-edmondson)

## v1.1.0 (major)

- [minor] Add stream tee and hashing stream for single-pass object verification (matt-edmondson)
- [minor] Add batch response rewriter preserving unknown properties (matt-edmondson)
- [minor] Add authenticated href token codec with key rotation (matt-edmondson)
- [patch] Align file headers with the generated COPYRIGHT.md (matt-edmondson)
- [minor] Add size parser, configuration options, startup validation, and upstream registry (matt-edmondson)
- [minor] Scaffold GitLfsCache solution, tool package, and container publish (matt-edmondson)
- [pre] Add implementation plan through the object store task (matt-edmondson)
- [pre] Add ktsu.GitLfsCache design spec (matt-edmondson)

