module Runner
open System
open System.IO
open System.Collections.Generic
open System.Runtime.InteropServices
open Collections
open Serilog
open Terrabuild.PubSub
open Environment
open Errors

[<RequireQualifiedAccess>]
type TaskRequest =
    | Exec
    | Restore
    | Summary

[<RequireQualifiedAccess>]
type TaskStatus =
    | Success of completionDate:DateTime
    | Failure of completionDate:DateTime * message:string
    | Blocked of completionDate:DateTime * dependencies:string list

[<RequireQualifiedAccess>]
type NodeInfo = {
    Provenance: Contracts.ProvenanceDeclaration option
    Request: TaskRequest
    Status: TaskStatus
    Project: string
    Target: string
    ProjectHash: string
    TargetHash: string
}

[<RequireQualifiedAccess>]
type Summary = {
    Commit: string
    BranchOrTag: string
    StartedAt: DateTime
    EndedAt: DateTime
    IsSuccess: bool
    Targets: string set
    Nodes: Map<string, NodeInfo>
}

type RunFailure(summary: Summary, innerException: exn) =
    inherit TerrabuildException("Failed to build", ErrorArea.InvalidArg, innerException)
    member _.Summary = summary

type private BuiltCommand = string * string * string * Exec.Arguments * string option * int * Map<string, string>

type internal HostRuntime = {
    Platform: Environment.HostPlatform
    UserId: uint32 option
    GroupId: uint32 option
}

type private ContainerEnginePolicy = {
    EngineCommand: string
    ExtraArgs: string list
    MountArgs: string list
}

type private ApiBuildLifecycle(api: Contracts.IApiClient option, execution: unit -> Contracts.BuildExecutionReport) =
    let mutable started = false
    let mutable completed = false

    member _.Start() =
        api |> Option.iter (fun api ->
            api.StartBuild()
            started <- true)

    member _.Complete(success) =
        if started && not completed then
            api.Value.CompleteBuild success (Some (execution ()))
            completed <- true

    interface IDisposable with
        member _.Dispose() =
            if started && not completed then
                try
                    api.Value.CompleteBuild false (Some (execution ()))
                    completed <- true
                with ex ->
                    Log.Error(ex, "Failed to finalize Insights build after runner failure")

[<RequireQualifiedAccess>]
type private EngineRequestPath =
    | Docker
    | Podman
    | Host

module private Native =
    module Posix =
        [<DllImport("libc", SetLastError = true)>]
        extern uint32 getuid()

        [<DllImport("libc", SetLastError = true)>]
        extern uint32 getgid()

let private containerHome = "/terrabuild-home"
let private containerTmp = "/terrabuild-tmp"

let private detectHostRuntime () =
    let platform = detectHostPlatform ()

    let userId, groupId =
        match platform with
        | Environment.HostPlatform.Linux
        | Environment.HostPlatform.MacOS -> Some (Native.Posix.getuid()), Some (Native.Posix.getgid())
        | _ -> None, None

    { Platform = platform
      UserId = userId
      GroupId = groupId }

let private formatPlatform (operation: GraphDef.ContaineredShellOperation) =
    operation.Platform |> Option.map (fun platform -> $"--platform={platform}")

let private formatCpus (operation: GraphDef.ContaineredShellOperation) =
    operation.Cpus |> Option.map (fun cpus -> $"--cpus={cpus}")

let private formatContainerEnvs (operation: GraphDef.ContaineredShellOperation) containerHome =
    let fixedEnvs =
        [ "HOME", containerHome
          "TERRABUILD_HOME", containerHome
          "TMPDIR", containerTmp ]
        |> List.collect (fun (key, value) -> [ "-e"; $"{key}={value}" ])

    let forwardedEnvs =
        Environment.matchingEnvVars operation.Variables
        |> Map.map (fun _ value -> value |> expandTerrabuildHome containerHome)

    let passthroughArgs =
        forwardedEnvs.Keys
        |> Seq.collect (fun key -> [ "-e"; key ])
        |> List.ofSeq

    [ yield! fixedEnvs
      yield! passthroughArgs
      yield! (operation.Envs.Keys |> Seq.collect (fun key -> [ "-e"; key ])) ],
    forwardedEnvs |> Map.addMap operation.Envs

let private buildHostCommand (operation: GraphDef.ContaineredShellOperation) projectDirectory : BuiltCommand =
    operation.MetaCommand, projectDirectory, operation.Command, Exec.Arguments.Raw operation.Arguments, operation.Image, operation.ErrorLevel, operation.Envs

let private requiresContainerSocket (command: string) =
    let fileName = command |> Path.GetFileName
    fileName = "docker"

let private formatDockerMount source target =
    [ "-v"; $"{source}:{target}" ]

let private formatPodmanMount source target =
    [ "--mount"; $"type=bind,src={source},target={target}" ]

let private buildDockerPolicy (runtime: HostRuntime) (operation: GraphDef.ContaineredShellOperation) homeDir tmpDir wsDir =
    let extraArgs =
        [ "--net=host"
          "--pid=host"
          "--ipc=host"
          match runtime.Platform, runtime.UserId, runtime.GroupId with
          | Environment.HostPlatform.Linux, Some userId, Some groupId ->
              "--user"
              $"{userId}:{groupId}"
          | _ -> ()
          if requiresContainerSocket operation.Command then
              "-v"
              "/var/run/docker.sock:/var/run/docker.sock" ]

    let mountArgs =
        [ yield! formatDockerMount homeDir containerHome
          yield! formatDockerMount tmpDir containerTmp
          yield! formatDockerMount wsDir "/terrabuild" ]

    { EngineCommand = "docker"
      ExtraArgs = extraArgs
      MountArgs = mountArgs }

let private buildPodmanPolicy (runtime: HostRuntime) (operation: GraphDef.ContaineredShellOperation) homeDir tmpDir wsDir =
    let extraArgs =
        [ "--net=host"
          "--pid=host"
          "--ipc=host"
          match runtime.Platform with
          | Environment.HostPlatform.Linux ->
              "--userns=keep-id"
              "--security-opt"
              "label=disable"
          | _ -> () ]

    let mountArgs =
        [ yield! formatPodmanMount homeDir containerHome
          yield! formatPodmanMount tmpDir containerTmp
          yield! formatPodmanMount wsDir "/terrabuild" ]

    { EngineCommand = "podman"
      ExtraArgs = extraArgs
      MountArgs = mountArgs }

