param([switch] $Scheduler, [switch] $Compilation, [switch] $Indexes)

# Exercise the CLI against an explicitly configured disposable benchmark database.
$ErrorActionPreference = 'Stop'
if (-not $env:WORKABLE_SQLSERVER_TEST_CONNECTION_STRING) {
    throw 'Set WORKABLE_SQLSERVER_TEST_CONNECTION_STRING to an isolated benchmark database.'
}

function Invoke-DurableScenario {
    param([string] $Scenario, [string] $Diagnostics = 'off', [int] $Workers = 240, [string] $Fixture = 'current')
    $file = Join-Path ([IO.Path]::GetTempPath()) ("workable-perf-" + [guid]::NewGuid().ToString('N') + '.csv')
    try {
        dotnet run --project $PSScriptRoot --configuration Release --no-build -- --scenario $Scenario `
            --workers $Workers --parallelism 16 --queue-mode durable-idempotent --sql-diagnostics $Diagnostics --sql-fixture $Fixture `
            --csv-output $file | Out-Host
        if ($LASTEXITCODE -ne 0) { throw "Failed $Scenario ($Diagnostics)." }
        $values = @{}
        foreach ($row in Import-Csv -LiteralPath $file) { $values[$row.metric] = $row.value }
        return $values
    }
    finally {
        if (Test-Path -LiteralPath $file) { Remove-Item -LiteralPath $file }
    }
}

function Assert-IndexSnapshot {
    param([hashtable] $Metrics, [string] $Prefix)
    foreach ($field in 'records', 'pages', 'ghosts', 'version_ghosts', 'depth') {
        $key = "${Prefix}_$field"
        if (-not $Metrics.ContainsKey($key) -or [long]$Metrics[$key] -lt 0) { throw "Missing or invalid $key." }
    }
}

if ($Indexes) {
    # Run first on a fresh database. Background cleanup can legitimately leave zero ghosts.
    $clean = Invoke-DurableScenario 'durable-sql-steady' 'indexes' 12 'clean'
    $schedule = 'IX_WorkableWorkSchedules_RetainedCreator'
    $ready = 'IX_WorkableWorkQueueEntries_Ready'
    Assert-IndexSnapshot $clean "schedule_initial_$schedule"
    Assert-IndexSnapshot $clean "queue_initial_$ready"
    if ($clean.sql_fixture -ne 'clean' -or $clean["schedule_initial_${schedule}_ghosts"] -ne '0' -or
        $clean["queue_initial_${ready}_records"] -ne '0') { throw 'Unexpected initial index state.' }

    $churn = Invoke-DurableScenario 'durable-sql-steady' 'indexes' 12 'churn'
    Assert-IndexSnapshot $churn "schedule_before_$schedule"
    Assert-IndexSnapshot $churn "schedule_after_$schedule"
    if ($churn.schedule_churn_rows -ne '520' -or $churn.queue_churn_rows -ne '6400' -or
        $churn.schedule_count -ne '12' -or $churn["schedule_before_${schedule}_records"] -ne '20' -or
        $churn["schedule_after_${schedule}_records"] -ne '32') { throw 'Wrong schedule measurement boundaries.' }

    $claims = Invoke-DurableScenario 'durable-sql-batches' 'indexes' 240 'churn'
    Assert-IndexSnapshot $claims "queue_before_$ready"
    Assert-IndexSnapshot $claims "queue_after_$ready"
    if ($claims.queue_churn_rows -ne '6400' -or $claims.ordinary_claim_48_count -ne '3' -or
        $claims["queue_after_${ready}_records"] -ne '0') { throw 'Wrong queue measurement boundaries.' }
}

