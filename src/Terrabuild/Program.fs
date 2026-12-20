open Argu
open CLI
open System
open Serilog
open Errors
open Collections
open Environment
open System.IO
open System.Runtime.InteropServices
open Humanizer





[<RequireQualifiedAccess>]
type RunTargetOptions = {
    Workspace: string
    RunResultFile: string option
    BaseCommit: string option
    DryRun: bool
    RestoreOutputs: bool
    Debug: bool
    MaxConcurrency: int
    Force: bool
    Retry: bool
    MaxRetries: int
    LocalOnly: bool
    StartedAt: DateTime
    IsLog: bool
    Targets: string set
    Configuration: string option
    Environment: string option
    Note: string option
    GroupId: string option
    Label: string option
    Types: string set option
    Labels: string set option
    Projects: string set option
    Variables: Map<string, string>
    Engine: Engine option
}

[<RequireQualifiedAccess>]
type RunResult = {
    Status: string
    Targets: string list
    StartedAt: DateTime
    EndedAt: DateTime
    Results: Map<string, string>
}

[<RequireQualifiedAccess>]
type ImpactResult = {
    Base: string
    Head: string
    Targets: string list
    Impacts: Map<string, string>
}

type private PreparedRunTarget = {
    ReportLinks: unit -> Logs.InsightsLinks option
    RunOptions: RunTargetOptions
    Options: ConfigOptions.Options
    Configuration: Configuration.Workspace
    Cache: Cache.ICache
    Api: Contracts.IApiClient option
    FullGraph: GraphDef.Graph
    SourceGraph: GraphDef.Graph
    ResolvedGraph: GraphDef.Graph
    Graph: GraphDef.Graph
}

let private buildResultKey (projectName: string) (target: string) =
    $"{projectName |> String.toLower}:{target}"

let graphEnvironmentKey (options: ConfigOptions.Options) =
    options.Environment |> Option.defaultValue ""

let normalizeTargetNames (targets: string seq) =
    targets
    |> Seq.map (fun target ->
        if target.StartsWith("-", StringComparison.Ordinal) then
            raiseInvalidArg $"Unknown option '{target}'."
        target |> String.toLower)

let getImpactBaseGraph (api: Contracts.IApiClient) (options: ConfigOptions.Options) (baseCommit: string) =
    api.GetCommitGraph options.Repository baseCommit (graphEnvironmentKey options)

// Impact must allow targets removed from HEAD: their baseline nodes still need reporting.
let buildImpactNodes (options: ConfigOptions.Options) (configuration: Configuration.Workspace) =
    let existingTargets = options.Targets |> Set.filter configuration.Targets.ContainsKey
    GraphPipeline.Node.build { options with Targets = existingTargets } configuration

// Insights stores the full workspace graph. Compare only the requested roots and their
// dependency closure, just as Selection does for HEAD. Include deleted projects when
// no project filter is active; filtered selection requires current project metadata.
let selectImpactBaseGraph (options: ConfigOptions.Options) (configuration: Configuration.Workspace) (graph: Contracts.CommitGraph) =
    let knownTargets = (configuration.Targets |> Map.keys |> Set.ofSeq) + (graph.Nodes |> Seq.map _.Target |> Set.ofSeq)
    let unknownTargets = options.Targets - knownTargets
    if not unknownTargets.IsEmpty then
        let unknown = unknownTargets |> String.join ", "
        raiseInvalidArg $"Target(s) {unknown} are not defined at HEAD or in the impact baseline."
    let nodes =
        graph.Nodes
        |> Seq.filter (fun node -> not node.IsBatchNode)
        |> Seq.map (fun node -> node.Id, node)
        |> Map.ofSeq
    let unfiltered = options.Projects.IsNone && options.Types.IsNone && options.Labels.IsNone
    let roots =
        nodes
        |> Map.values
        |> Seq.filter (fun node ->
            options.Targets.Contains node.Target
            && (unfiltered || configuration.SelectedProjects.Contains node.ProjectId))
        |> Seq.map _.Id
    let selected = System.Collections.Generic.HashSet<string>()
    let pending = System.Collections.Generic.Stack<string>(roots)
    while pending.Count > 0 do
        let id = pending.Pop()
        if selected.Add id then
            match nodes |> Map.tryFind id with
            | Some node -> node.Dependencies |> List.iter pending.Push
            | None -> ()
    { graph with Nodes = nodes |> Map.values |> Seq.filter (fun node -> selected.Contains node.Id) |> Seq.toList }

let private mergeRunResultStatus currentStatus nextStatus =
    let priority status =
        match status with
        | "failure" -> 2
        | "success" -> 1
        | _ -> 0

    if priority nextStatus > priority currentStatus then nextStatus
    else currentStatus

let buildRunResult (graph: GraphDef.Graph) (summary: Runner.Summary) =
    let results =
        graph.Nodes
        |> Map.values
        |> Seq.fold (fun state node ->
            match node.ProjectName with
            | Some projectName ->
                let key = buildResultKey projectName node.Target
                let status =
                    match summary.Nodes |> Map.tryFind node.Id with
                    | Some nodeSummary when nodeSummary.Status.IsSuccess -> "success"
                    | Some _ -> "failure"
                    | None -> "ignored"

                let aggregated =
                    match state |> Map.tryFind key with
                    | Some existing -> mergeRunResultStatus existing status
                    | None -> status

                state |> Map.add key aggregated
            | None -> state
        ) Map.empty

    { RunResult.Status = if summary.IsSuccess then "success" else "failure"
      RunResult.Targets = summary.Targets |> Set.toList
      RunResult.StartedAt = summary.StartedAt
      RunResult.EndedAt = summary.EndedAt
      RunResult.Results = results }

