# Workable Sample Host

This sample hosts two in-process Workable systems:

- the default `Operations` system
- the named `fulfillment` system

The sample enables the standard adapters, but not every adapter is exposed the same way for both systems:

- HTTP API at `/workable` for the default system, with named-system routes under `/workable/systems/{systemName}`
- MCP server at `/workable/mcp` for the default system
- SignalR realtime hub at `/workable/realtime`, where subscriptions can target either system by `systemName`

The sample uses fake path-based authentication so local authorization scenarios are easy to exercise without an identity provider.

The fake-auth setup registers only a local sample authentication scheme to demonstrate Workable authorization profiles; it is not production Entra authentication and does not validate JWTs. Production hosts own their authentication handlers, schemes, token validation, endpoint policies, and challenge responses; see [Microsoft Entra Authentication](../../../docs/guides/entra-authentication.md).

Run it from the repository root:

```powershell
dotnet run --project .\apps\samples\Workable.SampleHost\Workable.SampleHost.csproj
```

The sample registers operation, fulfillment, and demo work definitions. Open the sample host root page in a browser to start or stop a continuous demo workload:

```text
http://localhost:61932/
```

Queue `sample.demo.assistant-stream` to exercise iteration status streaming. It emits `assistant.message.started`, word-sized `assistant.text.delta` items, and `assistant.message.completed`, with a configurable delay between chunks. Its final output contains the assembled response. Consume the live items through the SignalR `StreamIterationStatus` hub method using the worker id and current iteration sequence returned by the worker query surface. See the [Iteration Status Streams guide](../../../docs/guides/iteration-status-streams.md) for .NET and JavaScript clients.

The demo workload queues work continuously while it is enabled. It includes short work, long work, a small fixed set of recurring workers, discovered identifiers, subjects, supplied identifiers, globally selectable target systems, and a configurable intentional failure percentage. One Operations recurring worker, `sample.demo.iteration-lab`, runs every 2 seconds and is tuned for iteration/logging demos: about 90% of its cycles succeed after 10 log entries, about 5% fail non-transiently after a handful of logs, and about 5% fail transiently before recovering within the configured retry limit.

For the iteration profile viewer, queue `sample.demo.profiling-lab`. That definition enables profiling by default and builds a deeper tree with logical scopes, timing leaves, result nodes, injected-service contributions, real SQL command nodes captured through `Microsoft.Data.SqlClient`, and real outbound HTTP request/response timing captured through `HttpClient`. In the profile toolbar, use the compact database button to filter to `sql.client` nodes or the globe button to filter to `http.client` nodes; turn on **Ancestor context** when you want their containing scopes to remain visible. Each profiling section calls a loopback sample endpoint, so expand `Capture HTTP sample` in the unfiltered tree to inspect its `HTTP Request` node. One service intentionally writes a constructor-time profile node so you can also see how root-level service activation differs from execution-time method scopes in the UI.

To try targeted full capture in the admin UI, use the `system-and-work-admin` fake-auth URL for a single-session demo across both systems, or `operations-only` when you want access limited to the default Operations system. Open the sample system's **Catalog**, select `sample.demo.profiling-lab`, and use the **Full profile capture** card. Set a small worker count and expiration, select **Capture this definition**, and then queue the work. Use **Capture all work** in the top catalog card to create a system-wide fallback instead. The `work-admin` profile can inspect the rules but cannot change them because it intentionally lacks system control. The `system-admin` profile can create a capture rule but intentionally cannot queue work; when using that profile, switch to a separately work-authorized profile to submit the matching worker. To try the exact-worker toggle, open a non-final retained worker, expand **Worker controls**, and use **Capture this worker**; the change applies to that worker's next execution.

