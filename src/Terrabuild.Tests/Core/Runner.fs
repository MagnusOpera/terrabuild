module Terrabuild.Tests.Core.Runner
open System
open System.IO
open System.Collections.Generic
open System.Runtime.InteropServices
open FsUnit
open FsUnitTyped
open NUnit.Framework
open Contracts

let private buildNode id projectDir target action operations =
    { GraphDef.Node.Id = id
      GraphDef.Node.ProjectId = id
      GraphDef.Node.ProjectName = None
      GraphDef.Node.ProjectDir = projectDir
      GraphDef.Node.Target = target
      GraphDef.Node.Phase = None
      GraphDef.Node.Locks = Set.empty
      GraphDef.Node.Dependencies = Set.empty
      GraphDef.Node.PhaseDependencies = Set.empty
      GraphDef.Node.HashOnly = Map.empty
      GraphDef.Node.DeclaredOutputs = Set.empty
      GraphDef.Node.Outputs = Set.empty
      GraphDef.Node.ProjectHash = $"project-{id}"
      GraphDef.Node.TargetHash = $"target-{id}"
      GraphDef.Node.ClusterHash = Some "cluster"
      GraphDef.Node.CanReuseCache = true
      GraphDef.Node.Retryable = None
      GraphDef.Node.Provenance = None
      GraphDef.Node.Operations = operations
      GraphDef.Node.EvaluationInputs = []
      GraphDef.Node.EnvironmentSensitive = None
      GraphDef.Node.Artifacts = GraphDef.ArtifactMode.Workspace
      GraphDef.Node.Build = GraphDef.BuildMode.Auto
      GraphDef.Node.Batch = GraphDef.BatchMode.Single
      GraphDef.Node.Action = action
      GraphDef.Node.Required = true }

let private baseOptions workspace =
    { ConfigOptions.Options.Workspace = workspace
      ConfigOptions.Options.HomeDir = workspace
      ConfigOptions.Options.TmpDir = workspace
      ConfigOptions.Options.SharedDir = workspace
      ConfigOptions.Options.DryRun = false
      ConfigOptions.Options.Debug = false
      ConfigOptions.Options.MaxConcurrency = 2
      ConfigOptions.Options.Force = false
      ConfigOptions.Options.Retry = false
      ConfigOptions.Options.MaxRetries = 1
      ConfigOptions.Options.LocalOnly = true
      ConfigOptions.Options.StartedAt = DateTime.UtcNow
      ConfigOptions.Options.Targets = Set [ "build" ]
      ConfigOptions.Options.Configuration = None
      ConfigOptions.Options.Environment = None
      ConfigOptions.Options.LogTypes = []
      ConfigOptions.Options.Note = None
      ConfigOptions.Options.GroupId = None
      ConfigOptions.Options.Label = None
      ConfigOptions.Options.Types = None
      ConfigOptions.Options.Labels = None
      ConfigOptions.Options.Projects = None
      ConfigOptions.Options.Variables = Map.empty
      ConfigOptions.Options.Engine = ConfigOptions.Engine.Host
      ConfigOptions.Options.BranchOrTag = "main"
      ConfigOptions.Options.Repository = "acme/repo"
      ConfigOptions.Options.HeadCommit =
        { Commit.Sha = "deadbeef"
          Commit.Author = "test"
          Commit.Email = "test@example.com"
          Commit.Message = "test"
          Commit.Timestamp = DateTime.UtcNow }
      ConfigOptions.Options.CommitLog = []
      ConfigOptions.Options.Run = None }

let private provenanceNode id =
    let node = buildNode id "." "build" GraphDef.RunAction.Exec []
    { node with
        Provenance = Some {
            Transformations = [{ NodeId = id; Step = "0:build"; Entrypoint = "build"; Preservation = Terrabuild.ScriptingContracts.ProvenanceEffect.Preserved
                                 Origin = "builtin"; ScriptIdentity = "embedded:dotnet"; ContractFingerprint = "contract" }] } }

[<Test>]
let ``declarations survive cache serialization with original production identity`` () =
    let report: ProvenanceDeclaration = { Version = 1; ProducerVersion = "test"; ProductionId = "production"; NodeId = "output"; Transformations = []; Dependencies = [] }
    let roundTrip = Json.Serialize report |> Json.Deserialize<ProvenanceDeclaration>
    roundTrip |> should equal report
    let legacy = """{"project":".","target":"build","operations":[],"outputs":"empty","isSuccessful":true,"startedAt":"2026-10-11T00:00:00Z","endedAt":"2026-10-11T00:00:00Z","duration":"00:00:00","cache":"workspace"}"""
    (Json.Deserialize<Cache.TargetSummary> legacy).Provenance |> shouldEqual None

[<Test>]
let ``shared provenance fixture preserves custom trust and nullable dependency identities`` () =
    let fixture = Path.Combine(TestContext.CurrentContext.TestDirectory, "TestFiles", "provenance-declaration-v1.json")
    let report = File.ReadAllText fixture |> Json.Deserialize<ProvenanceDeclaration>
    report.Transformations.Head.Origin |> should equal "custom"
    report.Dependencies.Head.ProductionId |> shouldEqual None
    (Json.Serialize report |> Json.Deserialize<ProvenanceDeclaration>) |> should equal report

[<Test>]
let ``operation argument fingerprints are stable across machine roots`` () =
    let unixOptions =
        { baseOptions "/Users/alice/src/terrabuild" with
            HomeDir = "/Users/alice/.terrabuild/home"
            TmpDir = "/Users/alice/.terrabuild/tmp"
            SharedDir = "/Users/alice/.terrabuild/shared" }
    let ciOptions =
        { baseOptions "/home/runner/work/terrabuild/terrabuild" with
            HomeDir = "/home/runner/.terrabuild/home"
            TmpDir = "/home/runner/.terrabuild/tmp"
            SharedDir = "/home/runner/.terrabuild/shared" }
    let unixArguments =
        "run -v /Users/alice/src/terrabuild:/terrabuild -v /Users/alice/.terrabuild/home:/terrabuild-home -v /Users/alice/.terrabuild/tmp:/terrabuild-tmp"
    let ciArguments =
        "run --user 1001:1001 -v /home/runner/work/terrabuild/terrabuild:/terrabuild -v /home/runner/.terrabuild/home:/terrabuild-home -v /home/runner/.terrabuild/tmp:/terrabuild-tmp"

    Diagnostics.normalizeOperationArguments unixOptions unixArguments
    |> should equal (Diagnostics.normalizeOperationArguments ciOptions ciArguments)

[<Test>]
let ``operation argument fingerprints ignore unique container instance suffixes`` () =
    let options = baseOptions "/workspace"
    let first = "run --rm --name terrabuild-workspace-path-app-build-0123456789ab image command"
    let second = "run --rm --name terrabuild-workspace-path-app-build-fedcba987654 image command"

    Diagnostics.normalizeOperationArguments options first
    |> should equal (Diagnostics.normalizeOperationArguments options second)

let private withTempWorkspace action =
    let root = Path.Combine(Path.GetTempPath(), $"terrabuild-runner-tests-{Guid.NewGuid():N}")
    Directory.CreateDirectory(root) |> ignore
    let oldCurrentDir = Environment.CurrentDirectory
    Environment.CurrentDirectory <- root
    try
        action root
    finally
        Environment.CurrentDirectory <- oldCurrentDir
        if Directory.Exists(root) then
            Directory.Delete(root, true)

[<Test>]
let ``output leases exclude nested writes while allowing siblings`` () =
    withTempWorkspace (fun root ->
        let profile = Path.Combine(root, "profile")
        let acquire pattern = TargetLock.acquireOutputsAt profile root ["app", Set.singleton pattern]
        use first = acquire "out/**"
        use sibling = acquire "other/**"
        use started = new Threading.ManualResetEventSlim(false)
        let nested = Threading.Tasks.Task.Run(fun () ->
            started.Set()
            use _child = acquire "out/sub/**"
            ())
        started.Wait(TimeSpan.FromSeconds(5.)) |> should equal true
        nested.Wait(200) |> should equal false
        first.Dispose()
        nested.Wait(TimeSpan.FromSeconds(5.)) |> should equal true)

[<Test>]
let ``named target locks serialize competing leases and survive release`` () =
    withTempWorkspace (fun root ->
        let profile = Path.Combine(root, "profile")
        let first = TargetLock.acquireAt profile (Set [ "nuget-tools" ])
        use attempted = new System.Threading.ManualResetEventSlim(false)

        let second =
            System.Threading.Tasks.Task.Run(fun () ->
                attempted.Set()
                use _lease = TargetLock.acquireAt profile (Set [ "nuget-tools" ])
                ())

        attempted.Wait(TimeSpan.FromSeconds(2.0)) |> should equal true
        second.Wait(TimeSpan.FromSeconds(3.0)) |> should equal false
        first.Dispose()
        second.Wait(TimeSpan.FromSeconds(2.0)) |> should equal true
        File.Exists(TargetLock.lockFilePath profile "nuget-tools") |> should equal true)

[<Test>]
let ``exclusive file locks retry only operating-system contention errors`` () =
    [ 11; 13; 32; 33; 35 ]
    |> List.iter (fun error ->
        ExclusiveFileLock.isContentionError(IOException("contention", error))
        |> should equal true)

    ExclusiveFileLock.isContentionError(IOException("disk failure", 5))
    |> should equal false

[<Test>]
let ``clearing target locks removes idle sentinels without disrupting active leases`` () =
    withTempWorkspace (fun root ->
        let profile = Path.Combine(root, "profile")
        let active = TargetLock.acquireAt profile (Set [ "active" ])
        use idle = TargetLock.acquireAt profile (Set [ "idle" ])
        idle.Dispose()
        let restoreLock = Path.Combine(profile, "locks", "restores", "idle.lock")
        restoreLock |> FS.parentDirectory |> Option.iter IO.createDirectory
        File.WriteAllText(restoreLock, "")

        TargetLock.clearAt profile

        File.Exists(TargetLock.lockFilePath profile "active") |> should equal true
        File.Exists(TargetLock.lockFilePath profile "idle") |> should equal false
        File.Exists(restoreLock) |> should equal false

        active.Dispose()
        TargetLock.clearAt profile
        File.Exists(TargetLock.lockFilePath profile "active") |> should equal false)

let private withEnvironmentVariable name value action =
    let previous = Environment.GetEnvironmentVariable(name)
    Environment.SetEnvironmentVariable(name, value)
    try
        action ()
    finally
        Environment.SetEnvironmentVariable(name, previous)

let private writeExecutableScript (path: string) (content: string) =
    File.WriteAllText(path, content)

    if not (RuntimeInformation.IsOSPlatform(OSPlatform.Windows)) then
        File.SetUnixFileMode(path, UnixFileMode.UserRead ||| UnixFileMode.UserWrite ||| UnixFileMode.UserExecute)

[<Test; CancelAfter(10000)>]
let ``captured processes drain large stdout and stderr streams concurrently`` () =
    if RuntimeInformation.IsOSPlatform(OSPlatform.Windows) |> not then
        withTempWorkspace (fun workspace ->
            let script = Path.Combine(workspace, "large-output.sh")
            writeExecutableScript script """#!/bin/sh
i=0
while [ "$i" -lt 20000 ]; do
  printf 'stdout-012345678901234567890123456789\n'
  printf 'stderr-012345678901234567890123456789\n' >&2
  i=$((i + 1))
done
exit 7
"""

            match Exec.execCaptureOutput workspace script "" Map.empty with
            | Exec.Error (stderr, 7) -> stderr.Length |> should be (greaterThan 500000)
            | result -> Assert.Fail($"Expected captured exit code 7, got {result}"))

let private linuxRuntime =
    { Runner.HostRuntime.Platform = Environment.HostPlatform.Linux
      Runner.HostRuntime.UserId = Some 1000u
      Runner.HostRuntime.GroupId = Some 1001u }