// Both inputs must describe resolved logical targets, before cache decisions and batching.
// A Merkle hash already incorporates dependency identities, so no propagation pass is needed.
let buildImpactResult (baseCommit: string) (headCommit: Contracts.Commit) (targets: string set) (currentGraph: GraphDef.Graph) (baseGraph: Contracts.CommitGraph) =
    let currentHashes =
        currentGraph.Nodes
        |> Map.values
        |> Seq.filter (fun node -> not (currentGraph.Batches.ContainsKey node.Id))
        |> Seq.choose (fun node ->
            node.ProjectName
            |> Option.map (fun projectName -> buildResultKey projectName node.Target, node.TargetHash))
        |> Seq.groupBy fst
        |> Seq.map (fun (key, nodes) -> key, nodes |> Seq.map snd |> Set.ofSeq)
        |> Map.ofSeq

    let baseHashes =
        baseGraph.Nodes
        |> Seq.filter (fun node -> not node.IsBatchNode)
        |> Seq.choose (fun node ->
            node.ProjectName
            |> Option.map (fun projectName ->
                if node.TargetHashResolved <> Some true || String.IsNullOrWhiteSpace node.TargetHash then
                    raiseInvalidArg $"Impact baseline '{baseCommit}' has no resolved target hash for '{buildResultKey projectName node.Target}'. Record a build of the requested targets at the base commit before comparing impact."
                buildResultKey projectName node.Target, node.TargetHash))
        |> Seq.groupBy fst
        |> Seq.map (fun (key, nodes) -> key, nodes |> Seq.map snd |> Set.ofSeq)
        |> Map.ofSeq

    let keys = (currentHashes |> Map.keys |> Set.ofSeq) + (baseHashes |> Map.keys |> Set.ofSeq)
    let impacts =
        keys
        |> Seq.choose (fun key ->
            let current = currentHashes |> Map.tryFind key |> Option.defaultValue Set.empty
            let baseline = baseHashes |> Map.tryFind key |> Option.defaultValue Set.empty
            if current = baseline then None else Some (key, "changed"))
        |> Map.ofSeq

    { ImpactResult.Base = baseCommit
      ImpactResult.Head = headCommit.Sha
      ImpactResult.Targets = targets |> Set.toList
      ImpactResult.Impacts = impacts }

// Keep logical inputs separate from scheduling edges. These hashes precede
// platform resolution and must never be treated as resolved cache keys.
let discoveryReport (options: ConfigOptions.Options) (config: Configuration.Workspace) (graph: GraphDef.Graph) =
    let projects =
        config.Projects |> Map.values |> Seq.map (fun p ->
            let files =
                p.Files |> Seq.map (fun file ->
                    let path = Path.GetFullPath(Path.Combine(options.Workspace, p.Directory, file))
                    Path.GetRelativePath(options.Workspace, path).Replace('\\', '/'))
                |> Seq.sort |> List.ofSeq
            {| Id = p.Id; Name = p.Name; Directory = p.Directory; ProjectHash = p.Hash
               Files = files; Dependencies = Set.toList p.Dependencies |})
        |> List.ofSeq
    let nodes =
        graph.Nodes |> Map.values |> Seq.map (fun n ->
            {| Id = n.Id; ProjectId = n.ProjectId; Target = n.Target; Phase = n.Phase
               Dependencies = Set.toList (n.Dependencies - n.PhaseDependencies)
               PhaseDependencies = Set.toList n.PhaseDependencies
               HashOnly = n.HashOnly |> Map.keys |> List.ofSeq
               Outputs = Set.toList n.Outputs; DeclaredHash = n.TargetHash |})
        |> List.ofSeq
    {| SchemaVersion = 1; Configuration = options.Configuration; Environment = options.Environment
       Projects = projects; Nodes = nodes |}

let writeRunResultFile (filePath: string) (graph: GraphDef.Graph) (summary: Runner.Summary) =
    match Path.GetDirectoryName(filePath) with
    | null -> ()
    | outputDir when String.IsNullOrWhiteSpace(outputDir) -> ()
    | outputDir -> IO.createDirectory outputDir

    buildRunResult graph summary
    |> Json.Serialize
    |> IO.writeTextFile filePath

let writeImpactResultFile (filePath: string) (impactResult: ImpactResult) =
    match Path.GetDirectoryName(filePath) with
    | null -> ()
    | outputDir when String.IsNullOrWhiteSpace(outputDir) -> ()
    | outputDir -> IO.createDirectory outputDir

    impactResult
    |> Json.Serialize
    |> IO.writeTextFile filePath

let tryWriteRunResultFile (filePath: string option) (graph: GraphDef.Graph) (summary: Runner.Summary) =
    filePath |> Option.iter (fun path -> writeRunResultFile path graph summary)


let launchDir = currentDir()

let cleanup() =
    Exec.cleanup()
    Environment.CurrentDirectory <- launchDir
    Terminal.unmute()
    Terminal.showCursor()

Console.CancelKeyPress.Add(fun _ -> cleanup())
AppDomain.CurrentDomain.ProcessExit.Add(fun _ -> cleanup())


let rec findWorkspace dir =
    if FS.combinePath dir "WORKSPACE" |> File.Exists then
        Some dir
    else
        dir |> FS.parentDirectory |> Option.bind findWorkspace

let internal resolveLoginWorkspace dir (loginArgs: ParseResults<LoginArgs>) =
    match loginArgs.TryGetResult(LoginArgs.Workspace) with
    | Some id -> id
    | None ->
        let root =
            findWorkspace dir
            |> Option.defaultWith (fun () -> raiseInvalidArg "No WORKSPACE file found. Pass --workspace <id> or run login from a workspace.")
        let path = FS.combinePath root "WORKSPACE"
        let config = path |> IO.readTextFile |> Terrabuild.Configuration.FrontEnd.Workspace.parseWithSource path
        config.Workspace.Id
        |> Option.filter (fun id -> not (String.IsNullOrWhiteSpace(id)))
        |> Option.defaultWith (fun () -> raiseInvalidArg $"No workspace ID declared in '{path}'. Set workspace.id or pass --workspace <id>.")

let internal runWithFailureDiagnostic writeDiagnostic action =
    try
        action ()
    with ex ->
        writeDiagnostic "failure" "partial" (Some ex.Message)
        reraise()

let internal getMaxRetries (runArgs: ParseResults<RunArgs>) =
    let maxRetries = runArgs.GetResult(RunArgs.Max_Retries, defaultValue = 1)
    if maxRetries < 0 then raiseInvalidArg "--max-retries must be non-negative."
    maxRetries

