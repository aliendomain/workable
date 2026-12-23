# Changelog

## Package versioning

Starting with 2.0.0, all Workable packages share one [Semantic Versioning](https://semver.org/) number in `MAJOR.MINOR.PATCH` form. Choose the highest impact across the package family.

- Increment the major number for incompatible public contract changes, including new required members on interfaces implemented by consumers. Reset minor and patch to zero.
- Increment the minor number for backward-compatible features and reset patch to zero.
- Increment the patch number for compatible fixes and performance improvements that preserve public behavior.

For example, after 2.0.0 a compatible optimization can ship as 2.0.1, a compatible new feature as 2.1.0 and a breaking change as 3.0.0. Record the date in the release notes. Historical date-based versions and their filenames stay as published in this repository.

For each release, set `PackageVersion` in [Directory.Build.props](Directory.Build.props), add `releases/<version>.md` and link it below. After a successful main build, pass the same version to the [NuGet publish workflow](.github/workflows/publish-nuget.yml). See [local packaging and promotion](docs/guides/releasing.md) for testing and candidate selection. The assembly version is managed separately.

## Upcoming

- [3.0.0](releases/3.0.0.md) - Transactional workflow results, distributed joins, cancellation of unfinished children, durable worker recovery, recurrence fixes, WorkOS Connect, the development simulator and verified release packages. Includes breaking changes for transactional workflow children and a SQL Server workflow schema upgrade.

## Releases

- [2.0.0](releases/2.0.0.md) - Durable recovery, checkpoints, suspension, approvals and audit retention, SQL scheduling and queue performance improvements
- [1.1.091326.1](releases/1.1.091326.1.md) - Durable runtime scheduling with one-time, interval, and cron timing, authorized management APIs, SQL Server persistence, admin UI controls, and dependency security updates
- [1.1.083126.1](releases/1.1.083126.1.md) - Fail-open diagnostics health, host-scoped SQL schema initialization, bounded Entra token state, and admin UI and realtime reliability fixes
- [1.1.082326.1](releases/1.1.082326.1.md) - Host-owned authentication, scoped discovery, SignalR hardening, secure admin sessions, and persistent diagnostics capture controls
- [1.1.081126.1](releases/1.1.081126.1.md) - Delegated child execution, trusted workflow provenance, durable failed-worker recovery, authorization and bulk-action hardening, and SQL durability fixes
- [1.1.080926.1](releases/1.1.080926.1.md) - Expiring execution diagnostics for agent analysis and system-scoped authorization snapshots
- [1.1.080726.1](releases/1.1.080726.1.md) - Async authorization groups, prompt durable-queue notification, race-safe actor activity watches, replayable iteration-status streams, and profiling/security hardening
- [1.1.080526.1](releases/1.1.080526.1.md) - Automatic outbound HTTP profiling, targeted full-capture rules, shared bounded instrumentation, diagnostics-protected profile access, profile filtering, and realtime token renewal
- [1.1.071926.1](releases/1.1.071926.1.md) - Configurable DispatchEach cancellation, reason-bearing worker actions and executor cancellation context, typed chained fan-out outputs, documentation refresh, core coverage above 95 percent
- [1.1.070926.1](releases/1.1.070926.1.md) - Workflow branch syntax and runtime support, branch-aware admin workflow graph, sample multi-branch workflows, worker selection restoration, profile and SQL profiling UI fixes
- [1.1.070626.2](releases/1.1.070626.2.md) - Workflow-run input binding for workflow starts, HTTP and MCP input support, durable workflow input persistence, expanded input-binding regression coverage
- [1.1.070626.1](releases/1.1.070626.1.md) - In-process workflow command dispatch surface for backend callers, shared HTTP workflow command handling, authorized workflow run snapshot fixes
- [1.1.63026.1](releases/1.1.63026.1.md) - Workflow runtime and durable workflow persistence, workflow API/UI/realtime surfaces, change-stream fanout, SQL Server durability improvements, dependency security updates
- [1.1.061226.1](releases/1.1.061226.1.md) - LocalDB SQL test setup, SignalR flaky test fix, authorization/profiling release notes
