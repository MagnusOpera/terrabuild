# GraphPipeline

The graph pipeline turns workspace configuration into the executable graph that the runner consumes. Each phase has a narrow responsibility, and every phase runs before any target command is invoked.

```mermaid
graph TD
    A[Configuration.read] --> B[Node.fs]
    B --> C[Phase.fs]
    C --> D[Selection.fs]
    D --> E[EnvironmentSensitivity.fs]
    E --> F[Resolve.fs]
    F --> G[Action.fs]
    G --> H[Cascade.fs]
    H --> I[Batch.fs]
    I --> J[Runner.run]
```

## Configuration.read

Reads `WORKSPACE` and `PROJECT` files, expands selected projects and target definitions, evaluates expressions, and loads extension metadata. This phase produces the configuration model consumed by the graph pipeline.

## Node.fs

Builds the full source graph from configuration.

- Validates that requested targets exist in `WORKSPACE`.
- Creates one node per configured project target, before command operations are resolved.
- Applies target dependency references:
  - `target.^name` adds upstream dependency projects that define `name`.
  - `target.name` adds the same-project target only when the project defines `name`.
- Combines workspace-level and project-level target dependencies.
- Detects circular target dependency chains and reports the chain as `Circular target dependency detected: ...`.
- Initializes `Build` from `--force` or target configuration.
- Carries an optional inherited target `lock` into the node's execution-lock set. Lock metadata does not participate in artifact target hashes.
- Sets `Required = true` only for `BuildMode.Always`.
- Produces `RootNodes` from the full graph: nodes that no other full-graph node depends on.

## Phase.fs

Lowers optional workspace phases into ordinary immutable graph dependencies.

- Phases are declared only in `WORKSPACE` and form an acyclic dependency graph.
- A target may reference one phase; project targets inherit a matching workspace target phase unless they use `phase = nothing`.
- Each phased node depends on every node assigned to every transitive prerequisite phase.
- Selecting a downstream node therefore enlists prerequisite-phase targets and their ordinary dependencies, including across an explicit project filter.
- Other targets in the selected node's own phase are not enlisted.
- Empty intermediate phases preserve transitive ordering.
- The combined ordinary and phase dependency graph is checked for cycles.
- Phase metadata does not participate in artifact target hashes.
- Target evaluation exposes the assigned name through `terrabuild.phase`, or `nothing` when unphased.

## Selection.fs

Narrows the full graph to the selected execution scope.

- Starts from `configuration.SelectedProjects` and the requested targets.
- Keeps each selected root and all dependencies reachable from it.
- Drops unrelated projects and targets before operation resolution.
- Recomputes root nodes for the selected graph.

This selected graph is the input to operation resolution for run and impact. Impact compares resolved Merkle target hashes against the equivalent scope in the stored base graph, reporting additions, removals, and differing hashes without a separate dependency propagation pass. The web graph endpoint uses the same selected scope, then continues through resolve, action, cascade, and batch before rendering.

## EnvironmentSensitivity.fs

Validates environment neutrality before extension operations are resolved.

- Targets are neutral by default.
- A neutral target that directly or transitively consumes an environment-sensitive built-in fails with every violating node and input name listed.
- `environment_sensitive = true` is an explicit opt-in. For opted-in targets, the sensitive input value hashes become cache-key inputs.
- The opt-in does not add a separate policy hash dimension; opted-in sensitive value hashes provide the environment-specific dimension.
- `explain` and the local console retain the selected graph for diagnosis without executing targets; normal runs, dry runs, serves, logs, and impact checks enforce the policy.

## Resolve.fs

Resolves operations and final cache inputs for each selected node.

- Invokes extension scripts to get command operations.
- Resolves each command's cacheability from extension metadata. When a target has
  multiple commands, the last command deliberately defines the target's default
  artifact mode. Command order therefore controls artifact ownership; an explicit
  target `artifacts` value overrides that default.
- Marks a node non-batchable when any command says it is not batchable.
- Computes the final target hash from project hash, target hash, resolved operations, dependency target hashes, and, for `environment_sensitive = true` targets, the sensitive input value hashes.
- Adds a one-way aggregate fingerprint of declared forwarded environment names and values to resolved operation cache inputs without retaining their plaintext values.
- Applies explicit target cache overrides.
- Clears outputs when artifacts are not cacheable.
- Sets `ClusterHash` only when the resolved command set is batchable.