let private processWorkspaceCommandLine (parser: ArgumentParser<TerrabuildArgs>) (result: ParseResults<TerrabuildArgs>) =
    use _profileLease =
        if result.Contains(TerrabuildArgs.Clear) then Cache.acquireProfileClearLease()
        elif result.Contains(TerrabuildArgs.Console) then { new IDisposable with member _.Dispose() = () }
        else Cache.acquireProfileUsage()
    Cache.createDirectories()
    Exec.reapContainers()

    let debug = result.Contains(TerrabuildArgs.Debug)
    let log = result.Contains(TerrabuildArgs.Log)
    let runId = Guid.NewGuid()

    let logFile name = FS.combinePath launchDir $"terrabuild-debug.{name}"

    if log || debug then
        Directory.EnumerateFiles(launchDir, "terrabuild-debug.*")
        |> Seq.iter File.Delete
        let loggerBuilder = LoggerConfiguration().WriteTo.File(logFile "log")
        let loggerBuilder =
            if debug then loggerBuilder.MinimumLevel.Debug()
            else loggerBuilder
        Log.Logger <- loggerBuilder.CreateLogger()
        Log.Debug("====[ Start ]========================================================")
        Log.Debug("Terrabuild: {Version}", Version.informalVersion())
        Log.Debug("Environment: {OSDescription}, {OSArchitecture}, {Version}", RuntimeInformation.OSDescription, RuntimeInformation.OSArchitecture, Environment.Version)

    DiagnosticsTelemetry.reset debug

    let workspaceOptions (runOptions: RunTargetOptions) =
        System.Environment.CurrentDirectory <- runOptions.Workspace
        Log.Debug("Changing current directory to {directory}", runOptions.Workspace)
        Log.Debug("ProcessorCount = {procCount}", Environment.ProcessorCount)
        Terrabuild.Scripting.resetPerformanceMetrics()
        let homeDir = Cache.createHome()
        let tmpDir = Cache.createTmp()
        let sharedDir = ".terrabuild"
        IO.createDirectory sharedDir

        let sourceControl = SourceControls.Factory.create()

        let options = {
            ConfigOptions.Options.Workspace = runOptions.Workspace
            ConfigOptions.Options.HomeDir = homeDir
            ConfigOptions.Options.TmpDir = tmpDir
            ConfigOptions.Options.SharedDir = sharedDir
            ConfigOptions.Options.DryRun = runOptions.DryRun
            ConfigOptions.Options.Debug = runOptions.Debug
            ConfigOptions.Options.MaxConcurrency = runOptions.MaxConcurrency
            ConfigOptions.Options.Force = runOptions.Force
            ConfigOptions.Options.Retry = runOptions.Retry
            ConfigOptions.Options.MaxRetries = runOptions.MaxRetries
            ConfigOptions.Options.LocalOnly = runOptions.LocalOnly
            ConfigOptions.Options.StartedAt = runOptions.StartedAt
            ConfigOptions.Options.Targets = runOptions.Targets
            ConfigOptions.Options.LogTypes = sourceControl.LogTypes
            ConfigOptions.Options.Configuration = runOptions.Configuration
            ConfigOptions.Options.Environment = runOptions.Environment
            ConfigOptions.Options.Note = runOptions.Note
            ConfigOptions.Options.GroupId = runOptions.GroupId
            ConfigOptions.Options.Label = runOptions.Label
            ConfigOptions.Options.Types = runOptions.Types
            ConfigOptions.Options.Labels = runOptions.Labels
            ConfigOptions.Options.Projects = runOptions.Projects
            ConfigOptions.Options.Variables = runOptions.Variables
            ConfigOptions.Options.Engine =
                match runOptions.Engine with
                | None | Some Engine.Docker -> ConfigOptions.Engine.Docker
                | Some Engine.Podman -> ConfigOptions.Engine.Podman
                | Some Engine.Host -> ConfigOptions.Engine.Host
            ConfigOptions.Options.HeadCommit = sourceControl.HeadCommit
            ConfigOptions.Options.CommitLog = sourceControl.CommitLog
            ConfigOptions.Options.BranchOrTag = sourceControl.BranchOrTag
            ConfigOptions.Options.Repository = sourceControl.Repository
            ConfigOptions.Options.Run = sourceControl.Run
        }

        options

    let prepareRunTarget enforceEnvironmentSensitivity preferPublisher runOptions =
        let options = workspaceOptions runOptions
        let runPhase phaseName run =
            let startedOffset = DiagnosticsTelemetry.offsetMs()
            let startedAt = DateTime.UtcNow
            let result = run ()
            let duration = DateTime.UtcNow - startedAt
            DiagnosticsTelemetry.recordPhase phaseName startedOffset duration.TotalMilliseconds
            if options.Debug then
                Log.Debug("Phase '{PhaseName}' duration: {DurationMs}ms", phaseName, Math.Round(duration.TotalMilliseconds, 2))
            result

        Log.Debug("====[ Configuration ]========================================================")
        let options, config = runPhase "configuration" (fun () -> Configuration.read options)

        let writeDiagnostic fullGraph selectedGraph resolvedGraph finalGraph summary status completeness error =
            if options.Debug then
                Diagnostics.tryWrite (logFile "json") {
                    Diagnostics.Context.Options = options
                    Configuration = Some config
                    FullGraph = fullGraph
                    SelectedGraph = selectedGraph
                    ResolvedGraph = resolvedGraph
                    FinalGraph = finalGraph
                    Cache = None
                    Summary = summary
                    Status = status
                    Completeness = completeness
                    Error = error
                }

        let mutable diagnosticFullGraph = None
        let mutable diagnosticSelectedGraph = None
        let mutable diagnosticResolvedGraph = None
        let mutable diagnosticFinalGraph = None

        let checkpoint fullGraph selectedGraph resolvedGraph finalGraph summary status completeness error =
            diagnosticFullGraph <- fullGraph
            diagnosticSelectedGraph <- selectedGraph
            diagnosticResolvedGraph <- resolvedGraph
            diagnosticFinalGraph <- finalGraph
            writeDiagnostic fullGraph selectedGraph resolvedGraph finalGraph summary status completeness error

        let runPreparation action =
            runWithFailureDiagnostic
                (fun status completeness error ->
                    writeDiagnostic
                        diagnosticFullGraph
                        diagnosticSelectedGraph
                        diagnosticResolvedGraph
                        diagnosticFinalGraph
                        None
                        status
                        completeness
                        error)
                action

        checkpoint None None None None None "preparing" "partial" None

        let noReport () = None
        let api, cache, reportLinks =
            runPreparation (fun () ->
                let local cacheScope =
                    let cache = Cache.Cache(Storages.Factory.create (), None, ?cacheScope = cacheScope)
                    None, (cache :> Cache.ICache), noReport
                match options.LocalOnly, config.Id with
                | true, _ | _, None -> local None
                | false, Some _ when String.IsNullOrWhiteSpace(options.Repository) -> local None
                | false, Some workspaceId ->
                    let origin = Api.Endpoint.origin ()
                    let fallback () = local (WorkspaceArtifacts.cachedScope origin workspaceId options.Repository)
                    try
                        let session = Insights.session origin
                        let ciAuth = if session.IsNone || preferPublisher then Auth.readAuth workspaceId else None
                        match WorkspaceArtifacts.connect origin workspaceId options.Repository ciAuth session with
                        | Some (storage, cacheScope, canWrite, token, repositoryId, generation) ->
                            $" {Ansi.Styles.green}{Ansi.Emojis.arrow}{Ansi.Styles.reset} Connected to Insights" |> Terminal.writeLine
                            let api, reportLinks =
                                if canWrite || runOptions.BaseCommit.IsSome then
                                    let client = Api.Client(workspaceId, token, options, repositoryId)
                                    (storage :?> Contracts.IWorkspaceStorage).BindBuild(fun () -> client.BuildId)
                                    let reportLinks () : Logs.InsightsLinks option =
                                        client.StartedBuildId |> Option.map (fun buildId ->
                                            let host =
                                                if origin.Host.StartsWith("api.") || origin.Host.StartsWith("api-") then
                                                    "insights" + origin.Host.Substring(3)
                                                else origin.Host
                                            let web = UriBuilder(origin, Host = host)
                                            if origin.IsLoopback && origin.Port = 8787 then web.Port <- 5173
                                            let workspace = $"{web.Uri}w/{Uri.EscapeDataString workspaceId}"
                                            { Logs.InsightsLinks.Build = $"{workspace}/builds/{Uri.EscapeDataString buildId}"
                                              Log = fun entry production ->
                                                generation entry production
                                                |> Option.map (fun id -> $"{workspace}/logs/{repositoryId}/{id}") })
                                    Some (client :> Contracts.IApiClient), reportLinks
                                else None, noReport
                            let cache = Cache.Cache(storage, None, allowRemoteWrites = canWrite, cacheScope = cacheScope)
                            api, (cache :> Cache.ICache), reportLinks
                        | None -> fallback ()
                    with
                    | :? TerrabuildException as ex ->
                        eprintfn "%s Using local cache." ex.Message
                        fallback ())

        Log.Debug("====[ GraphPipeline Node ]========================================================")
        let nodeGraph =
            runPreparation (fun () -> runPhase "graph-node" (fun () ->
                if runOptions.BaseCommit.IsSome then buildImpactNodes options config
                else GraphPipeline.Node.build options config))
        checkpoint (Some nodeGraph) None None None None "preparing" "partial" None

        Log.Debug("====[ GraphPipeline Phase ]========================================================")
        let phaseGraph = runPreparation (fun () -> runPhase "graph-phase" (fun () -> GraphPipeline.Phase.build nodeGraph))
        checkpoint (Some phaseGraph) None None None None "preparing" "partial" None

        Log.Debug("====[ GraphPipeline Selection ]========================================================")
        let sourceGraph = runPreparation (fun () -> runPhase "graph-selection" (fun () -> GraphPipeline.Selection.build options config phaseGraph))
        checkpoint (Some phaseGraph) (Some sourceGraph) None None None "preparing" "partial" None
        if enforceEnvironmentSensitivity then
            runPreparation (fun () -> GraphPipeline.Selection.withHashInputs phaseGraph sourceGraph |> GraphPipeline.EnvironmentSensitivity.validate |> ignore)

        Log.Debug("====[ GraphPipeline Resolve ]========================================================")
        let graph = runPreparation (fun () -> runPhase "graph-resolve" (fun () -> GraphPipeline.Resolve.build options config phaseGraph sourceGraph))
        let resolvedGraph = graph
        checkpoint (Some phaseGraph) (Some sourceGraph) (Some resolvedGraph) None None "preparing" "partial" None

        Log.Debug("====[ GraphPipeline Action ]========================================================")
        let graph = runPreparation (fun () -> runPhase "graph-action" (fun () -> GraphPipeline.Action.build options cache graph))
        let graph =
            if runOptions.RestoreOutputs then
                GraphPipeline.Action.restoreSelectedOutputs config.SelectedProjects options.Targets graph
            else graph
        checkpoint (Some phaseGraph) (Some sourceGraph) (Some resolvedGraph) (Some graph) None "preparing" "partial" None

        Log.Debug("====[ GraphPipeline Cascade ]========================================================")
        let graph = runPreparation (fun () -> runPhase "graph-cascade" (fun () -> GraphPipeline.Cascade.build graph))
        checkpoint (Some phaseGraph) (Some sourceGraph) (Some resolvedGraph) (Some graph) None "preparing" "partial" None

        Log.Debug("====[ GraphPipeline Batch ]========================================================")
        let graph = runPreparation (fun () -> runPhase "graph-batch" (fun () -> GraphPipeline.Batch.build options config graph))
        checkpoint (Some phaseGraph) (Some sourceGraph) (Some resolvedGraph) (Some graph) None (if options.DryRun then "success" else "ready") (if options.DryRun then "complete" else "partial") None

        { PreparedRunTarget.RunOptions = runOptions
          ReportLinks = reportLinks
          Options = options
          Configuration = config
          Cache = cache
          Api = api
          FullGraph = phaseGraph
          SourceGraph = sourceGraph
          ResolvedGraph = resolvedGraph
          Graph = graph }

    let runTarget preferPublisher (options: RunTargetOptions) =
        let prepared = prepareRunTarget true preferPublisher options
        let runOptions = prepared.RunOptions
        let options = prepared.Options
        let cache = prepared.Cache
        let api = prepared.Api
        let fullGraph = prepared.FullGraph
        let config = prepared.Configuration
        let sourceGraph = prepared.SourceGraph
        let resolvedGraph = prepared.ResolvedGraph
        let graph = prepared.Graph

        let writeFinal summary status completeness error =
            if options.Debug then
                Diagnostics.tryWrite (logFile "json") {
                    Diagnostics.Context.Options = options
                    Configuration = Some config
                    FullGraph = Some fullGraph
                    SelectedGraph = Some sourceGraph
                    ResolvedGraph = Some resolvedGraph
                    FinalGraph = Some graph
                    Cache = Some cache
                    Summary = summary
                    Status = status
                    Completeness = completeness
                    Error = error
                }

        let errCode =
            if options.DryRun then 0
            else
                Log.Debug("====[ Runner ]========================================================")
                let runnerStartedOffset = DiagnosticsTelemetry.offsetMs()
                let startedAt = DateTime.UtcNow
                let summary =
                    try Runner.run options cache api fullGraph graph
                    with
                    | :? Runner.RunFailure as failure ->
                        let error = failure.InnerException |> Option.ofObj |> Option.map (fun inner -> inner.Message) |> Option.defaultValue failure.Message
                        writeFinal (Some failure.Summary) "failure" "partial" (Some error)
                        raise failure
                    | exn ->
                        writeFinal None "failure" "partial" (Some exn.Message)
                        reraise()
                let duration = DateTime.UtcNow - startedAt
                DiagnosticsTelemetry.recordPhase "runner" runnerStartedOffset duration.TotalMilliseconds
                if options.Debug then
                    Log.Debug("Phase 'runner' duration: {DurationMs}ms", Math.Round(duration.TotalMilliseconds, 2))

                // Commit the canonical execution outcome before optional report renderers run.
                writeFinal (Some summary) (if summary.IsSuccess then "success" else "failure") "complete" None

                Log.Debug("====[ Report ]========================================================")
                try
                    tryWriteRunResultFile runOptions.RunResultFile graph summary

                    if log || not summary.IsSuccess then
                        Logs.dumpWithLinks (prepared.ReportLinks()) runId options cache graph summary
                with exn ->
                    writeFinal (Some summary) "failure" "complete" (Some $"Reporting failed: {exn.Message}")
                    reraise()

                if summary.IsSuccess then 0 else 5

        let emoji =
            match errCode with
            | 0 ->  Ansi.Emojis.happy
            | _ -> Ansi.Emojis.sad
        let duration = DateTime.UtcNow - options.StartedAt
        $"{emoji} Completed in {duration.HumanizeAbbreviated()}" |> Terminal.writeLine
        errCode

    let impactTarget (options: RunTargetOptions) =
        Terminal.mute()
        let prepared =
            try
                prepareRunTarget true true options
            finally
                Terminal.unmute()
        let runOptions = prepared.RunOptions
        let options = prepared.Options
        let api =
            match prepared.Api with
            | Some api -> api
            | None -> raiseInvalidArg "impact requires an Insights connection. Run terrabuild login first."

        let baseCommit =
            match runOptions.BaseCommit with
            | Some baseCommit -> baseCommit
            | None -> raiseInvalidArg "impact requires a base commit."

        let baseGraph =
            getImpactBaseGraph api options baseCommit
            |> selectImpactBaseGraph options prepared.Configuration
        let impactResult = buildImpactResult baseCommit options.HeadCommit options.Targets prepared.ResolvedGraph baseGraph
        match runOptions.RunResultFile with
        | Some filePath -> writeImpactResultFile filePath impactResult
        | None -> raiseInvalidArg "impact requires an output file."
        0


    let scaffold (scaffoldArgs: ParseResults<ScaffoldArgs>) =
        let wsDir = scaffoldArgs.GetResult(ScaffoldArgs.Workspace, defaultValue = ".")
        let force = scaffoldArgs.Contains(ScaffoldArgs.Force)
        Scalffold.scaffold wsDir force
        0

    let run (runArgs: ParseResults<RunArgs>) =
        let maxRetries = getMaxRetries runArgs
        let wsDir =
            match runArgs.TryGetResult(RunArgs.Workspace) with
            | Some ws -> ws
            | _ ->
                match currentDir() |> findWorkspace with
                | Some ws -> ws
                | _ -> raiseInvalidArg "Can't find workspace root directory. Check you are in a workspace."
        let targets = runArgs.GetResult(RunArgs.Target) |> normalizeTargetNames
        let configuration = runArgs.TryGetResult(RunArgs.Configuration)
        let environment = runArgs.TryGetResult(RunArgs.Environment)
        let note = runArgs.TryGetResult(RunArgs.Note)
        let groupId = runArgs.TryGetResult(RunArgs.Group)
        let runResultFile = runArgs.TryGetResult(RunArgs.Out)
        let types = runArgs.TryGetResult(RunArgs.Type) |> Option.map (fun types -> types |> Seq.map String.toLower |> Set)
        let labels = runArgs.TryGetResult(RunArgs.Label) |> Option.map (fun labels -> labels |> Seq.map String.toLower |> Set)
        let projects = runArgs.TryGetResult(RunArgs.Project) |> Option.map (fun projects -> projects |> Seq.map String.toLower |> Set)
        let variables = runArgs.GetResults(RunArgs.Variable) |> Seq.map (fun (k, v) -> (k |> String.toLower, v)) |> Map
        let maxConcurrency = runArgs.GetResult(RunArgs.Parallel, defaultValue = Environment.ProcessorCount/2) |> max 1
        let localOnly = runArgs.Contains(RunArgs.Local_Only)
        let tag = runArgs.TryGetResult(RunArgs.Tag)
        let dryRun = runArgs.Contains(RunArgs.Dry_Run)
        let engine = runArgs.TryGetResult(RunArgs.Engine)

        let options = { RunTargetOptions.Workspace = wsDir |> FS.fullPath
                        RunTargetOptions.RunResultFile = runResultFile |> Option.map FS.fullPath
                        RunTargetOptions.BaseCommit = None
                        RunTargetOptions.DryRun = dryRun
                        RunTargetOptions.RestoreOutputs = runArgs.Contains(RunArgs.Restore)
                        RunTargetOptions.Debug = debug
                        RunTargetOptions.Force = runArgs.Contains(RunArgs.Force)
                        RunTargetOptions.MaxConcurrency = maxConcurrency
                        RunTargetOptions.Retry = runArgs.Contains(RunArgs.Retry)
                        RunTargetOptions.MaxRetries = maxRetries
                        RunTargetOptions.StartedAt = DateTime.UtcNow
                        RunTargetOptions.IsLog = false
                        RunTargetOptions.Targets = Set targets
                        RunTargetOptions.LocalOnly = localOnly
                        RunTargetOptions.Configuration = configuration
                        RunTargetOptions.Environment = environment
                        RunTargetOptions.Note = note
                        RunTargetOptions.GroupId = groupId
                        RunTargetOptions.Label = tag
                        RunTargetOptions.Types = types
                        RunTargetOptions.Labels = labels
                        RunTargetOptions.Projects = projects
                        RunTargetOptions.Variables = variables
                        RunTargetOptions.Engine = engine }
        runTarget (runArgs.Contains(RunArgs.Publish)) options

    let explain (explainArgs: ParseResults<ExplainArgs>) =
        let wsDir =
            match explainArgs.TryGetResult(ExplainArgs.Workspace) with
            | Some ws -> ws
            | _ ->
                match currentDir() |> findWorkspace with
                | Some ws -> ws
                | _ -> raiseInvalidArg "Can't find workspace root directory. Check you are in a workspace."
        let targets = explainArgs.GetResult(ExplainArgs.Target) |> Seq.map String.toLower
        let configuration = explainArgs.TryGetResult(ExplainArgs.Configuration)
        let environment = explainArgs.TryGetResult(ExplainArgs.Environment)
        let types = explainArgs.TryGetResult(ExplainArgs.Type) |> Option.map (fun values -> values |> Seq.map String.toLower |> Set)
        let labels = explainArgs.TryGetResult(ExplainArgs.Label) |> Option.map (fun values -> values |> Seq.map String.toLower |> Set)
        let projects = explainArgs.TryGetResult(ExplainArgs.Project) |> Option.map (fun values -> values |> Seq.map String.toLower |> Set)
        let variables = explainArgs.GetResults(ExplainArgs.Variable) |> Seq.map (fun (key, value) -> key |> String.toLower, value) |> Map
        let engine = explainArgs.TryGetResult(ExplainArgs.Engine)

        let options = {
            RunTargetOptions.Workspace = wsDir |> FS.fullPath
            RunTargetOptions.RunResultFile = None
            RunTargetOptions.BaseCommit = None
            RunTargetOptions.DryRun = true
            RunTargetOptions.RestoreOutputs = false
            RunTargetOptions.Debug = debug
            RunTargetOptions.Force = explainArgs.Contains(ExplainArgs.Force)
            RunTargetOptions.MaxConcurrency = max 1 (Environment.ProcessorCount / 2)
            RunTargetOptions.Retry = explainArgs.Contains(ExplainArgs.Retry)
            RunTargetOptions.MaxRetries = 1
            RunTargetOptions.StartedAt = DateTime.UtcNow
            RunTargetOptions.IsLog = false
            RunTargetOptions.Targets = Set targets
            RunTargetOptions.LocalOnly = explainArgs.Contains(ExplainArgs.Local_Only)
            RunTargetOptions.Configuration = configuration
            RunTargetOptions.Environment = environment
            RunTargetOptions.Note = None
            RunTargetOptions.GroupId = None
            RunTargetOptions.Label = None
            RunTargetOptions.Types = types
            RunTargetOptions.Labels = labels
            RunTargetOptions.Projects = projects
            RunTargetOptions.Variables = variables
            RunTargetOptions.Engine = engine
        }

        DiagnosticsTelemetry.reset true
        Terminal.mute()
        let prepared =
            try
                prepareRunTarget false false options
            finally
                Terminal.unmute()

        Diagnostics.build {
            Diagnostics.Context.Options = prepared.Options
            Configuration = Some prepared.Configuration
            FullGraph = Some prepared.FullGraph
            SelectedGraph = Some prepared.SourceGraph
            ResolvedGraph = Some prepared.ResolvedGraph
            FinalGraph = Some prepared.Graph
            Cache = Some prepared.Cache
            Summary = None
            Status = "success"
            Completeness = "complete"
            Error = None
        }
        |> Diagnostics.renderExplanation
        |> Terminal.writeLine
        0

    let discover (args: ParseResults<DiscoverArgs>) =
        let output = args.GetResult(DiscoverArgs.Out) |> Path.GetFullPath
        let workspace =
            match args.TryGetResult(DiscoverArgs.Workspace) with
            | Some path -> FS.fullPath path
            | None -> currentDir() |> findWorkspace |> Option.defaultWith (fun () -> raiseInvalidArg "Can't find workspace root directory.")
        let options = workspaceOptions {
            Workspace = workspace
            RunResultFile = None
            BaseCommit = None
            DryRun = true
            RestoreOutputs = false
            Debug = debug
            Force = false
            MaxConcurrency = max 1 (Environment.ProcessorCount / 2)
            Retry = false
            MaxRetries = 1
            StartedAt = DateTime.UtcNow
            IsLog = false
            Targets = Set.empty
            LocalOnly = true
            Configuration = args.TryGetResult(DiscoverArgs.Configuration)
            Environment = args.TryGetResult(DiscoverArgs.Environment)
            Note = None
            GroupId = None
            Label = None
            Types = None
            Labels = None
            Projects = None
            Variables = args.GetResults(DiscoverArgs.Variable) |> Seq.map (fun (key, value) -> key |> String.toLower, value) |> Map
            Engine = args.TryGetResult(DiscoverArgs.Engine)
        }
        let options, config = Configuration.read options
        let graph = GraphPipeline.Node.build options config |> GraphPipeline.Phase.build
        discoveryReport options config graph |> Json.Serialize |> IO.writeTextFile output
        0

    let impact (impactArgs: ParseResults<ImpactArgs>) =
        let wsDir =
            match impactArgs.TryGetResult(ImpactArgs.Workspace) with
            | Some ws -> ws
            | _ ->
                match currentDir() |> findWorkspace with
                | Some ws -> ws
                | _ -> raiseInvalidArg "Can't find workspace root directory. Check you are in a workspace."
        let targets = impactArgs.GetResult(ImpactArgs.Target) |> Seq.map String.toLower
        let baseCommit = impactArgs.GetResult(ImpactArgs.Base)
        let outputFile = impactArgs.GetResult(ImpactArgs.Out)
        let configuration = impactArgs.TryGetResult(ImpactArgs.Configuration)
        let environment = impactArgs.TryGetResult(ImpactArgs.Environment)
        let types = impactArgs.TryGetResult(ImpactArgs.Type) |> Option.map (fun types -> types |> Seq.map String.toLower |> Set)
        let labels = impactArgs.TryGetResult(ImpactArgs.Label) |> Option.map (fun labels -> labels |> Seq.map String.toLower |> Set)
        let projects = impactArgs.TryGetResult(ImpactArgs.Project) |> Option.map (fun projects -> projects |> Seq.map String.toLower |> Set)
        let variables = impactArgs.GetResults(ImpactArgs.Variable) |> Seq.map (fun (k, v) -> (k |> String.toLower, v)) |> Map

        let options = { RunTargetOptions.Workspace = wsDir |> FS.fullPath
                        RunTargetOptions.RunResultFile = Some (outputFile |> FS.fullPath)
                        RunTargetOptions.BaseCommit = Some baseCommit
                        RunTargetOptions.DryRun = false
                        RunTargetOptions.RestoreOutputs = false
                        RunTargetOptions.Debug = debug
                        RunTargetOptions.Force = false
                        RunTargetOptions.MaxConcurrency = 1
                        RunTargetOptions.Retry = false
                        RunTargetOptions.MaxRetries = 1
                        RunTargetOptions.StartedAt = DateTime.UtcNow
                        RunTargetOptions.IsLog = false
                        RunTargetOptions.Targets = Set targets
                        RunTargetOptions.LocalOnly = false
                        RunTargetOptions.Configuration = configuration
                        RunTargetOptions.Environment = environment
                        RunTargetOptions.Note = None
                        RunTargetOptions.GroupId = None
                        RunTargetOptions.Label = None
                        RunTargetOptions.Types = types
                        RunTargetOptions.Labels = labels
                        RunTargetOptions.Projects = projects
                        RunTargetOptions.Variables = variables
                        RunTargetOptions.Engine = None }
        impactTarget options

    let serve (serveArgs: ParseResults<ServeArgs>) =
        let wsDir =
            match serveArgs.TryGetResult(ServeArgs.Workspace) with
            | Some ws -> ws
            | _ ->
                match currentDir() |> findWorkspace with
                | Some ws -> ws
                | _ -> raiseInvalidArg "Can't find workspace root directory. Check you are in a workspace."
        let configuration = serveArgs.TryGetResult(ServeArgs.Configuration)
        let environment = serveArgs.TryGetResult(ServeArgs.Environment)
        let types = serveArgs.TryGetResult(ServeArgs.Type) |> Option.map (fun types -> types |> Seq.map String.toLower |> Set)
        let labels = serveArgs.TryGetResult(ServeArgs.Label) |> Option.map (fun labels -> labels |> Seq.map String.toLower |> Set)
        let projects = serveArgs.TryGetResult(ServeArgs.Project) |> Option.map (fun projects -> projects |> Seq.map String.toLower |> Set)
        let variables = serveArgs.GetResults(ServeArgs.Variable) |> Seq.map (fun (k, v) -> (k |> String.toLower, v)) |> Map
        let options = { RunTargetOptions.Workspace = wsDir |> FS.fullPath
                        RunTargetOptions.RunResultFile = None
                        RunTargetOptions.BaseCommit = None
                        RunTargetOptions.DryRun = false
                        RunTargetOptions.RestoreOutputs = false
                        RunTargetOptions.Debug = debug
                        RunTargetOptions.Force = false
                        RunTargetOptions.MaxConcurrency = Int32.MaxValue
                        RunTargetOptions.Retry = true
                        RunTargetOptions.MaxRetries = 1
                        RunTargetOptions.StartedAt = DateTime.UtcNow
                        RunTargetOptions.IsLog = false
                        RunTargetOptions.Targets = Set [ "serve" ]
                        RunTargetOptions.LocalOnly = true
                        RunTargetOptions.Configuration = configuration
                        RunTargetOptions.Environment = environment
                        RunTargetOptions.Note = None
                        RunTargetOptions.GroupId = None
                        RunTargetOptions.Label = None
                        RunTargetOptions.Types = types
                        RunTargetOptions.Labels = labels
                        RunTargetOptions.Projects = projects
                        RunTargetOptions.Variables = variables
                        RunTargetOptions.Engine = None }
        runTarget false options

    let console (consoleArgs: ParseResults<ConsoleArgs>) =
        let workspaceResult =
            match consoleArgs.TryGetResult(ConsoleArgs.Workspace) with
            | Some ws -> findWorkspace (ws |> FS.fullPath)
            | None -> findWorkspace (currentDir())
        match workspaceResult with
        | None ->
            "No workspace found. Start console from a workspace directory or pass -w <path>."
            |> Terminal.writeLine
            5
        | Some _ ->
            "Press Ctrl+C to exit console server mode." |> Terminal.writeLine
            Terminal.flush()
            Terminal.mute()
            GraphServer.start consoleArgs (log || debug) debug |> ignore
            Terminal.unmute()
            0

    let logs (logsArgs: ParseResults<LogsArgs>) =
        let targets = logsArgs.GetResult(LogsArgs.Target) |> Seq.map String.toLower
        let wsDir =
            match logsArgs.TryGetResult(LogsArgs.Workspace) with
            | Some ws -> ws
            | _ ->
                match currentDir() |> findWorkspace with
                | Some ws -> ws
                | _ -> raiseInvalidArg "Can't find workspace root directory. Check you are in a workspace."
        let configuration = logsArgs.TryGetResult(LogsArgs.Configuration)
        let environment = logsArgs.TryGetResult(LogsArgs.Environment)
        let types = logsArgs.TryGetResult(LogsArgs.Type) |> Option.map (fun types -> types |> Seq.map String.toLower |> Set)
        let labels = logsArgs.TryGetResult(LogsArgs.Label) |> Option.map (fun labels -> labels |> Seq.map String.toLower |> Set)
        let projects = logsArgs.TryGetResult(LogsArgs.Project) |> Option.map (fun projects -> projects |> Seq.map String.toLower |> Set)
        let variables = logsArgs.GetResults(LogsArgs.Variable) |> Seq.map (fun (k, v) -> (k |> String.toLower, v)) |> Map

        let options = { RunTargetOptions.Workspace = wsDir |> FS.fullPath
                        RunTargetOptions.RunResultFile = None
                        RunTargetOptions.BaseCommit = None
                        RunTargetOptions.DryRun = true
                        RunTargetOptions.RestoreOutputs = false
                        RunTargetOptions.Debug = debug
                        RunTargetOptions.Force = false
                        RunTargetOptions.MaxConcurrency = 1
                        RunTargetOptions.Retry = false
                        RunTargetOptions.MaxRetries = 1
                        RunTargetOptions.StartedAt = DateTime.UtcNow
                        RunTargetOptions.IsLog = true
                        RunTargetOptions.Targets = Set targets
                        RunTargetOptions.LocalOnly = true 
                        RunTargetOptions.Configuration = configuration
                        RunTargetOptions.Environment = environment
                        RunTargetOptions.Note = None
                        RunTargetOptions.GroupId = None
                        RunTargetOptions.Label = None
                        RunTargetOptions.Types = types
                        RunTargetOptions.Labels = labels
                        RunTargetOptions.Projects = projects
                        RunTargetOptions.Variables = variables
                        RunTargetOptions.Engine = None }
        runTarget false options

    let clear (clearArgs: ParseResults<ClearArgs>) =
        if clearArgs.Contains(ClearArgs.Cache) || clearArgs.Contains(ClearArgs.All) then Cache.clearCache()
        if clearArgs.Contains(ClearArgs.Home) || clearArgs.Contains(ClearArgs.All) then Cache.clearHomeCache()
        if clearArgs.Contains(ClearArgs.Temporary) || clearArgs.Contains(ClearArgs.All) then Cache.clearTemp()
        if clearArgs.Contains(ClearArgs.All) then TargetLock.clear()
        0

    let prune (pruneArgs: ParseResults<PruneArgs>) =
        let days = pruneArgs.GetResult(PruneArgs.Days)
        if days < 0 then
            raiseInvalidArg "Prune threshold must be zero or greater."

        let summary = Cache.pruneCache days
        $"Pruned local cache entries: scanned={summary.Scanned}, pruned={summary.Pruned}, skipped={summary.Skipped}" |> Terminal.writeLine
        0

    let login (loginArgs: ParseResults<LoginArgs>) =
        resolveLoginWorkspace (currentDir()) loginArgs |> WorkspaceVault.loginCi
        0

    let logout (logoutArgs: ParseResults<LogoutArgs>) =
        let workspaceId = logoutArgs.GetResult(LogoutArgs.Space)
        Auth.logout workspaceId
        0

    let version () =
        let version = Version.informalVersion()
        printfn $"Terrabuild v{version}"
        0
 
    Log.Debug("Parsing command line")
    match result with
    | p when p.Contains(TerrabuildArgs.Scaffold) -> p.GetResult(TerrabuildArgs.Scaffold) |> scaffold
    | p when p.Contains(TerrabuildArgs.Logs) -> p.GetResult(TerrabuildArgs.Logs) |> logs
    | p when p.Contains(TerrabuildArgs.Run) -> p.GetResult(TerrabuildArgs.Run) |> run
    | p when p.Contains(TerrabuildArgs.Explain) -> p.GetResult(TerrabuildArgs.Explain) |> explain
    | p when p.Contains(TerrabuildArgs.Discover) -> p.GetResult(TerrabuildArgs.Discover) |> discover
    | p when p.Contains(TerrabuildArgs.Impact) -> p.GetResult(TerrabuildArgs.Impact) |> impact
    | p when p.Contains(TerrabuildArgs.Serve) -> p.GetResult(TerrabuildArgs.Serve) |> serve
    | p when p.Contains(TerrabuildArgs.Console) -> p.GetResult(TerrabuildArgs.Console) |> console
    | p when p.Contains(TerrabuildArgs.Clear) -> p.GetResult(TerrabuildArgs.Clear) |> clear
    | p when p.Contains(TerrabuildArgs.Prune) -> p.GetResult(TerrabuildArgs.Prune) |> prune
    | p when p.Contains(TerrabuildArgs.Login) -> p.GetResult(TerrabuildArgs.Login) |> login
    | p when p.Contains(TerrabuildArgs.Logout) -> p.GetResult(TerrabuildArgs.Logout) |> logout
    | p when p.Contains(TerrabuildArgs.Version) -> version()
    | _ ->
        Log.Debug("Failed to parse {result}", result)
        parser.PrintUsage() |> Terminal.writeLine; 0