let private macRuntime =
    { Runner.HostRuntime.Platform = Environment.HostPlatform.MacOS
      Runner.HostRuntime.UserId = Some 501u
      Runner.HostRuntime.GroupId = Some 20u }

let private buildOperation command arguments image =
    { GraphDef.ContaineredShellOperation.Image = image
      GraphDef.ContaineredShellOperation.Platform = Some "linux/amd64"
      GraphDef.ContaineredShellOperation.CachePlatform = GraphDef.OperationPlatform.Portable
      GraphDef.ContaineredShellOperation.Cpus = Some 2
      GraphDef.ContaineredShellOperation.Variables = Set [ "TB_SAMPLE" ]
      GraphDef.ContaineredShellOperation.Envs = Map [ "FROM_ENV_MAP", "set-by-terrabuild" ]
      GraphDef.ContaineredShellOperation.MetaCommand = "test"
      GraphDef.ContaineredShellOperation.Command = command
      GraphDef.ContaineredShellOperation.Arguments = arguments
      GraphDef.ContaineredShellOperation.ErrorLevel = 0 }

type private FakeEntry(root: string, id: string, completed: ResizeArray<string>, disposed: ResizeArray<string>, onStoreOutputs: unit -> unit, ?onComplete: Cache.TargetSummary -> unit) =
    let entryRoot = Path.Combine(root, id.Replace("/", "_"))
    let logsDir = Path.Combine(entryRoot, "logs")
    let outputsDir = Path.Combine(entryRoot, "outputs")
    let mutable logIndex = 0

    do
        Directory.CreateDirectory(logsDir) |> ignore
        Directory.CreateDirectory(outputsDir) |> ignore

    interface Cache.IEntry with
        member _.Dispose() = lock disposed (fun () -> disposed.Add(id))
        member _.NextLogFile() =
            logIndex <- logIndex + 1
            Path.Combine(logsDir, $"step{logIndex}.log")

        member _.StoreOutputs sourceDir entries =
            onStoreOutputs()
            match IO.copyFiles outputsDir sourceDir entries with
            | Some _ -> Cache.OutputState.Stored
            | None -> Cache.OutputState.Empty
        member _.StoreLogs entries =
            for entry in entries do
                File.Copy(entry, Path.Combine(logsDir, IO.getFilename entry), true)

        member _.Complete(summary) =
            onComplete |> Option.iter (fun callback -> callback summary)
            lock completed (fun () -> completed.Add(id))
            [ $"artifact-{id}" ]

let private successfulCachedSummary (node: GraphDef.Node) : Cache.TargetSummary =
    { Cache.TargetSummary.Provenance = None
      Project = node.ProjectDir
      Target = node.Target
      Operations = []
      Outputs = Cache.OutputState.Stored
      IsSuccessful = true
      StartedAt = DateTime.UtcNow.AddMinutes(-1.0)
      EndedAt = DateTime.UtcNow
      Duration = TimeSpan.FromSeconds(1.0)
      Cache = node.Artifacts }

type private FakeCache(root: string, ?onStoreOutputs: unit -> unit, ?onRestore: unit -> unit,
                       ?onComplete: string -> unit, ?onPrefetch: string -> unit) =
    let completed = ResizeArray<string>()
    let disposed = ResizeArray<string>()
    let entries = Dictionary<string, FakeEntry>()
    let opened = ResizeArray<string>()
    let summaries = System.Collections.Concurrent.ConcurrentDictionary<string, Cache.TargetSummary>()
    let restoreOutputs = Dictionary<string, string>()
    let onStoreOutputs = defaultArg onStoreOutputs ignore
    let onRestore = defaultArg onRestore ignore

    member _.Completed = completed |> Seq.toList
    member _.Disposed = disposed |> Seq.toList
    member _.Opened = opened |> Seq.toList
    member _.SetSummary(id, summary) = summaries[id] <- summary
    member _.SetRestoreOutputs(id, directory) = restoreOutputs[id] <- directory

    interface Cache.IOutputPrefetch with
        member _.PrefetchOutputs id = onPrefetch |> Option.iter (fun callback -> callback id)

    interface Cache.ICache with
        member _.TryGetSummaryOnly _useRemote id =
            match summaries.TryGetValue(id) with
            | true, summary -> Some (Cache.Origin.Local, summary)
            | _ -> None

        member _.CanRestore _useRemote _id _summary = true

        member _.TryGetSummary _useRemote id =
            match summaries.TryGetValue(id) with
            | true, summary -> Some summary
            | _ -> None

        member _.Restore _useRemote id outputs projectDirectory =
            onRestore()
            match summaries.TryGetValue(id) with
            | true, summary ->
                match restoreOutputs.TryGetValue(id) with
                | true, source ->
                    let files = IO.enumerateFiles source
                    let cached = files |> Seq.map (FS.relativePath source) |> Set.ofSeq
                    for current in (IO.createSnapshot outputs projectDirectory).TimestampedFiles.Keys do
                        if cached.Contains(FS.relativePath projectDirectory current) |> not then File.Delete(current)
                    IO.copyFiles projectDirectory source files |> ignore
                | _ -> ()
                Some summary
            | _ -> None

        member _.GetEntry _useRemote id =
            opened.Add(id)

            match entries.TryGetValue(id) with
            | true, entry -> entry :> Cache.IEntry
            | _ ->
                let entry = new FakeEntry(root, id, completed, disposed, onStoreOutputs, onComplete = fun summary ->
                    onComplete |> Option.iter (fun callback -> callback id)
                    summaries[id] <- summary)
                entries[id] <- entry
                entry :> Cache.IEntry

type private FakeApiClient(?failAddArtifact: bool, ?useArtifactError: exn) =
    let addCalls = ResizeArray<string * string option * string * string * string * string list * bool * DateTime * DateTime>()
    let useCalls = ResizeArray<string * string>()
    let graphUploads = ResizeArray<string * BuildGraphNode list>()
    let lifecycle = ResizeArray<string>()
    let completions = ResizeArray<bool>()
    let executionReports = ResizeArray<Contracts.BuildExecutionReport option>()
    let failAddArtifact = defaultArg failAddArtifact false

    member _.AddCalls = addCalls |> Seq.toList
    member _.UseCalls = useCalls |> Seq.toList
    member _.GraphUploads = graphUploads |> Seq.toList
    member _.Lifecycle = lifecycle |> Seq.toList
    member _.Completions = completions |> Seq.toList
    member _.ExecutionReports = executionReports |> Seq.toList

    interface Contracts.IApiClient with
        member _.StartBuild() =
            lifecycle.Add("start")

        member _.UploadBuildGraph graphHash _environment nodes =
            lifecycle.Add("upload-graph")
            graphUploads.Add(graphHash, nodes)

        member _.CompleteBuild success execution =
            lifecycle.Add("complete")
            completions.Add(success)
            executionReports.Add(execution)

        member _.GetCommitGraph _repository _commit _environment =
            { Contracts.CommitGraph.Repository = "acme/repo"
              Contracts.CommitGraph.Commit = "base"
              Contracts.CommitGraph.GraphHash = "graph"
              Contracts.CommitGraph.Nodes = [] }


        member _.AddArtifact project projectName target projectHash targetHash files success startedAt endedAt _provenance =
            if failAddArtifact then
                failwith "artifact publication failed"
            else
                addCalls.Add(project, projectName, target, projectHash, targetHash, files, success, startedAt, endedAt)

        member _.UseArtifact projectHash targetHash _productionId =
            useCalls.Add(projectHash, targetHash)
            useArtifactError |> Option.iter raise

[<Test>]
let ``buildCommands formats docker container requests through docker path on linux`` () =
    withTempWorkspace (fun workspace ->
        withEnvironmentVariable "TB_SAMPLE" "$TERRABUILD_HOME/cache" (fun () ->
            let operation = buildOperation "dotnet" "build App.csproj" (Some "mcr.microsoft.com/dotnet/sdk:8.0")
            let node = buildNode "node-docker" "src/App" "build" GraphDef.RunAction.Exec [ operation ]
            let options = { baseOptions workspace with Engine = ConfigOptions.Engine.Docker }

            let commands = Runner.buildCommandsForRuntime linuxRuntime node options "src/App" workspace workspace
            commands.Length |> should equal 1

            let metaCommand, workDir, cmd, args, image, errorLevel, envs = commands[0]
            let args = Exec.renderArguments args
            metaCommand |> should equal "test"
            workDir |> should equal workspace
            cmd |> should equal "docker"
            image |> shouldEqual operation.Image
            errorLevel |> should equal 0
            envs |> should equal (Map [ "FROM_ENV_MAP", "set-by-terrabuild"; "TB_SAMPLE", "/terrabuild-home/cache" ])
            args |> should contain "--entrypoint dotnet"
            args |> should contain "--platform=linux/amd64"
            args |> should contain "--cpus=2"
            args |> should contain "--user 1000:1001"
            args |> should not' (contain "-v /var/run/docker.sock:/var/run/docker.sock")
            args |> should contain $"-v {workspace}:/terrabuild-home"
            args |> should contain $"-v {workspace}:/terrabuild-tmp"
            args |> should contain "-e HOME=/terrabuild-home"
            args |> should contain "-e TERRABUILD_HOME=/terrabuild-home"
            args |> should contain "-e TMPDIR=/terrabuild-tmp"
            args |> should contain "-e TB_SAMPLE"
            args |> should not' (contain "/terrabuild-home/cache")
            args |> should contain "-e FROM_ENV_MAP"
            args |> should contain "mcr.microsoft.com/dotnet/sdk:8.0"
            args |> should contain "build App.csproj"))

[<Test>]
let ``buildCommands preserves spaced paths and uses unique readable container names`` () =
    withTempWorkspace (fun root ->
        let workspace = Path.Combine(root, "workspace with spaces")
        Directory.CreateDirectory(workspace) |> ignore
        let operation = buildOperation "dotnet" "build \"Project With Spaces.csproj\"" (Some "sdk:image")
        let node = buildNode "workspace/path#src/My App:build" "src/My App" "build" GraphDef.RunAction.Exec [ operation ]
        let options = { baseOptions workspace with Engine = ConfigOptions.Engine.Docker }

        let getArgs () =
            let _, _, _, arguments, _, _, _ =
                Runner.buildCommandsForRuntime linuxRuntime node options node.ProjectDir workspace workspace
                |> List.exactlyOne
            match arguments with
            | Exec.Arguments.List args -> args
            | _ -> Assert.Fail("Expected structured container arguments"); []

        let first = getArgs ()
        let second = getArgs ()
        first |> should contain $"{workspace}:/terrabuild"
        first |> should contain $"{workspace}:/terrabuild-home"
        first |> should contain "Project With Spaces.csproj"

        let containerName args =
            args
            |> List.windowed 2
            |> List.find (fun pair -> pair.Head = "--name")
            |> List.last
        (containerName first).StartsWith("terrabuild-workspace-path-src-my-app-build-") |> should equal true
        containerName first = containerName second |> should equal false)

[<Test>]
let ``container records are shared across processes and reaped only after lease release`` () =
    withTempWorkspace (fun workspace ->
        let profile = Path.Combine(workspace, ".terrabuild")
        let removed = ResizeArray<string * string>()
        let remove engine name = removed.Add(engine, name)

        let lease = Exec.registerContainerRecordAt profile "docker" "terrabuild-test-container"
        Exec.reapContainerRecordsAt profile remove |> should equal 0
        removed.Count |> should equal 0

        lease.Dispose()
        let record = Path.Combine(profile, "containers", "terrabuild-test-container.json")
        {| Engine = "docker"; Name = "terrabuild-test-container" |}
        |> Json.Serialize
        |> IO.writeTextFile record

        Exec.reapContainerRecordsAt profile remove |> should equal 1
        removed |> Seq.toList |> should equal [ "docker", "terrabuild-test-container" ]
        File.Exists(record) |> should equal false)