let private buildContainerPolicy runtime engineRequestPath operation homeDir tmpDir wsDir =
    match engineRequestPath with
    | EngineRequestPath.Docker -> buildDockerPolicy runtime operation homeDir tmpDir wsDir
    | EngineRequestPath.Podman -> buildPodmanPolicy runtime operation homeDir tmpDir wsDir
    | EngineRequestPath.Host -> invalidArg "engineRequestPath" "Host engine does not support container policy"

let private buildContainerCommand runtime engineRequestPath (node: GraphDef.Node) (operation: GraphDef.ContaineredShellOperation) (options: ConfigOptions.Options) projectDirectory homeDir tmpDir : BuiltCommand =
    let wsDir = options.Workspace
    let platform = formatPlatform operation
    let cpus = formatCpus operation
    let image = operation.Image.Value
    let envArgs, processEnvs = formatContainerEnvs operation containerHome
    let policy = buildContainerPolicy runtime engineRequestPath operation homeDir tmpDir wsDir
    let nodeSlug = node.Id |> String.slugify |> String.cut 35
    let nonce = Guid.NewGuid().ToString("N").Substring(0, 12)
    let containerName = $"terrabuild-{nodeSlug}-{nonce}"
    let runArgs =
        [ "run"
          "--rm"
          "--name"
          containerName
          yield! cpus |> Option.toList ]
        @ policy.ExtraArgs
        @ policy.MountArgs
        @ [ "-w"
            $"/terrabuild/{projectDirectory}"
            yield! platform |> Option.toList
            "--entrypoint"
            operation.Command
            yield! envArgs
            image
            yield! operation.Arguments |> String.splitShellArgs ]

    operation.MetaCommand, options.Workspace, policy.EngineCommand, Exec.Arguments.List runArgs, operation.Image, operation.ErrorLevel, processEnvs

let rec buildCommands (node: GraphDef.Node) (options: ConfigOptions.Options) projectDirectory homeDir tmpDir =
    buildCommandsForRuntime (detectHostRuntime ()) node options projectDirectory homeDir tmpDir

and internal buildCommandsForRuntime (runtime: HostRuntime) (node: GraphDef.Node) (options: ConfigOptions.Options) projectDirectory homeDir tmpDir =
    let enginePath = options.Engine

    node.Operations
    |> List.map (fun operation ->
        match enginePath, operation.Image with
        | ConfigOptions.Engine.Docker, Some _ ->
            buildContainerCommand runtime EngineRequestPath.Docker node operation options projectDirectory homeDir tmpDir
        | ConfigOptions.Engine.Podman, Some _ ->
            buildContainerCommand runtime EngineRequestPath.Podman node operation options projectDirectory homeDir tmpDir
        | _ ->
            buildHostCommand operation projectDirectory)

/// Exit codes within [0, errorLevel] are successful. Negative codes are failures:
/// Windows reports crash statuses such as 0xC0000005 as negative 32-bit values.
let internal isSuccessfulExitCode errorLevel exitCode =
    exitCode >= 0 && exitCode <= errorLevel

/// `terrabuild serve` attaches only the served targets to the console; their
/// dependencies still capture logs so cached summaries remain complete.
let internal isConsoleExecution (options: ConfigOptions.Options) (node: GraphDef.Node) =
    node.Target = "serve" && options.Targets |> Set.contains "serve"

let execCommands (node: GraphDef.Node) (cacheEntry: Cache.IEntry) (options: ConfigOptions.Options) projectDirectory homeDir tmpDir =
    let stepLogs = List<Cache.OperationSummary>()
    let mutable lastStatusCode = 0
    let mutable cmdLineIndex = 0
    let cmdFirstStartedAt = DateTime.UtcNow
    let mutable cmdLastEndedAt = cmdFirstStartedAt
    let mutable startedAt = DateTime.UtcNow
    let mutable cmdLastSuccess = true
    let allCommands = buildCommands node options projectDirectory homeDir tmpDir

    while cmdLineIndex < allCommands.Length && cmdLastSuccess do
        startedAt <- if cmdLineIndex > 0 then DateTime.UtcNow else cmdFirstStartedAt
        let metaCommand, workDir, cmd, arguments, container, errorLevel, envs = allCommands[cmdLineIndex]
        let args = Exec.renderArguments arguments
        cmdLineIndex <- cmdLineIndex + 1

        Log.Debug("{NodeId}: running '{Command}' with '{Arguments}'", node.Id, cmd, args)
        let logFile = cacheEntry.NextLogFile()

        try
            let exitCode =
                if isConsoleExecution options node then
                    Exec.execConsoleArguments workDir cmd arguments envs
                else
                    Exec.execCaptureTimestampedOutputArguments workDir cmd arguments envs logFile

            cmdLastEndedAt <- DateTime.UtcNow
            let endedAt = cmdLastEndedAt
            let duration = endedAt - startedAt

            let stepLog =
                { Cache.OperationSummary.MetaCommand = metaCommand
                  Cache.OperationSummary.Command = cmd
                  Cache.OperationSummary.Arguments = args
                  Cache.OperationSummary.Container = container
                  Cache.OperationSummary.StartedAt = startedAt
                  Cache.OperationSummary.EndedAt = endedAt
                  Cache.OperationSummary.Duration = duration
                  Cache.OperationSummary.Log = logFile
                  Cache.OperationSummary.ExitCode = exitCode }
            stepLogs.Add stepLog

            lastStatusCode <- exitCode
            cmdLastSuccess <- isSuccessfulExitCode errorLevel exitCode
            Log.Debug("{NodeId}: execution completed with exit code '{Code}' ({Status})", node.Id, exitCode, lastStatusCode)
        with exn ->
            let exitCode = 5
            cmdLastEndedAt <- DateTime.UtcNow
            cmdLastSuccess <- false

            let endedAt = cmdLastEndedAt
            let duration = endedAt - startedAt
            $"{exn}" |> IO.appendTextFile logFile

            let stepLog =
                { Cache.OperationSummary.MetaCommand = metaCommand
                  Cache.OperationSummary.Command = cmd
                  Cache.OperationSummary.Arguments = args
                  Cache.OperationSummary.Container = container
                  Cache.OperationSummary.StartedAt = startedAt
                  Cache.OperationSummary.EndedAt = endedAt
                  Cache.OperationSummary.Duration = duration
                  Cache.OperationSummary.Log = logFile
                  Cache.OperationSummary.ExitCode = exitCode }
            stepLogs.Add stepLog

            lastStatusCode <- exitCode
            Log.Error(exn, "{NodeId}: Execution failed with exit code '{Code}' ({Status})", node.Id, exitCode, lastStatusCode)

    cmdLastSuccess, lastStatusCode, (stepLogs |> List.ofSeq)