let processCommandLine (parser: ArgumentParser<TerrabuildArgs>) (result: ParseResults<TerrabuildArgs>) =
    match result.TryGetResult(TerrabuildArgs.Compare) with
    | Some args ->
        let beforePath = args.GetResult(CompareArgs.Before) |> Path.GetFullPath
        let afterPath = args.GetResult(CompareArgs.After) |> Path.GetFullPath
        let outputPath = args.TryGetResult(CompareArgs.Out) |> Option.map Path.GetFullPath
        if outputPath |> Option.exists (fun path -> path = beforePath || path = afterPath) then
            raiseInvalidArg "Comparison output must not overwrite either input report."
        let comparison = CacheComparison.compare (CacheComparison.readReport beforePath) (CacheComparison.readReport afterPath)
        outputPath |> Option.iter (fun path ->
            Path.GetDirectoryName(path) |> Option.ofObj |> Option.iter IO.createDirectory
            comparison |> Json.Serialize |> IO.writeTextFile path)
        CacheComparison.render comparison |> Terminal.writeLine
        0
    | None ->
        match result.TryGetResult(TerrabuildArgs.Insights) with
        | Some args ->
            match args.GetAllResults() with
            | [ InsightsArgs.Login login ] -> Insights.login (login.Contains(InsightsLoginArgs.No_Open))
            | [ InsightsArgs.Logout ] -> Insights.logout ()
            | _ -> args.Parser.PrintUsage() |> Terminal.writeLine
            0
        | None -> processWorkspaceCommandLine parser result

