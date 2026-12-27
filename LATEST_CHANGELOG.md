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