// Retry the complete node before publishing outputs or releasing dependent tasks.
// Each attempt retains its own operation group and unique log files.
let private execCommandsWithRetryReporting (recordAttempt: Contracts.BuildExecutionAttempt -> unit) (node: GraphDef.Node) cacheEntry (options: ConfigOptions.Options) projectDirectory homeDir tmpDir =
    let maxRetries = if node.Retryable = Some true then options.MaxRetries else 0
    let attempts = List<Cache.OperationSummary list>()
    let mutable successful = false
    let mutable lastStatusCode = 0
    let mutable retries = 0
    let mutable finished = false
    while not finished do
        let startedOffset = DiagnosticsTelemetry.offsetMs ()
        let attemptStartedAt = DateTime.UtcNow
        let success, statusCode, stepLogs = execCommands node cacheEntry options projectDirectory homeDir tmpDir
        let durationMs = DiagnosticsTelemetry.offsetMs () - startedOffset
        recordAttempt {
            Contracts.BuildExecutionAttempt.TaskId = node.Id
            NodeIds = [ node.Id ]
            Attempt = retries + 1
            StartedAt = attemptStartedAt
            EndedAt = DateTime.UtcNow
            DurationMs = durationMs
            ExitCode = statusCode
            IsSuccessful = success }
        DiagnosticsTelemetry.recordExecutionAttempt node.Id (retries + 1) startedOffset durationMs statusCode success
        attempts.Add stepLogs
        successful <- success
        lastStatusCode <- statusCode
        if success || retries >= maxRetries then
            finished <- true
        else
            retries <- retries + 1
            DiagnosticsTelemetry.recordTask node.Id "execution-retry"
            Log.Warning("{NodeId}: execution failed with exit code {Code}; retrying ({Retry}/{MaxRetries})", node.Id, statusCode, retries, maxRetries)
    successful, lastStatusCode, List.ofSeq attempts

let internal execCommandsWithRetries node cacheEntry options projectDirectory homeDir tmpDir =
    execCommandsWithRetryReporting ignore node cacheEntry options projectDirectory homeDir tmpDir

let buildBatchSchedule flattenBatchProgress (graph: GraphDef.Graph) (targetNode: GraphDef.Node) (membersOpt: Set<string> option) =
    [ match membersOpt with
      | Some members ->
          if flattenBatchProgress then
              yield! members |> Seq.map (fun nodeId ->
                  let n = graph.Nodes[nodeId]
                  (n.Id, $"{targetNode.Target} {n.ProjectDir}"))
          else
              (targetNode.Id, $"{targetNode.Target}")
              yield! members |> Seq.map (fun nodeId ->
                  let n = graph.Nodes[nodeId]
                  (n.Id, $" {Ansi.Styles.dimwhite}⦙{Ansi.Styles.reset} {n.ProjectDir}"))
      | None ->
          (targetNode.Id, $"{targetNode.Target} {targetNode.ProjectDir}") ]