$batch = Invoke-DurableScenario 'durable-sql-batches'
if ($batch.ContainsKey('queue_before_IX_WorkableWorkQueueEntries_Ready_pages')) { throw 'Unexpected index diagnostics.' }
if ($batch.verified_workers_per_condition -ne '240') { throw 'Missing verified batch results.' }
foreach ($kind in 'ordinary', 'saved') {
    if ($batch["${kind}_claim_48_first_count"] -ne '1' -or $batch["${kind}_claim_48_last_count"] -ne '2' -or
        $batch["${kind}_claim_32_first_count"] -ne '2' -or $batch["${kind}_claim_32_last_count"] -ne '1') {
        throw "Missing or duplicated $kind claim positions."
    }
    foreach ($stage in 'claim_32', 'claim_48', 'cleanup_80') {
        if ($batch["${kind}_${stage}_count"] -ne '3') { throw "Missing $kind $stage samples." }
    }
}

function Assert-CompilationCounters {
    param([hashtable] $Metrics, [string] $Prefix)
    $sum = 0L
    foreach ($cause in 'set', 'schema', 'statistics', 'deferred', 'other') {
        $key = "${Prefix}_recompile_$cause"
        if (-not $Metrics.ContainsKey($key)) { throw "Missing $key." }
        $sum += [long]$Metrics[$key]
    }
    if ($Metrics["${Prefix}_recompile_set"] -ne '0' -or $Metrics["${Prefix}_recompiles"] -ne "$sum" -or
        [long]$Metrics["${Prefix}_rpc"] -le 0 -or -not $Metrics.ContainsKey("${Prefix}_batches")) {
        throw "Unexpected compilation results for $Prefix."
    }
}

if ($batch.ContainsKey('sql_recompiles')) { throw 'Unexpected compilation tracing by default.' }
if ($Compilation) {
    $prefill = Invoke-DurableScenario 'durable-sql-batches' 'compilation'
    Assert-CompilationCounters $prefill 'sql'
    $steady = Invoke-DurableScenario 'durable-sql-steady' 'compilation' 24
    foreach ($kind in 'worker', 'workflow', 'schedule') {
        Assert-CompilationCounters $steady $kind
        if ($steady["${kind}_count"] -ne '24') { throw "Wrong $kind measurement window." }
    }
    if ($steady.workflow_batches -ne '0') { throw 'Unexpected standalone workflow batch.' }
    $recovery = Invoke-DurableScenario 'durable-workflow-memory-recovery' 'compilation' 2
    Assert-CompilationCounters $recovery 'sql'
    if ($recovery.durability_after_recovery_claim_entry_count -ne '12' -or
        $recovery.durability_after_recovery_pending_cleanup_count -ne '0') {
        throw 'Workflow child recovery or cleanup failed.'
    }
}

$modes = @('off', 'client')
if ($Scheduler) { $modes += 'scheduler' }
foreach ($mode in $modes) {
    $metrics = Invoke-DurableScenario 'durable-worker-lifecycle-breakdown' $mode
    if ($metrics.completed_workers -ne '240' -or $metrics.durability_after_completion_claim_entry_count -ne '240' -or
        $metrics.durable_state_after_completion_work_entries -ne '0') {
        throw "Completion or cleanup failed in $mode mode."
    }
    if ($mode -eq 'off') {
        if ($metrics.ContainsKey('sql_insert_count')) { throw 'Unexpected tracing in default mode.' }
        continue
    }
    if ($metrics.sql_command_errors -ne '0' -or $metrics.sql_samples_omitted -ne '0' -or
        [int]$metrics.sql_insert_count -le 0 -or [int]$metrics.sql_claim_count -le 0 -or [int]$metrics.sql_cleanup_count -le 0) {
        throw "Incomplete SQL samples in $mode mode."
    }
    $total = [int]$metrics.sql_insert_idle_count + [int]$metrics.sql_insert_unknown_count +
        [int]$metrics.sql_insert_same_count + [int]$metrics.sql_insert_different_count
    if ($total -ne [int]$metrics.sql_insert_count) { throw 'Overlapping or missing insert groups.' }
    if ($mode -eq 'client' -and ($metrics.sql_insert_same_count -ne '0' -or $metrics.sql_insert_different_count -ne '0')) {
        throw 'Client-only mode inferred server scheduler identities.'
    }
    if ($mode -eq 'scheduler' -and $metrics.sql_scheduler_incomplete -ne '0') {
        throw 'The scheduler trace was incomplete.'
    }
}