To try persisted evidence, sign in with `system-and-work-admin`, open the default Operations system **Catalog** or its `sample.demo.profiling-lab` catalog entry, and use **Persistent execution diagnostics**. Choose a short active lifetime, artifact retention, log level, and `Bounded` or `Full` profile; then queue the profiling lab. The sample's SQL durable-queue registration also supplies the diagnostics repository, while its SQL and HTTP profiling registrations make both dependency sources discoverable in the artifact. Query the result with the MCP tools `workable_query_execution_diagnostics` and `workable_get_execution_diagnostic`, or the HTTP routes under `/workable/execution-diagnostics`. The `system-admin` profile can enable capture and query evidence but intentionally cannot queue the matching work. See [Persistent Execution Diagnostics](../../../docs/guides/configuration/execution-diagnostics-persistence.md).

The loopback profiling client defaults to `http://127.0.0.1:61932`, matching the sample launch profile. If you host the sample on another address, set `WorkableSample:ProfilingHttpBaseAddress` to the reachable base URL.

The default sample system is also configured with SQL Server persistence for the `sample.demo.durable` queue. If `WORKABLE_SAMPLE_SQLSERVER_CONNECTION_STRING` is set, the sample host uses that connection string. When that connection string omits a database name, the sample defaults it to `WorkableSampleHost`. Otherwise it first tries SQL Server LocalDB and, when LocalDB is unavailable, falls back to a managed Docker or Podman SQL Server container named `workable-samplehost-sqlserver` using `mcr.microsoft.com/mssql/server:2022-latest`. The target database is created automatically when it does not already exist.

Runtime scheduling is enabled for both the default Operations system and the named Fulfillment system using the same SQL Server persistence target. In the admin UI, open a system's **Schedules** tree item to inspect upcoming work, review dispatch history, create a schedule, or cancel one. You can also open **Catalog**, select a work definition, click **Queue**, and use **Schedule** in the dialog footer. Recurring definitions can be scheduled once but cannot create another recurring schedule.

The checked-in `workable-sqlserver-schema.sql` is generated from the same schema source used by runtime auto-deployment and includes every component required by this sample, including scheduling. Scheduling schema version 3 extends the retained-creator index to cover quota checks. Runtime auto-deployment upgrades a complete version-1 or version-2 scheduling schema in place and preserves schedules. Allow time and disk space for the index rebuild. Runtime validation still rejects an unversioned or otherwise incomplete draft schema. Because the managed sample database is disposable, remove the `workable-samplehost-sqlserver` container if such a draft must be recreated cleanly. For a database whose contents must be retained, inspect and repair the inconsistent draft schema explicitly instead of bypassing validation.

Set `WORKABLE_SAMPLE_SQLSERVER_CONTAINER_RUNTIME` to force a specific container runtime, `WORKABLE_SAMPLE_SQLSERVER_CONTAINER_IMAGE` to override the SQL Server image, or `WORKABLE_SAMPLE_SQLSERVER_CONTAINER_REUSE=false` to stop a newly created managed container when the sample host exits.

The sample schema includes workflow persistence version 5. Its upgrade from version 4 adds a revision to existing runs so a stale host cannot overwrite a newer snapshot.

Queue schema version 6 includes `WorkRecovery` for worker progress and `WorkApprovalHistory` for retained decisions. New decisions expire after 24 hours by default. The durable burst exercises recovery. To try checkpoints or approval requests, configure a definition as shown in the [worker lifecycle guide](../../../docs/guides/configuration/worker-lifecycle.md).

The normal sample workload does not queue durable work. Use the Durable burst control on the root page to queue `sample.demo.durable` workers through the durable SQL queue. The durable sample is intentionally configured without idempotency, so it writes a `WorkQueueEntries` row and a `WorkEntries` payload row with `HasIdempotencyReservation = 0`.