## Action.fs

Determines each node action without running commands.

- `Exec` when the node is forced by `--force` or `build = ~always`.
- `Exec` when an ordinary target dependency is executing and the dependency is not `build = ~lazy`; phase-only dependencies do not propagate execution.
- `Exec` when the node is not cacheable.
- `Exec` when no cache summary exists.
- `Exec` for a failed cache summary when `--retry` is enabled.
- `Summary` for a failed cache summary without `--retry`, so the previous failure is reported without executing or restoring outputs.
- `Restore` for a successful cache summary.

After actions are assigned, root nodes are recalculated from the selected roots:

- `Exec` roots remain roots and are marked required, including roots using `build = ~lazy`.
- `Summary` roots remain roots so selected failed cache entries are reported.
- `Restore` roots are removed because successful cache hits do not need runner work unless required by a dependent. With `run --restore`, explicitly selected managed and workspace cache hits are retained as required roots before Cascade. They remain realization barriers and do not pull in their build-time dependencies.

## Cascade.fs

Marks the nodes that the runner must visit.

- A node remains required if it was already required by `BuildMode.Always`.
- An explicitly selected `Exec` root remains required even when it uses `BuildMode.Lazy`.
- A node becomes required when it is `Exec` and not `BuildMode.Lazy`.
- A node becomes required when a dependent is both required and executing.
- `Restore` and `Summary` nodes are realization barriers: their cached result does not require their own build-time dependencies.
- `Ignore` nodes are not required.
- `Restore` nodes with `Artifacts = External` are never scheduled: the successful summary is sufficient because the artifact is managed outside Terrabuild.

## Batch.fs

Adds batch execution nodes after actions and required flags are known.

- Considers only required nodes with a `ClusterHash`, excluding cached failures (`Summary`), which are reported rather than re-executed.
- Partitions cluster candidates by phase; different phases and phased/unphased nodes never share a batch.
- Creates batches only in clusters that contain at least one `Exec` node.
- Requires more than one member in a batch candidate.
- Groups `batch = ~single` nodes into one candidate per cluster.
- Groups `batch = ~partition` nodes by connected components inside the cluster.
- Excludes `batch = ~never` nodes from batch candidates.
- Skips a candidate if adding the batch node would create an external dependency cycle.
- Creates a synthetic batch node with `BatchContext` and records the original member nodes for runner scheduling and logging.
- Assigns the synthetic batch node the union of its members' named locks.

## Scheduling transfers and commands

The runner walks required dependencies from the final roots, mapping batch members to their execution node. It uses that same list for prefetch and scheduling. A metadata lookup during action selection only predicts availability. The runner requests payloads for scheduled managed restores, including cached members of mixed batches. A successful Insights batch lookup records missing keys to avoid repeated individual lookups. A failed request does not establish a miss.

1. Deduplicate prefetch by cache key. Queue verified downloads into private cache entries during Insights registration. Entry locks protect atomic replacement. No project directory or target lock is needed yet.
2. Subscribe commands to their prerequisites and any prefetch completion signals. Signal delivery updates subscription counts outside the signal lock. The last notification queues the handler directly on the correct worker pool, even when all command workers are busy.
3. Restore under the normal target locks and confirm reuse. Prefetch failure releases its waiters so demand restore can retry. A standalone miss queues execution under the command limit. A missed batch member runs in its native batch.
4. After the final command attempt, stage outputs, logs and provenance under the target locks. Capture every member before releasing the batch. A successful member releases its consumers even if its cache upload is still pending. Reused members retain their own status if the batch fails.
5. Publish independent cache entries on the background queue. Insights accepts a generation only after its signed object transfers finish. Submit each production report after the reports for its newly generated inputs succeed. A pending report uses a subscription instead of holding a worker. Finish the build only after all accepted work drains.

The runner uses eight background workers independently of command concurrency. The workspace storage client permits up to eight connections per server and three parallel object uploads per generation. The command queue also handles retries and restore fallbacks. A fatal reporting error stops new work and fails the run. It cannot undo commands already started.