[<EntryPoint>]
let main _ =

#if RELEASE
    let sentryDsn =
        match "TERRABUILD_SENTRY_DSN" |> envVar with
        | Some dsn -> dsn
        | _ -> "https://9d7ab9713b1dfca7abe4437bcd73718a@o4508921459834880.ingest.de.sentry.io/4508921463898192"

    // Sentry can be disabled (empty DSN)
    if String.IsNullOrWhiteSpace(sentryDsn) |> not then
        Sentry.SentrySdk.Init(fun options ->
            options.Dsn <- sentryDsn
            options.AutoSessionTracking <- true
            options.TracesSampleRate <- 1.0
            options.StackTraceMode <- Sentry.StackTraceMode.Enhanced
            // Report classified API failures once, rather than every failed HTTP request.
            options.CaptureFailedRequests <- false
        ) |> ignore
#endif

    Terminal.autoflush()

    let mutable debug = false
    let retCode =
        try
            CredentialStore.initialize ()
            DotNetEnv.Env.TraversePath().Load() |> ignore
            System.Environment.SetEnvironmentVariable("TERRABUILD_TOKEN", null)
            Terminal.hideCursor()
            Console.CancelKeyPress.Add (fun _ -> $"{Ansi.Emojis.bolt} Aborted{Ansi.Styles.cursorShow}" |> Terminal.writeLine)
            let parser = ArgumentParser.Create<CLI.TerrabuildArgs>(programName = "terrabuild")
            let result = parser.ParseCommandLine()
            debug <- result.Contains(TerrabuildArgs.Debug)
            processCommandLine parser result
        with
            | :? ArguParseException as exn ->
                Log.Fatal(exn, "ArgumentParser error with {Exception}")
                exn.Message |> Terminal.writeLine
                if exn.ErrorCode = ErrorCode.HelpText then 0
                else 5

            | :? TerrabuildException as ex ->
                let area = getErrorArea ex
#if RELEASE
                if Errors.shouldReport ex then
                    ex.AddSentryTag("area", $"{area}")
                    Sentry.SentrySdk.CaptureException(ex) |> ignore
#endif
                Log.Fatal("Failed in area {Area} with {Exception}", area, ex.ToString())
                let reason =
                    if debug then $"[{area}] {ex}"
                    else dumpKnownException ex |> String.join "\n   "
                $"{Ansi.Emojis.explosion} {reason}" |> Terminal.writeLine
                5

            | ex ->
#if RELEASE
                if Errors.shouldReport ex then
                    Sentry.SentrySdk.CaptureException(ex) |> ignore
#endif
                Log.Fatal("Failed with {Exception}", ex)
                $"{Ansi.Emojis.explosion} {ex}" |> Terminal.writeLine
                5

    Log.Debug("===== [Execution End] =====")
    retCode