The root page also includes shared Operations/Fulfillment system checkboxes plus burst, durable burst, durability warning, idempotency duplicate, tight queue loop, and queue pressure controls. Every producer respects the shared system selection. It also includes four sample workflow launchers: `sample.demo.workflow.operator-lab` for the long operator-focused graph, `sample.demo.workflow.multi-branch-app` for a named branch structure with nested parallel validation and joins, `sample.demo.workflow.dataflow-lab` for the dynamic fan-out path that builds a list in one step and expands it with `DispatchEach`, and `sample.demo.workflow.large-dataflow-lab` for a larger `DispatchEach` run that generates enough child workers to exercise paging in the workflow node inspector. The durability warning control queues `sample.demo.durable` workers inside an uncommitted caller-owned SQL transaction and immediately waits on their handles. That keeps them in the "accepted but not yet materialized" state long enough for the durability diagnostics section in the Workable popover to show `Accepted waiters` and, after roughly 30 seconds, the waiter-age warning. The idempotency duplicate control queues `sample.demo.idempotent` twice with the same subject so the second request is rejected and the idempotency diagnostics section in the Workable popover has sample data to display. Tight queue loops submit quick demo workers as fast as the selected systems accept them. By default those workers use a 500ms delay; the Task.Yield option switches them to a single async yield for tighter scheduling-overhead testing. Queue pressure starts a dedicated producer that queues `sample.demo.queue-pressure` workers every 250ms when Operations is enabled. Each pressure worker takes 1 second and shares one concurrency key with capacity 1, so the queue grows until you press Stop pressure. The stop action explicitly cancels the tracked queued/running pressure workers. Stopping the whole Workable system interrupts active workers instead; durable interrupted workers remain replayable after their SQL lease expires.

The sample also exposes the toggle endpoints directly:

```powershell
Invoke-RestMethod http://localhost:61932/sample-workload
Invoke-RestMethod http://localhost:61932/sample-workload/toggle -Method Post
Invoke-RestMethod http://localhost:61932/sample-workload/systems -Method Post -ContentType application/json -Body '{"operations":true,"fulfillment":false}'
Invoke-RestMethod http://localhost:61932/sample-workload/durable-burst -Method Post -ContentType application/json -Body '{"count":25}'
Invoke-RestMethod http://localhost:61932/sample-workload/durability-warning/start -Method Post
Invoke-RestMethod http://localhost:61932/sample-workload/durability-warning
Invoke-RestMethod http://localhost:61932/sample-workload/durability-warning/stop -Method Post
Invoke-RestMethod http://localhost:61932/sample-workload/idempotency-warning -Method Post
Invoke-RestMethod http://localhost:61932/sample-workload/queue-pressure
Invoke-RestMethod http://localhost:61932/sample-workload/queue-pressure/start -Method Post
Invoke-RestMethod http://localhost:61932/sample-workload/queue-pressure/stop -Method Post
Invoke-RestMethod http://localhost:61932/sample-workload/tight-loops
Invoke-RestMethod http://localhost:61932/sample-workload/tight-loops/start -Method Post -ContentType application/json -Body '{"useTaskYield":true}'
Invoke-RestMethod http://localhost:61932/sample-workload/tight-loops/stop -Method Post
Invoke-RestMethod http://localhost:61932/sample-workload/force-cancel -Method Post
Invoke-RestMethod http://localhost:61932/sample-workload/interval -Method Post -ContentType application/json -Body '{"milliseconds":85}'
Invoke-RestMethod http://localhost:61932/sample-workload/failures -Method Post -ContentType application/json -Body '{"percentage":8}'
```

If you want a concrete example of the recommended "queue work from my own HTTP endpoint" path, see the `/sample-workload/force-cancel` endpoint in `apps/samples/Workable.SampleHost/Program.cs`. It uses `IHttpContextWorkCommandDispatcher` instead of building a session by hand, which is the intended pattern for custom ASP.NET Core endpoints that just need to dispatch Workable work.

MCP exposes default-system work definitions with protocol-safe names such as:

- `workable_work_sample_echo`
- `workable_work_sample_delay`
- `workable_work_fulfillment_picklist_create`

The MCP server also exposes Workable query and workflow tools such as `workable_query_workers`, `workable_get_worker_status_summary`, and `workable_query_workflow_runs`.

MCP work calls wait for completion by default. Calling `workable_work_sample_echo` returns the completed worker output in the tool result. HTTP work calls return after queue acceptance by default.

The HTTP API exposes the standard Workable routes. For example:

- `GET /workable/definitions`
- `GET /workable/systems/fulfillment/definitions`
- `POST /workable/work/sample.echo`
- `GET /workable/workflow-runs`
- `GET /workable/workers/status-summary`
- `POST /workable/workers/{workerId}/actions/{action}`