[<Test>]
let ``failed abandoned container cleanup retains its record for a later process`` () =
    withTempWorkspace (fun workspace ->
        let profile = Path.Combine(workspace, ".terrabuild")
        let records = Path.Combine(profile, "containers")
        Directory.CreateDirectory(records) |> ignore
        let record = Path.Combine(records, "terrabuild-retry-container.json")
        {| Engine = "docker"; Name = "terrabuild-retry-container" |}
        |> Json.Serialize
        |> IO.writeTextFile record

        let failingRemove _ _ = failwith "daemon unavailable"
        Exec.reapContainerRecordsAt profile failingRemove |> should equal 0
        File.Exists(record) |> should equal true

        Exec.reapContainerRecordsAt profile (fun _ _ -> ()) |> should equal 1
        File.Exists(record) |> should equal false)

[<Test>]
let ``buildCommands omits docker user mapping on macos`` () =
    withTempWorkspace (fun workspace ->
        let operation = buildOperation "dotnet" "restore App.csproj" (Some "mcr.microsoft.com/dotnet/sdk:8.0")
        let node = buildNode "node-docker-macos" "src/App" "build" GraphDef.RunAction.Exec [ operation ]
        let options = { baseOptions workspace with Engine = ConfigOptions.Engine.Docker }

        let commands = Runner.buildCommandsForRuntime macRuntime node options "src/App" workspace workspace
        commands.Length |> should equal 1

        let _, _, cmd, args, _, _, _ = commands[0]
        let args = Exec.renderArguments args
        cmd |> should equal "docker"
        args |> should not' (contain "--user 501:20"))

[<Test>]
let ``buildCommands formats podman container requests through podman path on linux`` () =
    withTempWorkspace (fun workspace ->
        let operation = buildOperation "dotnet" "restore App.csproj" (Some "mcr.microsoft.com/dotnet/sdk:8.0")
        let node = buildNode "node-podman" "src/App" "build" GraphDef.RunAction.Exec [ operation ]
        let options = { baseOptions workspace with Engine = ConfigOptions.Engine.Podman }

        let commands = Runner.buildCommandsForRuntime linuxRuntime node options "src/App" workspace workspace
        commands.Length |> should equal 1

        let _, workDir, cmd, args, _, _, _ = commands[0]
        let args = Exec.renderArguments args
        workDir |> should equal workspace
        cmd |> should equal "podman"
        args |> should contain "--entrypoint dotnet"
        args |> should contain "--userns=keep-id"
        args |> should contain "--security-opt label=disable"
        args |> should contain $"--mount type=bind,src={workspace},target=/terrabuild-home"
        args |> should contain $"--mount type=bind,src={workspace},target=/terrabuild-tmp"
        args |> should contain $"--mount type=bind,src={workspace},target=/terrabuild"
        args |> should contain "restore App.csproj")

[<Test>]
let ``buildCommands mounts docker socket only for docker client commands`` () =
    withTempWorkspace (fun workspace ->
        let operation = buildOperation "docker" "version" (Some "docker:27-cli")
        let node = buildNode "node-docker-socket" "src/App" "build" GraphDef.RunAction.Exec [ operation ]
        let options = { baseOptions workspace with Engine = ConfigOptions.Engine.Docker }

        let commands = Runner.buildCommandsForRuntime linuxRuntime node options "src/App" workspace workspace
        commands.Length |> should equal 1

        let _, _, _, args, _, _, _ = commands[0]
        let args = Exec.renderArguments args
        args |> should contain "-v /var/run/docker.sock:/var/run/docker.sock")

[<Test>]
let ``buildCommands uses explicit host path when engine is host even with image`` () =
    withTempWorkspace (fun workspace ->
        let operation = buildOperation "/usr/bin/env" "printenv" (Some "ignored:latest")
        let node = buildNode "node-host" "src/App" "build" GraphDef.RunAction.Exec [ operation ]

        let commands = Runner.buildCommands node (baseOptions workspace) "src/App" workspace workspace
        commands.Length |> should equal 1

        let _, workDir, cmd, args, image, _, _ = commands[0]
        let args = Exec.renderArguments args
        workDir |> should equal "src/App"
        cmd |> should equal "/usr/bin/env"
        args |> should equal "printenv"
        image |> shouldEqual operation.Image)

[<Test>]
let ``buildCommands uses host path when operation has no image regardless of engine`` () =
    withTempWorkspace (fun workspace ->
        let operation = buildOperation "/usr/bin/true" "--flag" None
        let node = buildNode "node-no-image" "src/App" "build" GraphDef.RunAction.Exec [ operation ]
        let options = { baseOptions workspace with Engine = ConfigOptions.Engine.Docker }

        let commands = Runner.buildCommandsForRuntime linuxRuntime node options "src/App" workspace workspace
        commands.Length |> should equal 1

        let _, workDir, cmd, args, image, _, _ = commands[0]
        let args = Exec.renderArguments args
        workDir |> should equal "src/App"
        cmd |> should equal "/usr/bin/true"
        args |> should equal "--flag"
        image |> shouldEqual None)

[<Test>]
let ``buildBatchSchedule flattens member labels in GitHub mode`` () =
    let memberA = buildNode "node-a" "apps/Api" "install" GraphDef.RunAction.Ignore []
    let memberB = buildNode "node-b" "libs/MagnusOpera.DbModels.Insights" "install" GraphDef.RunAction.Ignore []
    let batchNode = buildNode "batch-install" "." "install" GraphDef.RunAction.Ignore []
    let graph =
        { GraphDef.Graph.Nodes =
            [ memberA.Id, memberA
              memberB.Id, memberB
              batchNode.Id, batchNode ] |> Map.ofList
          GraphDef.Graph.RootNodes = Set [ memberA.Id; memberB.Id ]
          GraphDef.Graph.Batches = Map [ batchNode.Id, Set [ memberA.Id; memberB.Id ] ]
          GraphDef.Graph.Phases = Map.empty }

    let schedule = Runner.buildBatchSchedule true graph batchNode (Some (Set [ memberA.Id; memberB.Id ]))

    schedule |> should equal [ (memberA.Id, "install apps/Api"); (memberB.Id, "install libs/MagnusOpera.DbModels.Insights") ]

[<Test>]
let ``buildBatchSchedule keeps hierarchical labels outside GitHub mode`` () =
    let memberA = buildNode "node-a" "apps/Api" "install" GraphDef.RunAction.Ignore []
    let memberB = buildNode "node-b" "libs/MagnusOpera.DbModels.Insights" "install" GraphDef.RunAction.Ignore []
    let batchNode = buildNode "batch-install" "." "install" GraphDef.RunAction.Ignore []
    let graph =
        { GraphDef.Graph.Nodes =
            [ memberA.Id, memberA
              memberB.Id, memberB
              batchNode.Id, batchNode ] |> Map.ofList
          GraphDef.Graph.RootNodes = Set [ memberA.Id; memberB.Id ]
          GraphDef.Graph.Batches = Map [ batchNode.Id, Set [ memberA.Id; memberB.Id ] ]
          GraphDef.Graph.Phases = Map.empty }

    let schedule = Runner.buildBatchSchedule false graph batchNode (Some (Set [ memberA.Id; memberB.Id ]))

    schedule[0] |> should equal (batchNode.Id, "install")
    schedule[1] |> should equal (memberA.Id, $" {Ansi.Styles.dimwhite}⦙{Ansi.Styles.reset} apps/Api")
    schedule[2] |> should equal (memberB.Id, $" {Ansi.Styles.dimwhite}⦙{Ansi.Styles.reset} libs/MagnusOpera.DbModels.Insights")

[<TestCase("/usr/bin/true", true)>]
[<TestCase("/usr/bin/false", false)>]
let ``run keeps restored batch members as artifact reuses`` command expectedSuccess =
    withTempWorkspace (fun workspace ->
        let operation =
            { GraphDef.ContaineredShellOperation.Image = None
              GraphDef.ContaineredShellOperation.Platform = None
              GraphDef.ContaineredShellOperation.CachePlatform = GraphDef.OperationPlatform.Portable
              GraphDef.ContaineredShellOperation.Cpus = None
              GraphDef.ContaineredShellOperation.Variables = Set.empty
              GraphDef.ContaineredShellOperation.Envs = Map.empty
              GraphDef.ContaineredShellOperation.MetaCommand = "test"
              GraphDef.ContaineredShellOperation.Command = command
              GraphDef.ContaineredShellOperation.Arguments = ""
              GraphDef.ContaineredShellOperation.ErrorLevel = 0 }

        let execMember =
            { buildNode "member-exec" workspace "build" GraphDef.RunAction.Exec [] with
                Phase = Some "application" }
        let restoreMember = buildNode "member-restore" workspace "build" GraphDef.RunAction.Restore []
        let batchNode = buildNode "batch-build" "." "build" GraphDef.RunAction.Exec [ operation ]
        let graph =
            { GraphDef.Graph.Nodes =
                [ execMember.Id, execMember
                  restoreMember.Id, restoreMember
                  batchNode.Id, batchNode ] |> Map.ofList
              GraphDef.Graph.RootNodes = Set [ execMember.Id; restoreMember.Id ]
              GraphDef.Graph.Batches = Map [ batchNode.Id, Set [ execMember.Id; restoreMember.Id ] ]
              GraphDef.Graph.Phases = Map.empty }

        let cache = FakeCache(workspace)
        let provenance: ProvenanceDeclaration =
            { Version = 1; ProducerVersion = "test"; ProductionId = "cached-production"; NodeId = restoreMember.Id; Transformations = []; Dependencies = [] }
        cache.SetSummary(GraphDef.buildCacheKey restoreMember, { successfulCachedSummary restoreMember with Provenance = Some provenance })
        let api = FakeApiClient()
        let options = baseOptions workspace
        let summary = Runner.run options (cache :> Cache.ICache) (Some (api :> Contracts.IApiClient)) graph graph
        summary.Nodes[restoreMember.Id].Provenance |> shouldEqual (Some provenance)
        let report =
            Diagnostics.build {
                Diagnostics.Context.Options = options
                Configuration = None
                FullGraph = Some graph
                SelectedGraph = Some graph
                ResolvedGraph = Some graph
                FinalGraph = Some graph
                Cache = Some (cache :> Cache.ICache)
                Summary = Some summary
                Status = if summary.IsSuccess then "success" else "failure"
                Completeness = "complete"
                Error = None
            }

        cache.Completed |> should equal [ GraphDef.buildCacheKey execMember ]
        cache.Opened |> should equal [ GraphDef.buildCacheKey execMember; GraphDef.buildCacheKey batchNode ]
        api.AddCalls.Length |> should equal 1
        let (_, _, _, _, _, _, _, artifactStartedAt, artifactEndedAt) = api.AddCalls[0]
        api.AddCalls[0] |> should equal (
            execMember.ProjectDir,
            execMember.ProjectName,
            execMember.Target,
            execMember.ProjectHash,
            execMember.TargetHash,
            [ $"artifact-{GraphDef.buildCacheKey execMember}" ],
            expectedSuccess,
            artifactStartedAt,
            artifactEndedAt)
        artifactEndedAt >= artifactStartedAt |> should equal true
        api.UseCalls |> should equal [ (restoreMember.ProjectHash, restoreMember.TargetHash) ]
        api.Lifecycle |> should equal [ "start"; "upload-graph"; "complete" ]
        api.GraphUploads.Length |> should equal 1
        let (_, uploadedNodes) = api.GraphUploads[0]
        uploadedNodes |> List.map (fun node -> node.Id) |> Set.ofList |> should equal (Set [ execMember.Id; restoreMember.Id; batchNode.Id ])
        uploadedNodes |> List.find (fun node -> node.Id = execMember.Id) |> should equal {
            Contracts.BuildGraphNode.Id = execMember.Id
            Contracts.BuildGraphNode.ProjectId = execMember.ProjectId
            Contracts.BuildGraphNode.ProjectName = execMember.ProjectName
            Contracts.BuildGraphNode.ProjectDir = execMember.ProjectDir
            Contracts.BuildGraphNode.Target = execMember.Target
            Contracts.BuildGraphNode.Phase = execMember.Phase
            Contracts.BuildGraphNode.ProjectHash = execMember.ProjectHash
            Contracts.BuildGraphNode.TargetHash = execMember.TargetHash
            Contracts.BuildGraphNode.Dependencies = execMember.Dependencies |> Seq.sort |> List.ofSeq
            PhaseDependencies = []
            Transformations = []
            TargetHashResolved = Some false
            Retryable = None
            Contracts.BuildGraphNode.Artifacts = string execMember.Artifacts
            Contracts.BuildGraphNode.Build = string execMember.Build
            Contracts.BuildGraphNode.Batch = string execMember.Batch
            Contracts.BuildGraphNode.Action = string execMember.Action
            Contracts.BuildGraphNode.Required = execMember.Required
            Contracts.BuildGraphNode.IsBatchNode = false
        }

        match summary.Nodes[execMember.Id].Request with
        | Runner.TaskRequest.Exec -> ()
        | request -> Assert.Fail($"Expected exec request for exec member, got {request}")

        match summary.Nodes[restoreMember.Id].Request with
        | Runner.TaskRequest.Restore -> ()
        | request -> Assert.Fail($"Expected restore request for restored member, got {request}")

        summary.Nodes[execMember.Id].Status.IsSuccess |> should equal expectedSuccess
        // A restored member keeps its cached success even when the batch fails.
        summary.Nodes[restoreMember.Id].Status.IsSuccess |> should equal true
        summary.Nodes |> Map.containsKey batchNode.Id |> should equal false

        let restoreReport = report.Nodes |> List.find (fun node -> node.Id = restoreMember.Id)
        restoreReport.Outcome |> shouldEqual (Some "restore")
        restoreReport.OutcomeReason |> shouldEqual (Some "batch-cache-reuse")
        restoreReport.BatchId |> shouldEqual (Some batchNode.Id)
        report.Batches |> List.map _.Id |> should contain batchNode.Id)

[<Test>]
let ``dependents of restored batch members run when the batch fails`` () =
    withTempWorkspace (fun workspace ->
        let execMember = buildNode "member-exec" workspace "build" GraphDef.RunAction.Exec []
        let restoreMember = buildNode "member-restore" workspace "build" GraphDef.RunAction.Restore []
        let batchNode = buildNode "batch-build" workspace "build" GraphDef.RunAction.Exec [ buildOperation "/usr/bin/false" "" None ]
        let consumer =
            { buildNode "consumer" workspace "test" GraphDef.RunAction.Exec [ buildOperation "/usr/bin/true" "" None ] with
                ClusterHash = None
                Dependencies = Set [ restoreMember.Id ] }
        let graph =
            { GraphDef.Graph.Nodes = Map [ execMember.Id, execMember; restoreMember.Id, restoreMember; batchNode.Id, batchNode; consumer.Id, consumer ]
              GraphDef.Graph.RootNodes = Set [ execMember.Id; consumer.Id ]
              GraphDef.Graph.Batches = Map [ batchNode.Id, Set [ execMember.Id; restoreMember.Id ] ]
              GraphDef.Graph.Phases = Map.empty }
        let cache = FakeCache(workspace)
        cache.SetSummary(GraphDef.buildCacheKey restoreMember, successfulCachedSummary restoreMember)

        let summary = Runner.run (baseOptions workspace) (cache :> Cache.ICache) None graph graph

        summary.IsSuccess |> should equal false
        summary.Nodes[execMember.Id].Status.IsSuccess |> should equal false
        summary.Nodes[restoreMember.Id].Status.IsSuccess |> should equal true
        summary.Nodes[consumer.Id].Request |> should equal Runner.TaskRequest.Exec
        summary.Nodes[consumer.Id].Status.IsSuccess |> should equal true)

[<Test>]
let ``batch republishes a reused member rejected by Insights`` () =
    withTempWorkspace (fun workspace ->
        let memberNode = buildNode "member" workspace "build" GraphDef.RunAction.Restore []
        let batchNode = buildNode "batch" workspace "build" GraphDef.RunAction.Exec [ buildOperation "/usr/bin/true" "" None ]
        let graph =
            { GraphDef.Graph.Nodes = Map [ memberNode.Id, memberNode; batchNode.Id, batchNode ]
              GraphDef.Graph.RootNodes = Set [ memberNode.Id ]
              GraphDef.Graph.Batches = Map [ batchNode.Id, Set [ memberNode.Id ] ]
              GraphDef.Graph.Phases = Map.empty }
        let cache = FakeCache(workspace)
        cache.SetSummary(GraphDef.buildCacheKey memberNode, successfulCachedSummary memberNode)
        let api = FakeApiClient(useArtifactError = Contracts.ArtifactUnavailableException("pending"))
        let summary = Runner.run (baseOptions workspace) (cache :> Cache.ICache) (Some (api :> Contracts.IApiClient)) graph graph
        summary.IsSuccess |> should equal true
        summary.Nodes[memberNode.Id].Request |> should equal Runner.TaskRequest.Exec
        api.AddCalls.Length |> should equal 1
        api.UseCalls.Length |> should equal 1)

[<TestCase(true)>]
[<TestCase(false)>]
let ``batch prepares cached outputs under its lock and executes restore misses in the batch`` restoreAvailable =
    withTempWorkspace (fun workspace ->
        let projectDir = Path.Combine(workspace, "project")
        let generatedDir = Path.Combine(projectDir, "generated")
        let cachedDir = Path.Combine(workspace, "cached")
        Directory.CreateDirectory(generatedDir) |> ignore
        Directory.CreateDirectory(Path.Combine(cachedDir, "generated")) |> ignore
        File.WriteAllText(Path.Combine(cachedDir, "generated", "binary.txt"), "cached-binary")
        File.WriteAllText(Path.Combine(generatedDir, "stale.txt"), "stale")
        let marker = Path.Combine(workspace, "batch-ran.txt")
        let script = Path.Combine(workspace, "batch.sh")
        let precondition =
            if restoreAvailable then
                $"test \"$(cat '{generatedDir}/binary.txt')\" = cached-binary && test ! -e '{generatedDir}/stale.txt'"
            else
                $"test ! -e '{generatedDir}/binary.txt' && test -e '{generatedDir}/stale.txt'"
        File.WriteAllText(script, $"{precondition} && touch '{marker}'")

        let lockName = $"batch-restore-{Guid.NewGuid():N}"
        let lockPath = TargetLock.lockFilePath (Cache.createTerrabuildProfile()) lockName
        let mutable restores = 0
        let assertLeaseHeld () =
            restores <- restores + 1
            let mutable held = false
            try
                use _stream = new FileStream(lockPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None)
                ()
            with :? IOException -> held <- true
            held |> should equal true

        let restored =
            { buildNode "restored" projectDir "build" GraphDef.RunAction.Restore [ buildOperation "/usr/bin/false" "" None ] with
                Locks = Set [ lockName ]
                Outputs = Set [ "generated/**" ] }
        let executing = buildNode "executing" workspace "build" GraphDef.RunAction.Exec []
        let batch =
            { buildNode "batch" workspace "build" GraphDef.RunAction.Exec [ buildOperation "/bin/sh" $"\"{script}\"" None ] with
                Locks = restored.Locks }
        let graph: GraphDef.Graph =
            { GraphDef.Graph.Nodes = Map [ restored.Id, restored; executing.Id, executing; batch.Id, batch ]
              RootNodes = Set [ restored.Id; executing.Id ]
              Batches = Map [ batch.Id, Set [ restored.Id; executing.Id ] ]
              Phases = Map.empty }
        let cache = FakeCache(workspace, onRestore = assertLeaseHeld)
        if restoreAvailable then
            cache.SetSummary(GraphDef.buildCacheKey restored, successfulCachedSummary restored)
            cache.SetRestoreOutputs(GraphDef.buildCacheKey restored, cachedDir)
        let api = FakeApiClient()
        let summary = Runner.run (baseOptions workspace) (cache :> Cache.ICache) (Some (api :> Contracts.IApiClient)) graph graph

        restores |> should equal 1
        summary.IsSuccess |> should equal true
        File.Exists(marker) |> should equal true
        summary.Nodes[restored.Id].Request |> should equal (if restoreAvailable then Runner.TaskRequest.Restore else Runner.TaskRequest.Exec)
        cache.Completed |> List.contains (GraphDef.buildCacheKey restored) |> should equal (not restoreAvailable)
        api.UseCalls.Length |> should equal (if restoreAvailable then 1 else 0)
        api.AddCalls.Length |> should equal (if restoreAvailable then 1 else 2))

[<Test>]
let ``batch output staging completes while named target lock is held`` () =
    withTempWorkspace (fun workspace ->
        withEnvironmentVariable "HOME" workspace (fun () ->
            DiagnosticsTelemetry.reset true
            let projectDir = Path.Combine(workspace, "project")
            Directory.CreateDirectory(projectDir) |> ignore
            let output = Path.Combine(projectDir, "generated.txt")
            let lockName = "batch-finalization"
            let lockPath = TargetLock.lockFilePath (Path.Combine(workspace, ".terrabuild")) lockName
            let mutable observedLease = false

            let assertLeaseHeld () =
                try
                    use _stream = new FileStream(lockPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None)
                    observedLease <- false
                with :? IOException ->
                    observedLease <- true

            let memberNode =
                { buildNode "member-exec" projectDir "build" GraphDef.RunAction.Exec [] with
                    Locks = Set [ lockName ]
                    Outputs = Set [ "generated.txt" ] }
            let batchNode =
                { buildNode "batch-build" "." "build" GraphDef.RunAction.Exec [ buildOperation "/usr/bin/touch" output None ] with
                    Locks = Set [ lockName ] }
            let graph =
                { GraphDef.Graph.Nodes = Map [ memberNode.Id, memberNode; batchNode.Id, batchNode ]
                  GraphDef.Graph.RootNodes = Set [ memberNode.Id ]
                  GraphDef.Graph.Batches = Map [ batchNode.Id, Set [ memberNode.Id ] ]
                  GraphDef.Graph.Phases = Map.empty }

            let cache = FakeCache(workspace, assertLeaseHeld)
            let summary = Runner.run (baseOptions workspace) (cache :> Cache.ICache) None graph graph

            summary.IsSuccess |> should equal true
            observedLease |> should equal true
            cache.Completed |> should equal [ GraphDef.buildCacheKey memberNode ]
            let batchEvents =
                DiagnosticsTelemetry.snapshot().TaskEvents
                |> List.filter (fun event -> event.TaskId = batchNode.Id)
                |> List.map _.Event
            batchEvents |> should contain "finalization-started"
            batchEvents |> should contain "finalization-ended"))

[<Test>]
let ``managed output restore completes while named target lock is held`` () =
    withTempWorkspace (fun workspace ->
        withEnvironmentVariable "HOME" workspace (fun () ->
            let projectDir = Path.Combine(workspace, "project")
            Directory.CreateDirectory(projectDir) |> ignore
            let lockName = "restore-finalization"
            let lockPath = TargetLock.lockFilePath (Path.Combine(workspace, ".terrabuild")) lockName
            let mutable observedLease = false

            let assertLeaseHeld () =
                try
                    use _stream = new FileStream(lockPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None)
                    observedLease <- false
                with :? IOException ->
                    observedLease <- true

            let node =
                { buildNode "restore-node" projectDir "build" GraphDef.RunAction.Restore [] with
                    Locks = Set [ lockName ]
                    Outputs = Set [ "generated/**" ]
                    Artifacts = GraphDef.ArtifactMode.Managed }
            let graph =
                { GraphDef.Graph.Nodes = Map [ node.Id, node ]
                  GraphDef.Graph.RootNodes = Set [ node.Id ]
                  GraphDef.Graph.Batches = Map.empty
                  GraphDef.Graph.Phases = Map.empty }
            let cache = FakeCache(workspace, onRestore = assertLeaseHeld)
            let cachedSummary =
                { Cache.TargetSummary.Provenance = None
                  Cache.TargetSummary.Project = node.ProjectDir
                  Cache.TargetSummary.Target = node.Target
                  Cache.TargetSummary.Operations = []
                  Cache.TargetSummary.Outputs = Cache.OutputState.Stored
                  Cache.TargetSummary.IsSuccessful = true
                  Cache.TargetSummary.StartedAt = DateTime.UtcNow.AddMinutes(-1.0)
                  Cache.TargetSummary.EndedAt = DateTime.UtcNow
                  Cache.TargetSummary.Duration = TimeSpan.FromSeconds(1.0)
                  Cache.TargetSummary.Cache = node.Artifacts }
            cache.SetSummary(GraphDef.buildCacheKey node, cachedSummary)

            let summary = Runner.run (baseOptions workspace) (cache :> Cache.ICache) None graph graph

            summary.IsSuccess |> should equal true
            observedLease |> should equal true))

[<Test>]
let ``missing cached outputs fall back to target execution`` () =
    withTempWorkspace (fun workspace ->
        DiagnosticsTelemetry.reset true
        let marker = Path.Combine(workspace, "rebuilt.txt")
        let node =
            { buildNode "restore-miss" workspace "build" GraphDef.RunAction.Restore [ buildOperation "/usr/bin/touch" marker None ] with
                Outputs = Set [ "rebuilt.txt" ]
                Artifacts = GraphDef.ArtifactMode.Managed }
        let graph =
            { GraphDef.Graph.Nodes = Map [ node.Id, node ]
              GraphDef.Graph.RootNodes = Set [ node.Id ]
              GraphDef.Graph.Batches = Map.empty
              GraphDef.Graph.Phases = Map.empty }
        let cache = FakeCache(workspace)

        let options = baseOptions workspace
        let summary = Runner.run options (cache :> Cache.ICache) None graph graph
        let report =
            Diagnostics.build {
                Diagnostics.Context.Options = options
                Configuration = None
                FullGraph = Some graph
                SelectedGraph = Some graph
                ResolvedGraph = Some graph
                FinalGraph = Some graph
                Cache = Some (cache :> Cache.ICache)
                Summary = Some summary
                Status = "success"
                Completeness = "complete"
                Error = None
            }

        File.Exists(marker) |> should equal true
        summary.IsSuccess |> should equal true
        summary.Nodes[node.Id].Request |> should equal Runner.TaskRequest.Exec
        let nodeReport = report.Nodes |> List.exactlyOne
        nodeReport.Outcome |> shouldEqual (Some "execute")
        nodeReport.OutcomeReason |> shouldEqual (Some "restore-missed")
        (report.Executions |> List.exactlyOne).Kind |> should equal "execution")

[<TestCase(true)>]
[<TestCase(false)>]
let ``unavailable Insights artifacts rebuild but other API failures propagate`` unavailable =
    withTempWorkspace (fun workspace ->
        let marker = Path.Combine(workspace, "rebuilt.txt")
        let node =
            { buildNode "rejected-restore" workspace "build" GraphDef.RunAction.Restore [ buildOperation "/usr/bin/touch" marker None ] with
                Outputs = Set [ "rebuilt.txt" ]
                Artifacts = GraphDef.ArtifactMode.Managed }
        let graph =
            { GraphDef.Graph.Nodes = Map [ node.Id, node ]
              GraphDef.Graph.RootNodes = Set [ node.Id ]
              GraphDef.Graph.Batches = Map.empty
              GraphDef.Graph.Phases = Map.empty }
        let cache = FakeCache(workspace)
        cache.SetSummary(GraphDef.buildCacheKey node,
            { Cache.TargetSummary.Provenance = None
              Cache.TargetSummary.Project = workspace
              Target = "build"
              Operations = []
              Outputs = Cache.OutputState.Stored
              IsSuccessful = true
              StartedAt = DateTime.UtcNow.AddMinutes(-1.0)
              EndedAt = DateTime.UtcNow
              Duration = TimeSpan.FromMinutes(1.0)
              Cache = node.Artifacts })
        let error: exn =
            if unavailable then Contracts.ArtifactUnavailableException("cached-target")
            else Errors.TerrabuildException("Forbidden", Errors.ErrorArea.Auth)
        let api = FakeApiClient(useArtifactError = error)
        let run () = Runner.run (baseOptions workspace) (cache :> Cache.ICache) (Some (api :> Contracts.IApiClient)) graph graph
        if unavailable then
            let summary = run ()
            summary.IsSuccess |> should equal true
            summary.Nodes[node.Id].Request |> should equal Runner.TaskRequest.Exec
            File.Exists(marker) |> should equal true
            api.AddCalls.Length |> should equal 1
        else
            Assert.Throws<Runner.RunFailure>(Action(fun () -> run () |> ignore)) |> ignore
            File.Exists(marker) |> should equal false
            api.AddCalls |> should be Empty)

[<Test>]
let ``summary reuse rejected by Insights does not carry the cached production`` () =
    withTempWorkspace (fun workspace ->
        let node = buildNode "summary-node" workspace "build" GraphDef.RunAction.Summary []
        let graph =
            { GraphDef.Graph.Nodes = Map [ node.Id, node ]
              GraphDef.Graph.RootNodes = Set [ node.Id ]
              GraphDef.Graph.Batches = Map.empty
              GraphDef.Graph.Phases = Map.empty }
        let cachedProduction: Contracts.ProvenanceDeclaration =
            { Version = 1; ProducerVersion = "test"; ProductionId = "stale-production"; NodeId = node.Id
              Transformations = []; Dependencies = [] }
        let cache = FakeCache(workspace)
        cache.SetSummary(GraphDef.buildCacheKey node,
            { Cache.TargetSummary.Provenance = Some cachedProduction
              Cache.TargetSummary.Project = workspace
              Target = "build"
              Operations = []
              Outputs = Cache.OutputState.Stored
              IsSuccessful = true
              StartedAt = DateTime.UtcNow.AddMinutes(-1.0)
              EndedAt = DateTime.UtcNow
              Duration = TimeSpan.FromMinutes(1.0)
              Cache = node.Artifacts })
        let api = FakeApiClient(useArtifactError = Contracts.ArtifactUnavailableException("summary-node"))
        let summary = Runner.run (baseOptions workspace) (cache :> Cache.ICache) (Some (api :> Contracts.IApiClient)) graph graph
        api.UseCalls.Length |> should equal 1
        summary.Nodes[node.Id].Provenance.IsNone |> should equal true)

[<Test>]
let ``named target lock waits are reported separately from execution`` () =
    withTempWorkspace (fun workspace ->
        withEnvironmentVariable "HOME" workspace (fun () ->
            DiagnosticsTelemetry.reset true
            try
                let lockName = "reported-lock"
                let profile = Path.Combine(workspace, ".terrabuild")
                let heldLease = TargetLock.acquireAt profile (Set [ lockName ])
                let release =
                    System.Threading.Tasks.Task.Run(fun () ->
                        System.Threading.Thread.Sleep(200)
                        heldLease.Dispose())

                let node =
                    { buildNode "locked-node" workspace "build" GraphDef.RunAction.Exec [ buildOperation "/usr/bin/true" "" None ] with
                        Locks = Set [ lockName ] }
                let graph =
                    { GraphDef.Graph.Nodes = Map [ node.Id, node ]
                      GraphDef.Graph.RootNodes = Set [ node.Id ]
                      GraphDef.Graph.Batches = Map.empty
                      GraphDef.Graph.Phases = Map.empty }
                let cache = FakeCache(workspace)
                let options = { baseOptions workspace with Debug = true }
                let summary = Runner.run options (cache :> Cache.ICache) None graph graph
                release.Wait()

                let report =
                    Diagnostics.build {
                        Diagnostics.Context.Options = options
                        Configuration = None
                        FullGraph = Some graph
                        SelectedGraph = Some graph
                        ResolvedGraph = Some graph
                        FinalGraph = Some graph
                        Cache = Some (cache :> Cache.ICache)
                        Summary = Some summary
                        Status = "success"
                        Completeness = "complete"
                        Error = None
                    }

                let execution = report.Executions |> List.exactlyOne
                execution.Events |> List.map _.Event
                |> should contain "lock-wait-started"
                execution.Events |> List.map _.Event
                |> should contain "lock-acquired"
                execution.LockWaitMs |> Option.defaultValue 0.0 |> should be (greaterThanOrEqualTo 150.0)
                execution.DurationMs |> Option.defaultValue Double.MaxValue |> should be (lessThan 150.0)
                report.Nodes |> List.exactlyOne |> _.Locks |> should equal [ lockName ]
            finally
                DiagnosticsTelemetry.reset false))

[<Test>]
let ``run includes repository in uploaded graph hash`` () =
    withTempWorkspace (fun workspace ->
        let operation =
            { GraphDef.ContaineredShellOperation.Image = None
              GraphDef.ContaineredShellOperation.Platform = None
              GraphDef.ContaineredShellOperation.CachePlatform = GraphDef.OperationPlatform.Portable
              GraphDef.ContaineredShellOperation.Cpus = None
              GraphDef.ContaineredShellOperation.Variables = Set.empty
              GraphDef.ContaineredShellOperation.Envs = Map.empty
              GraphDef.ContaineredShellOperation.MetaCommand = "test"
              GraphDef.ContaineredShellOperation.Command = "/usr/bin/true"
              GraphDef.ContaineredShellOperation.Arguments = ""
              GraphDef.ContaineredShellOperation.ErrorLevel = 0 }

        let memberNode = buildNode "member-exec" workspace "build" GraphDef.RunAction.Exec []
        let batchNode = buildNode "batch-build" "." "build" GraphDef.RunAction.Exec [ operation ]
        let graph =
            { GraphDef.Graph.Nodes =
                [ memberNode.Id, memberNode
                  batchNode.Id, batchNode ] |> Map.ofList
              GraphDef.Graph.RootNodes = Set [ memberNode.Id ]
              GraphDef.Graph.Batches = Map [ batchNode.Id, Set [ memberNode.Id ] ]
              GraphDef.Graph.Phases = Map.empty }

        let runForRepository repository =
            let cache = FakeCache(workspace)
            let api = FakeApiClient()
            let options =
                { baseOptions workspace with
                    ConfigOptions.Options.Repository = repository }
            Runner.run options (cache :> Cache.ICache) (Some (api :> Contracts.IApiClient)) graph graph |> ignore
            let (graphHash, _) = api.GraphUploads |> List.exactlyOne
            graphHash

        let firstHash = runForRepository "acme/repo-a"
        let secondHash = runForRepository "acme/repo-b"

        firstHash = secondHash |> should equal false)

let private captureProgress run =
    use writer = new StringWriter()
    let previous = Console.Out
    try
        Console.SetOut writer
        let result = run ()
        result, writer.ToString()
    finally
        Console.SetOut previous

[<Test>]
let ``run finalizes Insights as failed when artifact publication throws`` () =
    withTempWorkspace (fun workspace ->
        let node =
            buildNode
                "failed-publication"
                workspace
                "build"
                GraphDef.RunAction.Exec
                [ buildOperation "/usr/bin/true" "" None ]
        let graph =
            { GraphDef.Graph.Nodes = Map [ node.Id, node ]
              GraphDef.Graph.RootNodes = Set [ node.Id ]
              GraphDef.Graph.Batches = Map.empty
              GraphDef.Graph.Phases = Map.empty }
        let cache = FakeCache(workspace)
        let api = FakeApiClient(failAddArtifact = true)

        let failure, output =
            captureProgress (fun () ->
                Assert.Throws<Runner.RunFailure>(Action(fun () ->
                    Runner.run (baseOptions workspace) cache (Some api) graph graph |> ignore))
                |> Option.ofObj
                |> Option.get)

        output |> should haveSubstring $"{Ansi.Emojis.checkmark} {Ansi.Styles.reset} build {workspace}"
        output |> should haveSubstring $"{Ansi.Emojis.crossmark} {Ansi.Styles.reset} Background publication (0/1)"
        failure.Summary.IsSuccess |> should equal true
        failure.Summary.Nodes[node.Id].Request |> should equal Runner.TaskRequest.Exec
        failure.Summary.Nodes[node.Id].Status.IsSuccess |> should equal true

        api.Lifecycle |> should equal [ "start"; "upload-graph"; "complete" ]
        api.Completions |> should equal [ false ])

[<Test>]
let ``run disposes cache staging when output preparation throws`` () =
    withTempWorkspace (fun workspace ->
        let output = Path.Combine(workspace, "generated.txt")
        let node =
            { buildNode "failed-staging" workspace "build" GraphDef.RunAction.Exec [ buildOperation "/usr/bin/touch" output None ] with
                Outputs = Set [ "generated.txt" ] }
        let graph =
            { GraphDef.Graph.Nodes = Map [ node.Id, node ]
              GraphDef.Graph.RootNodes = Set [ node.Id ]
              GraphDef.Graph.Batches = Map.empty
              GraphDef.Graph.Phases = Map.empty }
        let cache = FakeCache(workspace, onStoreOutputs = fun () -> failwith "staging failed")

        Assert.Throws<Runner.RunFailure>(Action(fun () ->
            Runner.run (baseOptions workspace) (cache :> Cache.ICache) None graph graph |> ignore))
        |> ignore

        cache.Disposed |> should contain (GraphDef.buildCacheKey node))

[<Test>]
let ``run disposes every batch entry when member preparation throws`` () =
    withTempWorkspace (fun workspace ->
        let output = Path.Combine(workspace, "generated.txt")
        let first =
            { buildNode "first-member" workspace "build" GraphDef.RunAction.Exec [] with
                Outputs = Set [ "generated.txt" ] }
        let second =
            { buildNode "second-member" workspace "build" GraphDef.RunAction.Exec [] with
                Outputs = Set [ "generated.txt" ] }
        let batch = buildNode "batch-build" workspace "build" GraphDef.RunAction.Exec [ buildOperation "/usr/bin/touch" output None ]
        let graph =
            { GraphDef.Graph.Nodes = Map [ first.Id, first; second.Id, second; batch.Id, batch ]
              GraphDef.Graph.RootNodes = Set [ first.Id; second.Id ]
              GraphDef.Graph.Batches = Map [ batch.Id, Set [ first.Id; second.Id ] ]
              GraphDef.Graph.Phases = Map.empty }
        let cache = FakeCache(workspace, onStoreOutputs = fun () -> failwith "staging failed")

        Assert.Throws<Runner.RunFailure>(Action(fun () ->
            Runner.run (baseOptions workspace) (cache :> Cache.ICache) None graph graph |> ignore))
        |> ignore

        cache.Disposed |> Set.ofList
        |> should equal (Set [ GraphDef.buildCacheKey first; GraphDef.buildCacheKey second; GraphDef.buildCacheKey batch ]))

[<Test>]
let ``run normalizes equivalent repository identities in uploaded graph hash`` () =
    withTempWorkspace (fun workspace ->
        let operation =
            { GraphDef.ContaineredShellOperation.Image = None
              GraphDef.ContaineredShellOperation.Platform = None
              GraphDef.ContaineredShellOperation.CachePlatform = GraphDef.OperationPlatform.Portable
              GraphDef.ContaineredShellOperation.Cpus = None
              GraphDef.ContaineredShellOperation.Variables = Set.empty
              GraphDef.ContaineredShellOperation.Envs = Map.empty
              GraphDef.ContaineredShellOperation.MetaCommand = "test"
              GraphDef.ContaineredShellOperation.Command = "/usr/bin/true"
              GraphDef.ContaineredShellOperation.Arguments = ""
              GraphDef.ContaineredShellOperation.ErrorLevel = 0 }

        let memberNode = buildNode "member-exec" workspace "build" GraphDef.RunAction.Exec []
        let batchNode = buildNode "batch-build" "." "build" GraphDef.RunAction.Exec [ operation ]
        let graph =
            { GraphDef.Graph.Nodes =
                [ memberNode.Id, memberNode
                  batchNode.Id, batchNode ] |> Map.ofList
              GraphDef.Graph.RootNodes = Set [ memberNode.Id ]
              GraphDef.Graph.Batches = Map [ batchNode.Id, Set [ memberNode.Id ] ]
              GraphDef.Graph.Phases = Map.empty }

        let runForRepository repository =
            let cache = FakeCache(workspace)
            let api = FakeApiClient()
            let options =
                { baseOptions workspace with
                    ConfigOptions.Options.Repository = repository }
            Runner.run options (cache :> Cache.ICache) (Some (api :> Contracts.IApiClient)) graph graph |> ignore
            let (graphHash, _) = api.GraphUploads |> List.exactlyOne
            graphHash

        let firstHash = runForRepository "git@github.com:acme/repo.git"
        let secondHash = runForRepository "acme/repo"

        firstHash |> should equal secondHash)

[<Test>]
let ``run restores the exact cached output set for lazy dependencies`` () =
    withTempWorkspace (fun workspace ->
        let genProjectDir = Path.Combine(workspace, "gen")
        let buildProjectDir = Path.Combine(workspace, "build")
        Directory.CreateDirectory(genProjectDir) |> ignore
        Directory.CreateDirectory(buildProjectDir) |> ignore

        let generatedDir = Path.Combine(genProjectDir, "generated")
        Directory.CreateDirectory(generatedDir) |> ignore
        File.WriteAllText(Path.Combine(generatedDir, "cached.txt"), "old-content")
        File.WriteAllText(Path.Combine(generatedDir, "stale.txt"), "stale-content")
        File.WriteAllText(Path.Combine(genProjectDir, "unrelated.txt"), "unrelated-content")

        let genNode =
            { buildNode "gen" genProjectDir "gen" GraphDef.RunAction.Restore []
                with Build = GraphDef.BuildMode.Lazy
                     Outputs = Set [ "generated/**" ] }

        let operation =
            { GraphDef.ContaineredShellOperation.Image = None
              GraphDef.ContaineredShellOperation.Platform = None
              GraphDef.ContaineredShellOperation.CachePlatform = GraphDef.OperationPlatform.Portable
              GraphDef.ContaineredShellOperation.Cpus = None
              GraphDef.ContaineredShellOperation.Variables = Set.empty
              GraphDef.ContaineredShellOperation.Envs = Map.empty
              GraphDef.ContaineredShellOperation.MetaCommand = "test"
              GraphDef.ContaineredShellOperation.Command = "/usr/bin/true"
              GraphDef.ContaineredShellOperation.Arguments = ""
              GraphDef.ContaineredShellOperation.ErrorLevel = 0 }

        let buildNode =
            { buildNode "build" buildProjectDir "build" GraphDef.RunAction.Exec [ operation ]
                with Dependencies = Set [ genNode.Id ]
                     Outputs = Set [ "compiled.txt" ] }

        let graph =
            { GraphDef.Graph.Nodes =
                [ genNode.Id, genNode
                  buildNode.Id, buildNode ] |> Map.ofList
              GraphDef.Graph.RootNodes = Set [ buildNode.Id ]
              GraphDef.Graph.Batches = Map.empty
              GraphDef.Graph.Phases = Map.empty }

        let cache = FakeCache(workspace)
        let api = FakeApiClient()

        let makeSummary (node: GraphDef.Node) (files: (string * string) list) =
            let cacheOutputs = Path.Combine(workspace, $"cache-{node.Id}")
            Directory.CreateDirectory(cacheOutputs) |> ignore
            for filename, content in files do
                let output = Path.Combine(cacheOutputs, filename)
                Path.GetDirectoryName(output)
                |> Option.ofObj
                |> Option.iter (fun directory -> Directory.CreateDirectory(directory) |> ignore)
                File.WriteAllText(output, content)
            ({ Cache.TargetSummary.Provenance = None
               Cache.TargetSummary.Project = node.ProjectDir
               Cache.TargetSummary.Target = node.Target
               Cache.TargetSummary.Operations = []
               Cache.TargetSummary.Outputs = Cache.OutputState.Stored
               Cache.TargetSummary.IsSuccessful = true
               Cache.TargetSummary.StartedAt = DateTime.UtcNow.AddMinutes(-1.0)
               Cache.TargetSummary.EndedAt = DateTime.UtcNow
               Cache.TargetSummary.Duration = TimeSpan.FromSeconds(1.0)
               Cache.TargetSummary.Cache = node.Artifacts }, cacheOutputs)

        let cacheKey = GraphDef.buildCacheKey genNode
        let cachedSummary, cachedOutputs =
            makeSummary genNode [ "generated/cached.txt", "cached-content"; "generated/new.txt", "new-content" ]
        cache.SetSummary(cacheKey, cachedSummary)
        cache.SetRestoreOutputs(cacheKey, cachedOutputs)
        let summary = Runner.run (baseOptions workspace) (cache :> Cache.ICache) (Some (api :> Contracts.IApiClient)) graph graph

        File.ReadAllText(Path.Combine(generatedDir, "cached.txt")) |> should equal "cached-content"
        File.ReadAllText(Path.Combine(generatedDir, "new.txt")) |> should equal "new-content"
        File.Exists(Path.Combine(generatedDir, "stale.txt")) |> should equal false
        File.ReadAllText(Path.Combine(genProjectDir, "unrelated.txt")) |> should equal "unrelated-content"
        cache.Completed |> should equal [ GraphDef.buildCacheKey buildNode ]
        api.AddCalls.Length |> should equal 1
        let (_, _, _, _, _, _, _, artifactStartedAt, artifactEndedAt) = api.AddCalls[0]
        api.AddCalls[0] |> should equal (
            buildNode.ProjectDir,
            buildNode.ProjectName,
            buildNode.Target,
            buildNode.ProjectHash,
            buildNode.TargetHash,
            [ $"artifact-{GraphDef.buildCacheKey buildNode}" ],
            true,
            artifactStartedAt,
            artifactEndedAt)
        artifactEndedAt >= artifactStartedAt |> should equal true
        api.UseCalls |> should equal [ (genNode.ProjectHash, genNode.TargetHash) ]

        summary.Nodes[genNode.Id].Request |> should equal Runner.TaskRequest.Restore
        summary.Nodes[buildNode.Id].Request |> should equal Runner.TaskRequest.Exec
        summary.Nodes[genNode.Id].Status.IsSuccess |> should equal true
        summary.Nodes[buildNode.Id].Status.IsSuccess |> should equal true)

[<Test>]
let ``runner waits for every prerequisite phase dependency`` () =
    withTempWorkspace (fun workspace ->
        let marker = Path.Combine(workspace, "toolchain-ready")
        let tool =
            { buildNode "tool" workspace "dist" GraphDef.RunAction.Exec [ buildOperation "/usr/bin/touch" marker None ] with
                Phase = Some "toolchains" }
        let app =
            { buildNode "app" workspace "build" GraphDef.RunAction.Exec [ buildOperation "/usr/bin/stat" marker None ] with
                Phase = Some "application"
                Dependencies = Set [ tool.Id ] }
        let graph =
            { GraphDef.Graph.Nodes = Map [ tool.Id, tool; app.Id, app ]
              GraphDef.Graph.RootNodes = Set [ app.Id ]
              GraphDef.Graph.Batches = Map.empty
              GraphDef.Graph.Phases = Map [ "toolchains", Set.empty; "application", Set [ "toolchains" ] ] }

        let summary = Runner.run (baseOptions workspace) (FakeCache(workspace) :> Cache.ICache) None graph graph

        File.Exists marker |> should equal true
        summary.IsSuccess |> should equal true)

[<Test>]
let ``runner reports cached failures as summaries rather than restores`` () =
    withTempWorkspace (fun workspace ->
        let node = buildNode "cached-failure" workspace "build" GraphDef.RunAction.Summary []
        let graph =
            { GraphDef.Graph.Nodes = Map [ node.Id, node ]
              GraphDef.Graph.RootNodes = Set [ node.Id ]
              GraphDef.Graph.Batches = Map.empty
              GraphDef.Graph.Phases = Map.empty }
        let cachedFailure =
            { Cache.TargetSummary.Provenance = None
              Cache.TargetSummary.Project = node.ProjectDir
              Cache.TargetSummary.Target = node.Target
              Cache.TargetSummary.Operations = []
              Cache.TargetSummary.Outputs = Cache.OutputState.Empty
              Cache.TargetSummary.IsSuccessful = false
              Cache.TargetSummary.StartedAt = DateTime.UtcNow.AddMinutes(-1.0)
              Cache.TargetSummary.EndedAt = DateTime.UtcNow
              Cache.TargetSummary.Duration = TimeSpan.FromSeconds(1.0)
              Cache.TargetSummary.Cache = node.Artifacts }
        let cache = FakeCache(workspace)
        cache.SetSummary(GraphDef.buildCacheKey node, cachedFailure)

        let summary = Runner.run (baseOptions workspace) (cache :> Cache.ICache) None graph graph

        summary.Nodes[node.Id].Request |> should equal Runner.TaskRequest.Summary
        summary.Nodes[node.Id].Status.IsSuccess |> should equal false)

[<Test>]
let ``runner does not execute a downstream phase after prerequisite failure`` () =
    withTempWorkspace (fun workspace ->
        let downstreamMarker = Path.Combine(workspace, "application-ran")
        let tool =
            { buildNode "tool" workspace "dist" GraphDef.RunAction.Exec [ buildOperation "/usr/bin/false" "" None ] with
                Phase = Some "toolchains" }
        let app =
            { buildNode "app" workspace "build" GraphDef.RunAction.Exec [ buildOperation "/usr/bin/touch" downstreamMarker None ] with
                Phase = Some "application"
                Dependencies = Set [ tool.Id ] }
        let graph =
            { GraphDef.Graph.Nodes = Map [ tool.Id, tool; app.Id, app ]
              GraphDef.Graph.RootNodes = Set [ app.Id ]
              GraphDef.Graph.Batches = Map.empty
              GraphDef.Graph.Phases = Map [ "toolchains", Set.empty; "application", Set [ "toolchains" ] ] }

        let summary = Runner.run (baseOptions workspace) (FakeCache(workspace) :> Cache.ICache) None graph graph

        File.Exists downstreamMarker |> should equal false
        summary.IsSuccess |> should equal false
        match summary.Nodes[app.Id].Status with
        | Runner.TaskStatus.Blocked (_, dependencies) -> dependencies |> should equal [ tool.Id ]
        | status -> failwith $"Expected the downstream task to be blocked, got {status}"
        summary.Nodes[app.Id].Request |> should equal Runner.TaskRequest.Exec)

[<Test>]
let ``batch members preserve logical lineage and publish dependencies first`` () =
    withTempWorkspace (fun workspace ->
        let upstream = { provenanceNode "z-upstream" with ProjectDir = workspace }
        let downstream = { provenanceNode "a-downstream" with ProjectDir = workspace; Dependencies = Set [upstream.Id] }
        let batch = buildNode "batch-provenance" workspace "build" GraphDef.RunAction.Exec [buildOperation "/usr/bin/true" "" None]
        let graph = {
            GraphDef.Graph.Nodes = Map [upstream.Id, upstream; downstream.Id, downstream; batch.Id, batch]
            GraphDef.Graph.RootNodes = Set [downstream.Id]
            GraphDef.Graph.Batches = Map [batch.Id, Set [upstream.Id; downstream.Id]]
            GraphDef.Graph.Phases = Map.empty }
        let cache = FakeCache(workspace)
        let api = FakeApiClient()
        let summary = Runner.run (baseOptions workspace) (cache :> Cache.ICache) (Some (api :> Contracts.IApiClient)) graph graph
        summary.IsSuccess |> should equal true
        let original = summary.Nodes[upstream.Id].Provenance.Value
        let produced = summary.Nodes[downstream.Id].Provenance.Value
        produced.Dependencies.Head.ProductionId |> shouldEqual (Some original.ProductionId)
        api.AddCalls |> List.map (fun (_, _, _, hash, _, _, _, _, _) -> hash) |> should equal [upstream.ProjectHash; downstream.ProjectHash])

[<Test>]
let ``unscheduled external dependencies do not cite unconfirmed cached productions`` () =
    withTempWorkspace (fun workspace ->
        let image =
            { buildNode "image" workspace "dist" GraphDef.RunAction.Restore [] with
                Artifacts = GraphDef.ArtifactMode.External
                Required = false }
        let deploy =
            { buildNode "deploy" workspace "deploy" GraphDef.RunAction.Exec [ buildOperation "/usr/bin/true" "" None ] with
                Dependencies = Set [ image.Id ] }
        let graph = {
            GraphDef.Graph.Nodes = Map [ image.Id, image; deploy.Id, deploy ]
            GraphDef.Graph.RootNodes = Set [ deploy.Id ]
            GraphDef.Graph.Batches = Map.empty
            GraphDef.Graph.Phases = Map.empty }
        let cachedProduction: Contracts.ProvenanceDeclaration = {
            Version = 1; ProducerVersion = "test"; ProductionId = "image-production"; NodeId = image.Id
            Transformations = []; Dependencies = [] }
        let cache = FakeCache(workspace)
        cache.SetSummary(GraphDef.buildCacheKey image, { successfulCachedSummary image with Provenance = Some cachedProduction })
        let api = FakeApiClient()

        let summary = Runner.run (baseOptions workspace) (cache :> Cache.ICache) (Some (api :> Contracts.IApiClient)) graph graph

        summary.IsSuccess |> should equal true
        summary.Nodes.ContainsKey image.Id |> should equal false
        let produced = summary.Nodes[deploy.Id].Provenance.Value
        produced.Dependencies |> List.map (fun dependency -> dependency.NodeId, dependency.ProductionId)
        |> shouldEqual [ image.Id, None ]
        api.UseCalls |> should be Empty)

[<Test>]
let ``resolution carries invoked declaration without changing operation cache input`` () =
    withTempWorkspace (fun workspace ->
        let scriptPath = Path.Combine(workspace, "extension.fss")
        File.WriteAllText(scriptPath, """
[<export([Dispatch; Cache Remote])>] let dispatch context (preserve: bool) =
  { Batchable = false; Operations = [{ Command = "echo"; Arguments = "same"; ErrorLevel = 0 }]; PreserveProvenance = if preserve then Preserved else Broken }

        """.Trim())
        let script = Extensions.lazyLoadScript workspace [] "custom" (Some "extension.fss") |> _.Value
        let target: Configuration.Target = {
            Hash = "target"; ClusterHash = "cluster"; Build = None; Batch = GraphDef.BatchMode.Never
            Phase = None; Lock = None; DependsOn = Set.empty; Outputs = Set.empty; Cache = None; Retryable = None
            EvaluationInputs = []; EnvironmentSensitive = None
            Steps = [{ Hash = "step"; Image = None; Platform = None; Cpus = None; ContainerVariables = Set.empty
                       Envs = Map.empty; Extension = "custom"; Command = "arbitrary"; Script = script
                       Context = Terrabuild.Expression.Value.Map (Map ["preserve", Terrabuild.Expression.Value.Bool true]) }] }
        let project: Configuration.Project = {
            Id = "app"; Name = None; Directory = "."; Hash = "project"; Dependencies = Set.empty
            Files = Set.empty; Targets = Map.empty; Labels = Set.empty; Types = Set.empty }
        let _, _, firstOps, first = GraphPipeline.Resolve.resolveTargetOperations (baseOptions workspace) project target "hash" None
        let other = { target with Steps = target.Steps |> List.map (fun step -> { step with Context = Terrabuild.Expression.Value.Map (Map ["preserve", Terrabuild.Expression.Value.Bool false]) }) }
        let _, _, secondOps, second = GraphPipeline.Resolve.resolveTargetOperations (baseOptions workspace) project other "hash" None
        first.Transformations.Head.Preservation |> should equal Terrabuild.ScriptingContracts.ProvenanceEffect.Preserved
        second.Transformations.Head.Preservation |> should equal Terrabuild.ScriptingContracts.ProvenanceEffect.Broken
        first.Transformations.Head.Entrypoint |> should equal "dispatch"
        first.Transformations.Head.Origin |> should equal "custom"
        (firstOps |> List.map GraphDef.operationCacheInput) |> should equal (secondOps |> List.map GraphDef.operationCacheInput))

[<TestCase(true, 0, 1)>]
[<TestCase(true, 1, 2)>]
[<TestCase(true, 3, 4)>]
[<TestCase(false, 3, 1)>]
let ``execution retries only eligible targets and retains every attempt`` retryable maxRetries expectedAttempts =
    withTempWorkspace (fun workspace ->
        File.WriteAllText(Path.Combine(workspace, "fail.sh"), "echo attempted\nexit 7\n")
        let node =
            { buildNode "always-fails" workspace "build" GraphDef.RunAction.Exec [ buildOperation "/bin/sh" "fail.sh" None ] with
                Retryable = Some retryable }
        let options = { baseOptions workspace with MaxRetries = maxRetries }
        use entry = new FakeEntry(workspace, node.Id, ResizeArray(), ResizeArray(), ignore)
        let successful, exitCode, attempts = Runner.execCommandsWithRetries node entry options workspace workspace workspace
        successful |> should equal false
        exitCode |> should equal 7
        attempts.Length |> should equal expectedAttempts
        let logs = attempts |> List.collect id |> List.map _.Log
        logs |> Set.ofList |> Set.count |> should equal expectedAttempts
        for log in logs do File.ReadAllText(log) |> should contain "attempted")

[<TestCase(0)>]
[<TestCase(2)>]
let ``successful and tolerated commands do not consume retries`` code =
    withTempWorkspace (fun workspace ->
        File.WriteAllText(Path.Combine(workspace, "exit.sh"), $"exit {code}\n")
        let operation = { buildOperation "/bin/sh" "exit.sh" None with ErrorLevel = 2 }
        let node = buildNode "tolerated" workspace "build" GraphDef.RunAction.Exec [ operation ]
        use entry = new FakeEntry(workspace, node.Id, ResizeArray(), ResizeArray(), ignore)
        let successful, exitCode, attempts = Runner.execCommandsWithRetries node entry (baseOptions workspace) workspace workspace workspace
        successful |> should equal true
        exitCode |> should equal code
        attempts.Length |> should equal 1)

[<TestCase("serve", "serve", true)>]
[<TestCase("serve", "build", false)>]
[<TestCase("build", "serve", false)>]
let ``only served targets run attached to the console`` requestedTarget nodeTarget expected =
    let options = { baseOptions "." with Targets = Set [ requestedTarget ] }
    let node = buildNode "node" "." nodeTarget GraphDef.RunAction.Exec []
    Runner.isConsoleExecution options node |> should equal expected

[<TestCase(0, 0, true)>]
[<TestCase(1, 0, false)>]
[<TestCase(2, 2, true)>]
[<TestCase(3, 2, false)>]
[<TestCase(-1, 0, false)>]
[<TestCase(-1073741819, 0, false)>]
[<TestCase(-1073741819, 7, false)>]
let ``negative exit codes are failures regardless of tolerated error level`` exitCode errorLevel expected =
    Runner.isSuccessfulExitCode errorLevel exitCode |> should equal expected

[<Test>]
let ``execution retries process startup failures`` () =
    withTempWorkspace (fun workspace ->
        let node =
            { buildNode "missing-command" workspace "build" GraphDef.RunAction.Exec [ buildOperation (Path.Combine(workspace, "missing")) "" None ] with
                Retryable = Some true }
        use entry = new FakeEntry(workspace, node.Id, ResizeArray(), ResizeArray(), ignore)
        let successful, exitCode, attempts = Runner.execCommandsWithRetries node entry (baseOptions workspace) workspace workspace workspace
        successful |> should equal false
        exitCode |> should equal 5
        attempts.Length |> should equal 2)

[<TestCase(false)>]
[<TestCase(true)>]
let ``transient node and batch failures retry all commands before releasing dependents`` batched =
    DiagnosticsTelemetry.reset true
    try
      withTempWorkspace (fun workspace ->
        File.WriteAllText(Path.Combine(workspace, "downstream.sh"), "echo done > downstream\n")
        File.WriteAllText(Path.Combine(workspace, "start.sh"), "echo start >> starts\n")
        File.WriteAllText(Path.Combine(workspace, "flaky.sh"), "if [ ! -f attempted ]; then touch attempted; exit 7; fi\necho recovered\n")
        let operations = [ buildOperation "/bin/sh" "start.sh" None; buildOperation "/bin/sh" "flaky.sh" None ]
        let execution =
            { buildNode "execution" workspace "build" GraphDef.RunAction.Exec operations with Retryable = Some true }
        let memberNode = buildNode "member" workspace "build" GraphDef.RunAction.Exec []
        let dependency = if batched then memberNode else execution
        let dependent =
            { buildNode "dependent" workspace "build" GraphDef.RunAction.Exec [ buildOperation "/bin/sh" "downstream.sh" None ] with
                Dependencies = Set [ dependency.Id ] }
        let graph = {
            GraphDef.Graph.Nodes = [ execution; dependent; if batched then memberNode ] |> List.map (fun node -> node.Id, node) |> Map.ofList
            GraphDef.Graph.RootNodes = Set [ dependent.Id ]
            GraphDef.Graph.Batches = if batched then Map [ execution.Id, Set [ memberNode.Id ] ] else Map.empty
            GraphDef.Graph.Phases = Map.empty }
        let cache = FakeCache(workspace) :> Cache.ICache
        let options = baseOptions workspace
        let api = FakeApiClient()
        let summary = Runner.run options cache (Some (api :> Contracts.IApiClient)) graph graph
        let apiExecution = api.ExecutionReports |> List.exactlyOne |> Option.get
        apiExecution.Attempts
        |> List.filter (fun attempt -> attempt.TaskId = dependency.Id || (batched && attempt.TaskId = "execution"))
        |> List.map _.NodeIds
        |> should equal [ [ dependency.Id ]; [ dependency.Id ] ]
        summary.IsSuccess |> should equal true
        let report = Diagnostics.build {
            Diagnostics.Context.Options = options
            Configuration = None; FullGraph = Some graph; SelectedGraph = Some graph
            ResolvedGraph = Some graph; FinalGraph = Some graph
            Cache = Some cache; Summary = Some summary
            Status = "success"; Completeness = "complete"; Error = None }
        // Assert the persisted JSON shape used by later analysis, including recovered failures.
        use json = System.Text.Json.JsonDocument.Parse(Json.Serialize report)
        json.RootElement.GetProperty("run").GetProperty("maxRetries").GetInt32() |> should equal 1
        let executionReport =
            json.RootElement.GetProperty("executions").EnumerateArray()
            |> Seq.find (fun executionReport -> executionReport.GetProperty("id").GetString() = execution.Id)
        let attempts = executionReport.GetProperty("attempts").EnumerateArray() |> Seq.toList
        attempts |> List.map (fun attempt -> attempt.GetProperty("attempt").GetInt32()) |> should equal [ 1; 2 ]
        attempts |> List.map (fun attempt -> attempt.GetProperty("exitCode").GetInt32()) |> should equal [ 7; 0 ]
        attempts |> List.map (fun attempt -> attempt.GetProperty("isSuccessful").GetBoolean()) |> should equal [ false; true ]
        for attempt in attempts do
            attempt.GetProperty("taskId").GetString() |> nonNull |> should equal execution.Id
            attempt.GetProperty("startedOffsetMs").GetDouble() |> should be (greaterThanOrEqualTo 0.0)
            attempt.GetProperty("durationMs").GetDouble() |> should be (greaterThanOrEqualTo 0.0)
        executionReport.GetProperty("operations").EnumerateArray()
        |> Seq.map (fun operation -> operation.GetProperty("attempt").GetInt32()) |> List.ofSeq
        |> should equal [ 1; 1; 2; 2 ]
        executionReport.GetProperty("events").EnumerateArray()
        |> Seq.filter (fun event -> event.GetProperty("event").GetString() = "execution-retry") |> Seq.length |> should equal 1
        summary.Nodes[dependency.Id].Status.IsSuccess |> should equal true
        File.ReadAllLines(Path.Combine(workspace, "starts")).Length |> should equal 2
        File.Exists(Path.Combine(workspace, "downstream")) |> should equal true)
    finally
        DiagnosticsTelemetry.reset false

[<Test>]
let ``Insights receives retry timing even when diagnostics are disabled`` () =
    DiagnosticsTelemetry.reset false
    withTempWorkspace (fun workspace ->
        File.WriteAllText(Path.Combine(workspace, "flaky.sh"), "if [ ! -f attempted ]; then touch attempted; exit 7; fi\nexit 0\n")
        let node =
            { buildNode "flaky" workspace "build" GraphDef.RunAction.Exec [ buildOperation "/bin/sh" "flaky.sh" None ] with
                Retryable = Some true }
        let graph: GraphDef.Graph = {
            Nodes = Map [ node.Id, node ]
            RootNodes = Set [ node.Id ]; Batches = Map.empty; Phases = Map.empty }
        let api = FakeApiClient()
        let summary = Runner.run (baseOptions workspace) (FakeCache(workspace) :> Cache.ICache) (Some (api :> Contracts.IApiClient)) graph graph
        summary.IsSuccess |> should equal true
        api.Completions |> should equal [ true ]
        api.GraphUploads |> List.exactlyOne |> snd |> List.exactlyOne |> fun node -> node.Retryable |> shouldEqual (Some true)
        let report = api.ExecutionReports |> List.exactlyOne |> Option.get
        report.MaxRetries |> should equal 1
        report.Attempts |> List.map _.Attempt |> should equal [ 1; 2 ]
        report.Attempts |> List.map _.ExitCode |> should equal [ 7; 0 ]
        report.Attempts |> List.map _.IsSuccessful |> should equal [ false; true ]
        for attempt in report.Attempts do
            attempt.TaskId |> should equal node.Id
            Assert.That(attempt.DurationMs, Is.GreaterThanOrEqualTo(0.0))
            Assert.That(attempt.EndedAt, Is.GreaterThanOrEqualTo(attempt.StartedAt))
        DiagnosticsTelemetry.snapshot().ExecutionAttempts |> should be Empty)

[<TestCase(false)>]
[<TestCase(true)>]
let ``downstream work overlaps publication but Insights receives parents first`` batched =
    withTempWorkspace (fun workspace ->
        let parent = buildNode "parent" workspace "compile" GraphDef.RunAction.Exec [buildOperation "/usr/bin/true" "" None]
        let child =
            { buildNode "child" workspace "test" GraphDef.RunAction.Exec [buildOperation "/usr/bin/true" "" None] with
                Dependencies = Set.singleton parent.Id }
        let batch = { parent with Id = "batch"; ProjectHash = "batch-project"; TargetHash = "batch-hash" }
        let graph =
            { GraphDef.Graph.Nodes = [parent; child; if batched then batch] |> Seq.map (fun n -> n.Id,n) |> Map.ofSeq
              GraphDef.Graph.RootNodes = Set.singleton child.Id
              GraphDef.Graph.Batches = if batched then Map [batch.Id, Set.singleton parent.Id] else Map.empty
              GraphDef.Graph.Phases = Map.empty }
        use childStaged = new System.Threading.ManualResetEventSlim()
        let onComplete id =
            if id = GraphDef.buildCacheKey parent then
                if not (childStaged.Wait(5000)) then failwith "child blocked by publication"
            else childStaged.Set()
        let cache = FakeCache(workspace, onComplete = onComplete)
        let api = FakeApiClient()
        let options = { baseOptions workspace with MaxConcurrency = 1; LogTypes = [Contracts.GitHubActions] }
        let result, output = captureProgress (fun () -> Runner.run options cache (Some api) graph graph)
        let parentDone = output.IndexOf($"{Ansi.Emojis.checkmark} {Ansi.Styles.reset} compile {workspace}")
        let childScheduled = output.IndexOf($"test {workspace}")
        Assert.That(parentDone, Is.GreaterThanOrEqualTo(0), output)
        Assert.That(childScheduled, Is.GreaterThan(parentDone), output)
        output |> should haveSubstring $"{Ansi.Emojis.checkmark} {Ansi.Styles.reset} Background publication (2/2)"
        output |> should not' (haveSubstring $"↑ {Ansi.Styles.reset} compile")
        result.IsSuccess |> should equal true
        api.AddCalls |> List.map (fun (_,_,_,hash,_,_,_,_,_) -> hash)
        |> should equal [parent.ProjectHash; child.ProjectHash]
        api.Completions |> should equal [true])

[<Test>]
let ``only required managed outputs prefetch and a failed prefetch retries at restore`` () =
    withTempWorkspace (fun workspace ->
        let hit =
            { buildNode "hit" workspace "build" GraphDef.RunAction.Restore [] with
                Artifacts = GraphDef.ArtifactMode.Managed
                Outputs = Set.singleton "dist/**" }
        let unused = { hit with Id = "unused"; Target = "unused"; Required = false }
        let external = { hit with Id = "image"; Target = "image"; Artifacts = GraphDef.ArtifactMode.External }
        let consumer =
            { buildNode "consumer" workspace "deploy" GraphDef.RunAction.Exec [buildOperation "/usr/bin/true" "" None] with
                Dependencies = Set [hit.Id; unused.Id; external.Id] }
        let graph =
            { GraphDef.Graph.Nodes = [hit; unused; external; consumer] |> Seq.map (fun n -> n.Id,n) |> Map.ofSeq
              GraphDef.Graph.RootNodes = Set.singleton consumer.Id
              GraphDef.Graph.Batches = Map.empty
              GraphDef.Graph.Phases = Map.empty }
        let fetched = System.Collections.Concurrent.ConcurrentQueue<string>()
        let cache = FakeCache(workspace, onPrefetch = fun key -> fetched.Enqueue(key); failwith "temporary failure")
        for node in [hit; unused; external] do
            cache.SetSummary(GraphDef.buildCacheKey node, successfulCachedSummary node)
        let result = Runner.run { baseOptions workspace with LocalOnly = false } cache None graph graph
        result.IsSuccess |> should equal true
        fetched |> Seq.toList |> should equal [GraphDef.buildCacheKey hit]
        result.Nodes[hit.Id].Request |> should equal Runner.TaskRequest.Restore)