let run (options: ConfigOptions.Options) (cache: Cache.ICache) (api: Contracts.IApiClient option) (uploadGraph: GraphDef.Graph) (graph: GraphDef.Graph) =
    let startedAt = DateTime.UtcNow
    // The full graph contains unresolved nodes; overlay resolved logical members for artifact identities.
    let uploadGraph =
        { uploadGraph with Nodes = uploadGraph.Nodes |> Map.map (fun id node -> graph.Nodes |> Map.tryFind id |> Option.defaultValue node) }
    let graphEnvironment = options.Environment |> Option.defaultValue ""
    let repository =
        options.Repository
        |> Git.tryNormalizeRepositoryIdentity
        |> Option.defaultValue options.Repository
    $"{Ansi.Emojis.rocket} Processing tasks" |> Terminal.writeLine
    let buildProgress = Notification.BuildNotification() :> BuildProgress.IBuildProgress
    let executionAttempts = System.Collections.Concurrent.ConcurrentBag<Contracts.BuildExecutionAttempt>()
    let recordExecutionAttempt (attempt: Contracts.BuildExecutionAttempt) =
        let nodeIds =
            graph.Batches
            |> Map.tryFind attempt.TaskId
            |> Option.map Set.toList
            |> Option.defaultValue [ attempt.TaskId ]
        executionAttempts.Add { attempt with NodeIds = nodeIds }
    let executionReport () : Contracts.BuildExecutionReport = {
        Contracts.BuildExecutionReport.MaxRetries = options.MaxRetries
        Attempts = executionAttempts |> Seq.sortBy (fun attempt -> attempt.TaskId, attempt.Attempt) |> Seq.toList }
    use apiBuild = new ApiBuildLifecycle(api, executionReport)
    let flattenBatchProgress =
        options.LogTypes
        |> List.exists (function
            | Contracts.GitHubActions -> true
            | _ -> false)
    // member node id -> batch id
    let memberToBatch =
        graph.Batches
        |> Seq.collect (fun (KeyValue(batchId, members)) ->
            members |> Seq.map (fun nodeId -> nodeId, batchId))
        |> Map.ofSeq

    let execId (nodeId: string) =
        memberToBatch |> Map.tryFind nodeId |> Option.defaultValue nodeId

    // Compute the exact execution closure once. Hash-only references and
    // unrequired cache hits must never generate payload traffic.
    let scheduledExec = HashSet<string>()
    let schedule = ResizeArray<GraphDef.Node * string list>()
    let rec visit nodeId =
        let id = execId nodeId
        if scheduledExec.Add id then
            let node = graph.Nodes[id]
            let dependencies =
                node.Dependencies |> Seq.filter (fun dep -> graph.Nodes[dep].Required) |> List.ofSeq
            dependencies |> List.iter visit
            schedule.Add(node, dependencies)
    graph.RootNodes |> Set.iter visit

    use hub = new Hub(options.MaxConcurrency, backgroundConcurrency = 8) :> IHub
    let downloads = Dictionary<string, ISignal>()
    let prefetch (node: GraphDef.Node) =
        match cache with
        | :? Cache.IOutputPrefetch as reader
            when node.Action = GraphDef.RunAction.Restore &&
                 node.Artifacts = GraphDef.ArtifactMode.Managed &&
                 not node.Outputs.IsEmpty && GraphDef.isRemoteCacheable options node ->
            let key = GraphDef.buildCacheKey node
            let signal = hub.GetSignal<unit>($"prefetch:{key}")
            if downloads.TryAdd(key, signal) then
                hub.SubscribeBackground $"prefetch {node.Id}" [] (fun () ->
                    DiagnosticsTelemetry.recordTask node.Id "prefetch-started"
                    try reader.PrefetchOutputs key
                    with ex -> Log.Warning(ex, "Prefetch failed for {NodeId}; retrying at restore", node.Id)
                    DiagnosticsTelemetry.recordTask node.Id "prefetch-ended"
                    signal.Set())
            Some signal
        | _ -> None

    buildProgress.BuildStarted()
    // Start private downloads during build registration. Only materialization
    // waits for the execution prerequisites and takes workspace locks.
    let prepared =
        schedule |> Seq.map (fun (node, dependencies) ->
            let members = graph.Batches |> Map.tryFind node.Id
            let downloads =
                members |> Option.defaultValue (Set.singleton node.Id)
                |> Seq.choose (fun id -> prefetch graph.Nodes[id]) |> List.ofSeq
            node, dependencies, members, downloads) |> Seq.toArray
    api |> Option.iter (fun api ->
        apiBuild.Start()

        let graphNodes =
            uploadGraph.Nodes.Values
            |> Seq.sortBy (fun node -> node.Id)
            |> Seq.map (fun node ->
                { Contracts.BuildGraphNode.Id = node.Id
                  Contracts.BuildGraphNode.ProjectId = node.ProjectId
                  Contracts.BuildGraphNode.ProjectName = node.ProjectName
                  Contracts.BuildGraphNode.ProjectDir = node.ProjectDir
                  Contracts.BuildGraphNode.Target = node.Target
                  Contracts.BuildGraphNode.Phase = node.Phase
                  Contracts.BuildGraphNode.ProjectHash = node.ProjectHash
                  Contracts.BuildGraphNode.TargetHash = node.TargetHash
                  Contracts.BuildGraphNode.Dependencies = node.Dependencies |> Seq.sort |> List.ofSeq
                  Contracts.BuildGraphNode.PhaseDependencies = node.PhaseDependencies |> Set.toList
                  Contracts.BuildGraphNode.TargetHashResolved = Some node.Provenance.IsSome
                  Contracts.BuildGraphNode.Retryable = node.Retryable
                  Contracts.BuildGraphNode.Transformations = node.Provenance |> Option.map _.Transformations |> Option.defaultValue []
                  Contracts.BuildGraphNode.Artifacts = string node.Artifacts
                  Contracts.BuildGraphNode.Build = string node.Build
                  Contracts.BuildGraphNode.Batch = string node.Batch
                  Contracts.BuildGraphNode.Action = string node.Action
                  Contracts.BuildGraphNode.Required = node.Required
                  Contracts.BuildGraphNode.IsBatchNode = uploadGraph.Batches.ContainsKey(node.Id) })
            |> List.ofSeq
        let graphHash =
            graphNodes
            |> Seq.collect (fun node ->
                seq {
                    yield repository
                    yield node.Id
                    yield node.ProjectId
                    yield node.ProjectName |> Option.defaultValue ""
                    yield node.ProjectDir
                    yield node.Target
                    yield node.Phase |> Option.defaultValue ""
                    yield! node.Dependencies
                    yield node.Artifacts
                    yield node.Build
                    yield node.Batch
                    yield node.Action
                    yield string node.Required
                    yield string node.IsBatchNode
                })
            |> Hash.sha256strings

        api.UploadBuildGraph graphHash graphEnvironment graphNodes)

    let nodeResults = Concurrent.ConcurrentDictionary<string, TaskRequest * TaskStatus>()
    let productionDeclarations = Concurrent.ConcurrentDictionary<string, Contracts.ProvenanceDeclaration>()
    let publications = Concurrent.ConcurrentDictionary<string, ISignal>()
    let carryProduction (node: GraphDef.Node) =
        let logicalNode = uploadGraph.Nodes |> Map.tryFind node.Id |> Option.defaultValue node
        let inputs =
            logicalNode.Dependencies - logicalNode.PhaseDependencies
            |> Set.toList
            |> List.map (fun id ->
                let production =
                    match productionDeclarations.TryGetValue id with
                    | true, production -> Some production
                    | _ ->
                        match graph.Nodes |> Map.tryFind id with
                        | Some dependency when dependency.Action = GraphDef.RunAction.Ignore && dependency.CanReuseCache ->
                            let cached = cache.TryGetSummaryOnly (GraphDef.isRemoteCacheable options dependency) (GraphDef.buildCacheKey dependency)
                            let production = cached |> Option.bind (fun (_, summary) -> if summary.IsSuccessful then summary.Provenance else None)
                            try
                                if cached.IsSome then
                                    api |> Option.iter (fun client -> client.UseArtifact dependency.ProjectHash dependency.TargetHash (production |> Option.map _.ProductionId))
                                production |> Option.iter (fun value -> productionDeclarations[id] <- value)
                                production
                            with :? Contracts.ArtifactUnavailableException -> None
                        | _ -> None
                id, production)
        let production: Contracts.ProvenanceDeclaration = {
            Version = 1; ProducerVersion = Version.version(); ProductionId = Guid.NewGuid().ToString("N"); NodeId = logicalNode.Id
            Transformations = logicalNode.Provenance |> Option.map _.Transformations |> Option.defaultValue []
            Dependencies = inputs |> List.map (fun (id, production) ->
                { NodeId = id; ProductionId = production |> Option.map _.ProductionId }) }
        productionDeclarations[node.Id] <- production
        if api.IsSome then
            publications[production.ProductionId] <- hub.GetSignal<unit>($"reported:{production.ProductionId}")
        Some production

    let acquireTargetLocks taskId progressIds locks =
        if locks |> Set.isEmpty then
            TargetLock.acquire locks
        else
            DiagnosticsTelemetry.recordTask taskId "lock-wait-started"
            progressIds |> Seq.iter buildProgress.TaskWaitingForLock
            try
                let lease = TargetLock.acquire locks
                DiagnosticsTelemetry.recordTask taskId "lock-acquired"
                lease
            with _ ->
                DiagnosticsTelemetry.recordTask taskId "lock-failed"
                reraise()

    let requestFor (node: GraphDef.Node) =
        match node.Action with
        | GraphDef.RunAction.Restore -> TaskRequest.Restore
        | GraphDef.RunAction.Summary -> TaskRequest.Summary
        | GraphDef.RunAction.Exec
        | GraphDef.RunAction.Ignore -> TaskRequest.Exec

    // ----------------------------
    // actions
    // ----------------------------

    let tryUseArtifact (node: GraphDef.Node) =
        try
            let cachedProduction =
                cache.TryGetSummaryOnly (GraphDef.isRemoteCacheable options node) (GraphDef.buildCacheKey node)
                |> Option.bind (snd >> _.Provenance)
            api |> Option.iter (fun api -> api.UseArtifact node.ProjectHash node.TargetHash (cachedProduction |> Option.map _.ProductionId))
            // Only a reuse Insights accepted carries the cached production into dependents.
            cachedProduction |> Option.iter (fun report -> productionDeclarations[node.Id] <- report)
            true
        with :? Contracts.ArtifactUnavailableException ->
            Log.Warning("{NodeId}: Insights no longer has a finalized cache artifact", node.Id)
            false

    let summaryNode (node: GraphDef.Node) =
        DiagnosticsTelemetry.recordTask node.Id "summary-started"
        Log.Debug("{NodeId}: downloading Node Summary", node.Id)
        buildProgress.TaskDownloading node.Id

        let useRemote = GraphDef.isRemoteCacheable options node
        let cacheEntryId = GraphDef.buildCacheKey node

        let status =
            match cache.TryGetSummaryOnly useRemote cacheEntryId with
            | Some (_, summary) ->
                tryUseArtifact node |> ignore
                if summary.IsSuccessful then TaskStatus.Success summary.EndedAt
                else TaskStatus.Failure (summary.EndedAt, $"Restored node {node.Id} with a build in failure state")
            | _ ->
                raiseBugError $"Unable to download build output for {cacheEntryId} for node {node.Id}"

        nodeResults[node.Id] <- (TaskRequest.Summary, status)

        match status with
        | TaskStatus.Success completionDate ->
            hub.GetSignal<DateTime>(node.Id).Set completionDate
            buildProgress.TaskCompleted node.Id true true
        | _ ->
            buildProgress.TaskCompleted node.Id true false
        DiagnosticsTelemetry.recordTask node.Id "summary-ended"

    // Caller owns any target locks. Batch preparation must not signal completion
    // or fall back to individual execution before the native batch runs.
    let restoreOutputs (node: GraphDef.Node) =
        DiagnosticsTelemetry.recordTask node.Id "restore-started"
        Log.Debug("{NodeId}: restoring Node", node.Id)
        buildProgress.TaskDownloading node.Id

        let projectDirectory =
            match node.ProjectDir with
            | FS.Directory d -> d
            | FS.File f -> f |> FS.parentDirectory |> Option.get
            | _ -> "."

        let useRemote = GraphDef.isRemoteCacheable options node
        let cacheEntryId = GraphDef.buildCacheKey node
        let summary = cache.Restore useRemote cacheEntryId node.Outputs projectDirectory
        DiagnosticsTelemetry.recordTask node.Id "restore-ended"
        summary

    // A fatal error can stop the hub accepting new callbacks. Keep ownership
    // of staged entries until a worker actually takes them.
    let staged = Concurrent.ConcurrentDictionary<string, Cache.IEntry>()
    let publish (node: GraphDef.Node) (entry: Cache.IEntry) (summary: Cache.TargetSummary) onCompleted =
        staged[node.Id] <- entry
        hub.SubscribeBackground $"upload {node.Id}" [] (fun () ->
            staged.TryRemove(node.Id) |> ignore
            use entry = entry
            DiagnosticsTelemetry.recordTask node.Id "upload-started"
            buildProgress.TaskUploading node.Id
            let files = entry.Complete summary
            let finish () =
                buildProgress.TaskCompleted node.Id false summary.IsSuccessful
                DiagnosticsTelemetry.recordTask node.Id "upload-ended"
                onCompleted()

            match api, summary.Provenance with
            | Some client, Some declaration ->
                DiagnosticsTelemetry.recordTask node.Id "cache-completed"
                // Only Insights lineage requires parent-first ordering. No worker
                // waits on a signal while holding a cache entry or target lock.
                let parents =
                    declaration.Dependencies |> List.choose (fun input ->
                        input.ProductionId |> Option.bind (fun id ->
                            match publications.TryGetValue id with
                            | true, signal -> Some signal
                            | _ -> None))
                hub.SubscribeBackground $"report {node.Id}" parents (fun () ->
                    DiagnosticsTelemetry.recordTask node.Id "report-started"
                    client.AddArtifact node.ProjectDir node.ProjectName node.Target node.ProjectHash node.TargetHash
                        files summary.IsSuccessful summary.StartedAt summary.EndedAt summary.Provenance
                    publications[declaration.ProductionId].Set()
                    finish())
            | _ -> finish())

    let ready id request status =
        nodeResults[id] <- request, status
        match status with
        | TaskStatus.Success date -> hub.GetSignal<DateTime>(id).Set date
        | _ -> ()

    let rec restoreNode (node: GraphDef.Node) =
        let cacheEntryId = GraphDef.buildCacheKey node
        let restoredSummary =
            let restoreLocks =
                match node.Artifacts with
                | GraphDef.ArtifactMode.Workspace
                | GraphDef.ArtifactMode.Managed when node.Outputs <> Set.empty -> node.Locks
                | _ -> Set.empty
            use _targetLocks = acquireTargetLocks node.Id [ node.Id ] restoreLocks
            restoreOutputs node

        match restoredSummary with
        | Some summary when tryUseArtifact node ->
            let status =
                if summary.IsSuccessful then TaskStatus.Success summary.EndedAt
                else TaskStatus.Failure (summary.EndedAt, $"Restored node {node.Id} with a build in failure state")
            nodeResults[node.Id] <- (TaskRequest.Restore, status)

            match status with
            | TaskStatus.Success completionDate ->
                hub.GetSignal<DateTime>(node.Id).Set completionDate
                buildProgress.TaskCompleted node.Id true true
            | _ ->
                buildProgress.TaskCompleted node.Id true false
        | _ ->
            Log.Warning(
                "{NodeId}: cached artifact {CacheEntryId} is unavailable; executing the target instead",
                node.Id,
                cacheEntryId)
            DiagnosticsTelemetry.recordTask node.Id "restore-missed"
            // Restores run on the background queue; execute on the normal queue so
            // fallback builds honor MaxConcurrency and stop after a fatal error.
            hub.Subscribe $"{node.Id} restore fallback" [] (fun () -> execNode node)

    and execNode (node: GraphDef.Node) =
        use _targetLocks = acquireTargetLocks node.Id [ node.Id ] node.Locks
        DiagnosticsTelemetry.recordTask node.Id "execution-started"
        let startedAt = DateTime.UtcNow
        Log.Debug("{NodeId}: executing Node", node.Id)
        buildProgress.TaskBuilding node.Id

        let projectDirectory = node.ProjectDir
        let useRemote = GraphDef.isRemoteCacheable options node
        let cacheEntryId = GraphDef.buildCacheKey node
        let cacheEntry = cache.GetEntry useRemote cacheEntryId

        let successful, lastStatusCode, operationAttempts =
            try execCommandsWithRetryReporting recordExecutionAttempt node cacheEntry options projectDirectory options.HomeDir options.TmpDir
            with exn ->
                cacheEntry.Dispose()
                nodeResults[node.Id] <- (TaskRequest.Exec, TaskStatus.Failure (DateTime.UtcNow, $"{exn}"))
                DiagnosticsTelemetry.recordTask node.Id "execution-failed"
                Log.Error(exn, "{NodeId}: Execution failed with exception", node.Id)
                reraise()

        let outputState =
            try
                match node.Artifacts with
                | GraphDef.ArtifactMode.Workspace
                | GraphDef.ArtifactMode.Managed when node.Outputs <> Set.empty ->
                    let newFiles = IO.enumerateOutputFiles node.Outputs projectDirectory
                    cacheEntry.StoreOutputs projectDirectory newFiles
                | _ -> Cache.OutputState.NotManaged
            with _ ->
                cacheEntry.Dispose()
                reraise()

        let endedAt = DateTime.UtcNow
        DiagnosticsTelemetry.recordTask node.Id "execution-ended"

        let provenance =
            try carryProduction node
            with _ ->
                cacheEntry.Dispose()
                reraise()
        let summary =
            { Cache.TargetSummary.Provenance = provenance
              Cache.TargetSummary.Project = node.ProjectDir
              Cache.TargetSummary.Target = node.Target
              Cache.TargetSummary.Operations = operationAttempts
              Cache.TargetSummary.Outputs = outputState
              Cache.TargetSummary.IsSuccessful = successful
              Cache.TargetSummary.StartedAt = startedAt
              Cache.TargetSummary.EndedAt = endedAt
              Cache.TargetSummary.Duration = endedAt - startedAt
              Cache.TargetSummary.Cache = node.Artifacts }
        let status =
            if successful then TaskStatus.Success endedAt
            else TaskStatus.Failure (endedAt, $"{node.Id} failed with exit code {lastStatusCode}")
        publish node cacheEntry summary ignore
        ready node.Id TaskRequest.Exec status

    let batchExecNode (batchNode: GraphDef.Node) =
        let batchId = batchNode.Id
        let members = graph.Batches[batchId]
        let progressIds = if flattenBatchProgress then members else Set [ batchNode.Id ]
        use _targetLocks = acquireTargetLocks batchNode.Id progressIds batchNode.Locks
        DiagnosticsTelemetry.recordTask batchNode.Id "batch-started"
        let startedAt = DateTime.UtcNow
        Log.Debug("{NodeId}: executing batch", batchNode.Id)
        if not flattenBatchProgress then
            buildProgress.TaskBuilding batchNode.Id

        // Prepare every cache hit before the native command can inspect outputs.
        // The batch already owns the union of its members' target locks.
        // Restored members keep their cached result whatever the batch outcome.
        let restoredMembers =
            members
            |> Seq.choose (fun nodeId ->
                let node = graph.Nodes[nodeId]
                match node.Action with
                | GraphDef.RunAction.Restore ->
                    match restoreOutputs node with
                    | Some summary when summary.IsSuccessful && tryUseArtifact node -> Some (nodeId, summary.EndedAt)
                    | _ ->
                        Log.Warning("{NodeId}: cached artifact is unavailable; executing the member in the batch instead", node.Id)
                        DiagnosticsTelemetry.recordTask node.Id "restore-missed"
                        None
                | _ -> None)
            |> Map.ofSeq

        let cacheEntries =
            members
            |> Seq.map (fun nodeId ->
                let node = graph.Nodes[nodeId]
                let cacheEntry =
                    if restoredMembers.ContainsKey nodeId then None
                    else
                        let useRemote = GraphDef.isRemoteCacheable options node
                        let cacheEntryId = GraphDef.buildCacheKey node
                        cache.GetEntry useRemote cacheEntryId |> Some

                buildProgress.TaskBuilding node.Id
                node.Id, cacheEntry)
            |> Map.ofSeq

        let batchCacheEntryId = GraphDef.buildCacheKey batchNode
        use batchCacheEntry = cache.GetEntry false batchCacheEntryId

        let successful, lastStatusCode, operationAttempts =
            try execCommandsWithRetryReporting recordExecutionAttempt batchNode batchCacheEntry options batchNode.ProjectDir options.HomeDir options.TmpDir
            with exn ->
                cacheEntries
                |> Map.iter (fun _ entry -> entry |> Option.iter (fun entry -> entry.Dispose()))
                cacheEntries
                |> Map.iter (fun nodeId entry ->
                    match entry with
                    | Some _ -> nodeResults[nodeId] <- (TaskRequest.Exec, TaskStatus.Failure (DateTime.UtcNow, $"{exn}"))
                    | None -> nodeResults[nodeId] <- (TaskRequest.Restore, TaskStatus.Success restoredMembers[nodeId]))
                DiagnosticsTelemetry.recordTask batchNode.Id "batch-failed"
                Log.Error(exn, "{NodeId}: Execution failed with exception", batchNode.Id)
                reraise()

        let endedAt = DateTime.UtcNow
        DiagnosticsTelemetry.recordTask batchNode.Id "batch-ended"
        let duration = (endedAt - startedAt).Ticks / (members.Count |> int64) |> TimeSpan

        let status =
            if successful then TaskStatus.Success endedAt
            else TaskStatus.Failure (endedAt, $"{batchNode.Id} failed with exit code {lastStatusCode}")

        // A batch is one execution, but its logical members retain content lineage.
        let preparedReports = System.Collections.Generic.HashSet<string>()
        let rec prepareReport nodeId =
            if preparedReports.Add nodeId then
                let logicalNode = uploadGraph.Nodes |> Map.tryFind nodeId |> Option.defaultValue graph.Nodes[nodeId]
                for dependencyId in logicalNode.Dependencies - logicalNode.PhaseDependencies do
                    if members.Contains dependencyId then prepareReport dependencyId
                if cacheEntries[nodeId].IsSome then
                    carryProduction graph.Nodes[nodeId] |> ignore

        // Snapshot outputs and stage logs while the batch still owns its target locks.
        let preparedEntries =
            try
                members |> Set.iter prepareReport
                cacheEntries
                |> Map.map (fun nodeId cacheEntry ->
                    let node = graph.Nodes[nodeId]
                    match cacheEntry with
                    | None -> None
                    | Some cacheEntry ->
                        let logs = operationAttempts |> List.collect id |> List.map (fun stepLog -> stepLog.Log)
                        cacheEntry.StoreLogs logs

                        let outputState =
                            match node.Artifacts with
                            | GraphDef.ArtifactMode.Workspace
                            | GraphDef.ArtifactMode.Managed when node.Outputs <> Set.empty ->
                                let newFiles = IO.enumerateOutputFiles node.Outputs node.ProjectDir
                                cacheEntry.StoreOutputs node.ProjectDir newFiles
                            | _ -> Cache.OutputState.NotManaged

                        let summary =
                            { Cache.TargetSummary.Provenance = Some productionDeclarations[node.Id]
                              Cache.TargetSummary.Project = node.ProjectDir
                              Cache.TargetSummary.Target = node.Target
                              Cache.TargetSummary.Operations = operationAttempts
                              Cache.TargetSummary.Outputs = outputState
                              Cache.TargetSummary.IsSuccessful = successful
                              Cache.TargetSummary.StartedAt = startedAt
                              Cache.TargetSummary.EndedAt = endedAt
                              Cache.TargetSummary.Duration = duration
                              Cache.TargetSummary.Cache = node.Artifacts }

                        Some (cacheEntry, summary))
            with _ ->
                cacheEntries
                |> Map.iter (fun _ entry -> entry |> Option.iter (fun entry -> entry.Dispose()))
                DiagnosticsTelemetry.recordTask batchNode.Id "finalization-failed"
                reraise()

        DiagnosticsTelemetry.recordTask batchNode.Id "finalization-started"
        // Complete cache publication asynchronously after member data is safely staged.
        let mutable pendingFinalizations = preparedEntries.Count
        let completeBatchFinalization () =
            if Threading.Interlocked.Decrement(&pendingFinalizations) = 0 then
                DiagnosticsTelemetry.recordTask batchNode.Id "finalization-ended"
                match status with
                | TaskStatus.Success _ ->
                    Log.Debug("{NodeId} is successful", batchNode.Id)
                    if not flattenBatchProgress then
                        buildProgress.TaskCompleted batchNode.Id false true
                | _ ->
                    Log.Debug("{NodeId} has failed", batchNode.Id)
                    if not flattenBatchProgress then
                        buildProgress.TaskCompleted batchNode.Id false false

        // Every member has been snapshotted under the batch locks. Reused
        // members remain successful even when the native batch failed.
        for KeyValue(nodeId, preparedEntry) in preparedEntries do
            match preparedEntry with
            | None ->
                ready nodeId TaskRequest.Restore (TaskStatus.Success restoredMembers[nodeId])
                buildProgress.TaskCompleted nodeId true true
                completeBatchFinalization()
            | Some (cacheEntry, summary) ->
                publish graph.Nodes[nodeId] cacheEntry summary completeBatchFinalization
                ready nodeId TaskRequest.Exec status

    for targetNode, dependencies, membersOpt, downloadSignals in prepared do
        let id = targetNode.Id
        DiagnosticsTelemetry.recordTask id "scheduled"
        let schedDependencies =
            downloadSignals @ (dependencies |> List.map hub.GetSignal<DateTime>)

        let subscribe =
            match targetNode.Action with
            | GraphDef.RunAction.Exec -> hub.Subscribe
            | GraphDef.RunAction.Restore -> hub.SubscribeBackground
            | GraphDef.RunAction.Summary -> hub.SubscribeBackground
            | GraphDef.RunAction.Ignore -> hub.SubscribeBackground

        subscribe targetNode.Id schedDependencies (fun () ->
            DiagnosticsTelemetry.recordTask id "ready"
            let batchSchedule = buildBatchSchedule flattenBatchProgress graph targetNode membersOpt
            buildProgress.BatchScheduled batchSchedule

            match targetNode.Action with
            | GraphDef.RunAction.Exec ->
                let action = if membersOpt.IsSome then batchExecNode else execNode
                action targetNode
            | GraphDef.RunAction.Restore -> restoreNode targetNode
            | GraphDef.RunAction.Summary -> summaryNode targetNode
            | GraphDef.RunAction.Ignore -> ()
        )

    let status =
        try hub.WaitCompletion()
        finally
            for entry in staged.Values do entry.Dispose()

    let buildSummary () =
        let allNodeStatus =
            let getDependencyStatus _ (node: GraphDef.Node) =
                match nodeResults.TryGetValue node.Id with
                | true, (request, st) ->
                    { NodeInfo.Provenance = (match productionDeclarations.TryGetValue node.Id with | true, report -> Some report | _ -> None)
                      NodeInfo.Request = request
                      NodeInfo.Status = st
                      NodeInfo.Project = node.ProjectDir
                      NodeInfo.Target = node.Target
                      NodeInfo.ProjectHash = node.ProjectHash
                      NodeInfo.TargetHash = node.TargetHash }
                    |> Some
                | _ -> None

            graph.Nodes |> Map.choose getDependencyStatus

        let nodeStatus =
            allNodeStatus
            |> Map.filter (fun nodeId _ -> graph.Batches |> Map.containsKey nodeId |> not)

        let isSuccess =
            graph.RootNodes
            |> Set.forall (fun nodeId ->
                match nodeStatus |> Map.tryFind nodeId with
                | Some info -> info.Status.IsSuccess
                | _ -> false)

        { Summary.Commit = options.HeadCommit.Sha
          Summary.BranchOrTag = options.BranchOrTag
          Summary.StartedAt = startedAt
          Summary.EndedAt = DateTime.UtcNow
          Summary.IsSuccess = isSuccess
          Summary.Targets = options.Targets
          Summary.Nodes = nodeStatus }

    try
        match status with
        | Status.Ok -> Log.Debug("Build successful")
        | Status.UnfulfilledSubscription (subscription, signals) ->
            let unraisedSignals = signals |> String.join ","
            Log.Debug("Task '{Subscription}' was blocked by '{UnraisedSignals}'", subscription, unraisedSignals)

            graph.Nodes
            |> Map.iter (fun nodeId node ->
                let executionId = execId nodeId
                let isBatchNode = graph.Batches |> Map.containsKey nodeId
                let wasScheduled = scheduledExec.Contains executionId
                let hasResult = nodeResults.ContainsKey nodeId

                if not isBatchNode && wasScheduled && not hasResult then
                    let executionNode = graph.Nodes[executionId]
                    let blockers =
                        executionNode.Dependencies
                        |> Seq.filter (fun dependencyId -> graph.Nodes[dependencyId].Required)
                        |> Seq.filter (fun dependencyId ->
                            match nodeResults.TryGetValue dependencyId with
                            | true, (_, status) -> not status.IsSuccess
                            | _ -> true)
                        |> Seq.sort
                        |> List.ofSeq

                    nodeResults[nodeId] <-
                        (requestFor node, TaskStatus.Blocked (DateTime.UtcNow, blockers))
                    DiagnosticsTelemetry.recordTask nodeId "blocked")
        | Status.SubscriptionError edi ->
            Log.Fatal(edi.SourceException, "Build failed")
            raise (RunFailure(buildSummary (), edi.SourceException))
    finally
        // The notification is terminal: all queued task updates and synthesized blocked
        // outcomes must exist before the renderer is stopped, including exceptional runs.
        buildProgress.BuildCompleted()

    if nodeResults.Count = 0 then
        $" {Ansi.Styles.green}{Ansi.Emojis.arrow}{Ansi.Styles.reset} Everything's up to date"
        |> Terminal.writeLine

    let buildInfo = buildSummary ()

    apiBuild.Complete(buildInfo.IsSuccess)
    buildInfo