## Testing MCP Locally

Start the sample host:

```powershell
dotnet run --project .\apps\samples\Workable.SampleHost\Workable.SampleHost.csproj
```

The launch profile exposes:

- `http://localhost:61932/workable`
- `http://localhost:61932/workable/realtime`
- `http://localhost:61932/workable/mcp`

## Testing The Admin UI Locally

The admin UI is secure by default and will not proxy requests until you configure admin authentication. The hosted sample Workable API remains responsible for deciding which authenticated profile may read, operate, configure, run lifecycle actions, or inspect diagnostics. For local sample testing, copy `apps/web/workable-admin-ui/workable-admin.basic.config.example.json` to `apps/web/workable-admin-ui/workable-admin.config.local.json`, keep it uncommitted, and use this sample-oriented configuration:

```json
{
  "authProvider": "basic",
  "apiUrl": "http://localhost:61932/fake-auth/work-admin/workable",
  "basicAuth": {
    "enabled": true,
    "username": "admin",
    "password": "replace-with-a-long-random-password"
  },
  "sessionSecret": "replace-with-a-different-long-random-secret",
  "sessionMaxAgeSeconds": 28800,
  "sessionAbsoluteMaxAgeSeconds": 86400
}
```

Then start the admin UI:

```powershell
npm --prefix .\apps\web\workable-admin-ui install
npm --prefix .\apps\web\workable-admin-ui run dev
```

Open the admin UI and sign in with the configured username and password. Use the sample host root page to copy a fake-auth Workable URL for a lower-privilege profile when you want to verify the hosted Workable system still rejects restricted operations.

Check that the host is running:

```powershell
Invoke-RestMethod http://localhost:61932/fake-auth/system-admin/workable/definitions
Invoke-RestMethod http://localhost:61932/fake-auth/system-admin/workable/workers/status-summary
Invoke-RestMethod http://localhost:61932/fake-auth/system-admin/workable/host
```

Point an MCP client that supports HTTP transport at:

```text
http://localhost:61932/fake-auth/system-admin/workable/mcp
```

List tools and call `workable_work_sample_echo` with:

```json
{
  "message": "hello"
}
```

The tool result should include a completed Workable invocation and an output payload containing the echoed message.

## WorkOS admin demo

Use Windows, PowerShell 7.2+, .NET 10, a trusted localhost HTTPS development certificate, LocalDB, sqlcmd, Node with system certificate support and installed admin UI dependencies. Run from the repository root.

```powershell
dotnet build Workable.slnx -c Release
./eng/Start-WorkOSSample.ps1
```

The default ports are local development conventions. Override any of them with `-SimulatorPort` (7320), `-ApiPort` (7321), `-GatewayPort` (7322) or `-WebPort` (3320). Choose distinct available ports. The launcher uses the same values for the listeners, redirects, resource audience, gateway and browser test.

```powershell
./eng/Start-WorkOSSample.ps1 -SimulatorPort 17320 -ApiPort 17321 -GatewayPort 17322 -WebPort 13320
```

With the defaults, visit https://localhost:7322/auth/login. Choose Alex for the sample administrator, Viewer for read-only permissions without admin access or Guest for no grants. The synthetic directory and fault controls are at https://localhost:7320/dev. The sample API listens on HTTPS port 7321 and the internal Next server uses loopback port 3320. Interactive mode uses the WorkOSDemo LocalDB instance and database. Stop the script to close its processes.

For the Chrome smoke test use `./eng/Start-WorkOSSample.ps1 -Smoke -PlaywrightRoot <folder>`, pointing at a directory with the Playwright module installed. It uses a temporary database, verifies the authenticated actor, admin system list and viewer restrictions, rejects fake authentication, negotiates SignalR, initializes MCP, sends the initialized notification, lists tools in the same session and signs out. The check does not exercise WebSocket streaming or mutate real work. Test approval and recovery separately in the durable lifecycle suite.

The sample selects Connect when a `WorkOS` section exists. This disables the fake identity path. See [authentication and operational settings](../../../docs/guides/workos.md). Keep the simulator local.