For individual tasks, `execution-ended` marks the output snapshot boundary. For batches, `finalization-started` follows staging. Critical-chain reconstruction uses these boundaries for upstream dependencies and the final event for the terminal task. In connected runs, `cache-completed` ends cache processing, including any tolerated transfer failure. The interval until `report-started` can include a wait for parent reports. `upload-ended` includes reporting.

## TargetLock.fs and Runner.run

Executing nodes acquire their named locks in deterministic order before commands start. Managed and workspace cache hits acquire the same locks before replacing declared outputs; summary-only external cache hits do not. Lock files live under the user-global Terrabuild profile rather than the workspace or mounted build home. Ownership is represented by an open handle with exclusive sharing, so locks coordinate separate Terrabuild processes and are released automatically after exceptions, process termination, or reboot. Batch leases cover member log and output staging; cache entry publication remains protected independently by per-entry cache locks. Progress and diagnostics distinguish lock waiting from command execution or restore time, and diagnostic graph nodes expose their lock names.

Every command holds a process lease in the global profile. Cache clearing acquires the profile gate and fails safely when any process lease is still active; stale leases from terminated processes are reclaimed. This prevents clearing directories or lock inodes out from under an executing graph.

Container executions keep an exclusively leased record in the global profile. Cancellation removes the daemon-owned Docker or Podman container before terminating its local CLI process. If Terrabuild is killed abruptly, the next invocation reaps unlocked records before configuration recovery or hashing, preventing an orphan from continuing to mutate mounted workspace or cache files. A cleanup record is deleted only after the engine confirms removal or reports that the container is already absent; daemon errors and timeouts retain it for a later invocation.

Local cache publication keeps the previous completed entry as a sibling backup until the replacement directory is visible. The next locked lookup restores that backup if publication was interrupted, or removes it if the replacement was already committed.

Insights connection semantics are binary. With no matching credentials Terrabuild creates no API client and runs locally. Once connected, the Insights build lifecycle—start, graph upload, artifact metadata, and completion—is mandatory, and any failure propagates to the command. Remote artifact lookup and blob transfer remain cache operations: their absence or unreadability may cause local execution, but they do not make control-plane reporting best-effort.

Remote cache publication writes logs and outputs to an immutable generation, verifies their digests when downloading, and commits the generation only after every object is present. Readers therefore observe either the previous complete generation or the new complete generation, never a mixture. Missing, corrupt, unreadable, or temporarily unavailable remote blobs are cache misses and cause execution instead of aborting the build. A remote publication failure retains the completed local entry and leaves no local manifest advertising the incomplete generation. Generation manifests optionally embed a compressed, encrypted summary with a ciphertext digest. Lookup reads this metadata from the manifest instead of downloading operation logs; log requests fetch the full log archive on demand. Summary-only local entries carry a marker and remain durable across processes. Old generation manifests without summary metadata and legacy fixed-path blobs remain readable. Before action evaluation, Terrabuild authorizes cold remote identities in windows of up to 64 against Insights and reads each window’s metadata before authorizing the next. All remote reads use the repository's encrypted lookup endpoint, which returns each entry's signed manifest with signed GET locations; Terrabuild verifies the manifest digest and publisher signature before trusting it. If a prefetch fails or a signed location is about to expire, the client looks up that artifact entry on demand through the same endpoint. Uploads are encrypted locally and staged per generation. Committing a generation signs its manifest, asks Insights to prepare signed PUT locations, uploads the encrypted files, and finalizes the publication; acceptance invalidates the entry's cached lookup. Locally complete entries do not require a batch request. Cold summaries and availability checks are prefetched with a maximum of eight concurrent operations before dependency-ordered action evaluation, independently of command execution parallelism. Successful availability checks are reused for that preparation. The nested `cache-prefetch` phase records this cost separately within `graph-action`. Blob digests, encryption, output availability checks, and mandatory build reporting remain unchanged.

Workspace output restores register a pointer under the global profile before their first workspace mutation. Startup recovery enumerates this transaction index rather than recursively scanning every directory in the monorepo. Each workspace performs one legacy scan after upgrading so an interrupted restore created by an older Terrabuild remains recoverable; the durable migration marker survives cache clearing.