let loadSummary (options: ConfigOptions.Options) (cache: Cache.ICache) (graph: GraphDef.Graph) =
    let startedAt = DateTime.UtcNow

    let nodeStatus =
        let getDependencyStatus _ (node: GraphDef.Node) =
            let cacheEntryId = GraphDef.buildCacheKey node
            let useRemote = node.CanReuseCache && not options.LocalOnly
            match cache.TryGetSummary useRemote cacheEntryId with
            | Some summary ->
                let status =
                    if summary.IsSuccessful then TaskStatus.Success summary.EndedAt
                    else TaskStatus.Failure (summary.EndedAt, "logs")

                { NodeInfo.Provenance = summary.Provenance
                  NodeInfo.Request =
                    if summary.IsSuccessful then TaskRequest.Restore
                    else TaskRequest.Summary
                  NodeInfo.Status = status
                  NodeInfo.Project = node.ProjectDir
                  NodeInfo.Target = node.Target
                  NodeInfo.ProjectHash = node.ProjectHash
                  NodeInfo.TargetHash = node.TargetHash }
                |> Some
            | _ -> None

        graph.Nodes |> Map.choose getDependencyStatus

    let isSuccess =
        graph.RootNodes
        |> Set.forall (fun nodeId ->
            match nodeStatus |> Map.tryFind nodeId with
            | Some info -> info.Status.IsSuccess
            | _ -> false)

    let headCommit = options.HeadCommit
    let branchOrTag = options.BranchOrTag
    let endedAt = DateTime.UtcNow

    { Summary.Commit = headCommit.Sha
      Summary.BranchOrTag = branchOrTag
      Summary.StartedAt = startedAt
      Summary.EndedAt = endedAt
      Summary.IsSuccess = isSuccess
      Summary.Targets = options.Targets
      Summary.Nodes = nodeStatus }