Cache entries have an explicit disposable staging lifecycle. Synthetic batch entries are scratch log owners and are discarded after their logs have been copied to member entries; completed member entries publish atomically, while preparation failures dispose every affected entry. Each staging directory owns an exclusive lease file. Normal disposal removes it, and cache pruning reclaims an old staging directory only when that lease is no longer held, so process-death leftovers do not accumulate and a live producer is not disturbed. Workspace output restoration uses a journaled sibling transaction and a per-project profile lock. The journal switches to `applying` before declared files are replaced and to `committed` afterward. Configuration loading first discovers transactions for the workspace and rolls interrupted `applying` transactions back before files are read or hashed; committed transactions only need cleanup. Exclusive file handles serialize this recovery across Terrabuild processes and are released by the operating system after process death.

Profile, cache-entry, restore, and named-target locks wait without imposing an artificial duration on legitimate work. Only operating-system sharing and lock-contention errors are retried; permission, device, and other filesystem errors fail immediately. Long contention is logged periodically so a build never waits silently.

## Debug outputs

When `--debug` is enabled, the run command writes `terrabuild-debug.json`, a versioned report checkpointed after configuration and each graph stage and finalized after execution. Each JSON checkpoint replaces the previous file atomically. Diagnostic I/O is best-effort: a write failure is logged but cannot replace or mask the configuration, execution, or reporting outcome. Schema version 6 adds the `summary` request and `blocked` result states, allowing consumers to distinguish cached failures from file restores and dependency-blocked tasks from attempted failures. Nodes appear once and include selection, resolved fingerprints, structured action and requirement reasons, batch membership, logical results, and monotonic timing. They also include the evaluated input names that affected the target, identify environment-sensitive built-ins separately, and provide a secret-safe view of resolved operations. Argument and injected environment values are hashed. Forwarded environment variables are represented by name plus one aggregate fingerprint; their plaintext values are supplied to the container engine through its process environment and never rendered into command arguments or retained. `terrabuild-debug.log` retains chronological commands and exceptional details. Both files replace their previous-run versions.

The report's action reasons are `forced-cli`, `configured-always`, `dependency-executed`, `non-cacheable`, `cache-miss`, `cache-outputs-missing`, `retry-failed-cache`, `cached-failure`, and `cache-hit`. `cache-outputs-missing` means that a successful managed or workspace summary exists but its declared output archive is unavailable, so execution is safer than reporting a restore that cannot be completed. Cache evidence includes the lookup scope, key, result, origin, prior status, and summary time. Project and target fingerprint components allow two reports to be compared without changing the cache-key algorithm.

Failed command execution retries the entire node (or batch) before output staging, publication, and dependency signals, while keeping its target locks. `--max-retries` sets the number of additional attempts (default `1`, minimum `0`); this is independent of the `--retry` cached-failure policy. Cache summaries preserve one operation group per attempt. Diagnostics record `run.maxRetries`, structured `executions[].attempts` with one-based attempt numbers, monotonic start offsets and durations, exit codes and success flags, timeline `execution-retry` events, and an `attempt` number on every operation. These fields extend schema 6 without changing existing fields. Attempts describe the current execution; restore and summary logs can come from an earlier cached run. Connected builds also send an optional execution report with the completion request, independently of local diagnostics. It contains the configured retry limit and every attempt's task ID, logical node IDs (batch members where applicable), ordinal, UTC start/end times, monotonic duration, exit code, and outcome. Older Insights servers ignore the added field; updated servers continue accepting legacy completion requests. Artifact publication occurs only after retries finish.

Synthetic batch scheduler nodes are represented under `batches` and `executions`, not as logical results. Performance data records batches once, ranks slow phases and tasks, and derives a dependency-aware critical chain.

Planned actions remain available for explaining scheduler decisions, while final outcomes come from runner results. Runner requests distinguish `Exec`, `Restore`, and cached-failure `Summary`; a summary is never mislabeled as a file restoration. Task status also distinguishes attempted failures from dependency-blocked tasks, and records the direct blockers instead of leaking an internal scheduler placeholder into reports. A cache restore that loses its outputs and falls back to execution is reported as `execute` with reason `restore-missed`. Execution results are recorded before cache and Insights publication, so a publication failure still produces a partial diagnostic containing completed work. Terminal progress is emitted only after blocked outcomes have been synthesized or a scheduler exception has been captured, so the renderer cannot close ahead of the logical result. The canonical diagnostic is finalized before optional run-result and rendered-log reports; a renderer failure updates the run error without discarding the execution summary. Logical and physical batch reporting are intentionally separate: a cached member included in a native batch remains `restore (batch-cache-reuse)` because its existing artifact is reused rather than replaced, while `batchId` joins it to the synthetic physical execution. Batch execution timing continues through synchronous member output staging and all member cache/API publications; the batch is not reported complete before finalization finishes.

## Edge cases

- Action evaluation fails closed if any scheduler subscription remains unfulfilled; a partially evaluated action graph is never passed to cascading or execution.
- Explicitly selected lazy roots execute when their action is `Exec`; laziness controls dependency realization and rebuild propagation, not explicit selection.
- Lazy dependencies behind a restored or summarized node are not realized unless another executing node requires them directly.
- Failed cached selected roots remain runner roots as `Summary`, so failures are reported correctly.
- Successful restore roots are skipped unless a dependent requires them.
- External cache hits reuse only the execution summary; Terrabuild never restores externally managed artifacts, even when an executing target depends on them.
- Missing target references are permissive inside dependency expansion: `target.name` and `target.^name` add only targets that exist in the relevant project scope.
- Cached outputs use explicit not-managed, empty, and stored states; restoring an empty managed snapshot removes stale declared files.
- Circular target dependency chains are invalid and reported during graph construction.
- Environment-sensitive predefined inputs are invalid unless the consuming target explicitly sets `environment_sensitive = true`.
- Failures in a prerequisite phase leave downstream phase dependencies unsatisfied, so downstream operations do not run.


## Cross-run cache comparison

`terrabuild compare --before <report.json> --after <report.json>` reads two diagnostic schema-6 snapshots without configuration loading, cache access, workspace mutation, or Insights requests. It bypasses normal execution initialization so global debug logging cannot overwrite an input report. Targets are matched by normalized workspace-relative project directory and target name, independent of absolute machine paths and report order. Nodes selected in either snapshot are compared; unresolved fingerprints remain explicitly unresolved, and added/removed targets remain distinct.

Comparison attributes changed keys to changed project file hashes, project dependencies, target dependencies, evaluated input hashes, target definition hashes, and operation hashes. Cache availability and forced-execution changes are reported separately from fingerprint changes. The comparison does not assume that every key change caused an execution, infer changes from phase barriers, or modify the cache algorithm. Unattributed changes remain labeled as such. Output includes only evidence hashes and names, never operation arguments or environment plaintext. `--out` writes versioned comparison JSON and cannot overwrite either input. Unsupported report schemas and duplicate target identities fail with actionable errors.

## Filesystem entries in cache snapshots

Cache copies preserve symbolic file links rather than dereferencing them. Tar creation includes hidden files and directories, including `node_modules/.bin`, and does not recurse through directory links. Remote extraction accepts relative symbolic file links only when their targets remain inside the extraction directory. Directory aliases remain unsupported by the file-based restore transaction and are rejected as unreadable cache payloads. It writes regular entries before creating links, rejects link/file collisions, and refuses to traverse existing linked destination paths. This keeps archive writes inside the staging directory while retaining npm launcher paths through publication and transactional restoration.

Snapshots produced before this fix may already contain flattened launchers or omit hidden files. They cannot be repaired from the archived data; regenerate affected targets once with `--force` after upgrading. The target cache-key contract and manifest format remain unchanged.

## Cached log rendering

Cache lookup can materialize only encrypted summary metadata. Such entries expose operation metadata but do not guarantee that operation log files exist locally. Markdown and terminal rendering request a complete log summary through `ICache.TryGetSummary` before reading operation files. GitHub annotations do so only for failed targets. Representative selection and duration/origin accounting retain metadata-only reads. Log loading downloads the logs archive without restoring outputs or executing targets, respects `LocalOnly`, and reports unavailable logs without reading missing files.
