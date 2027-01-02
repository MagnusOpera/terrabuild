module Terrabuild.Tests.Core.ConfigurationGraph

open System
open System.IO
open Collections
open FsUnit
open FsUnitTyped
open NUnit.Framework
open Contracts
open GraphDef
open Errors

let private baseOptions workspace targets =
    { ConfigOptions.Options.Workspace = workspace
      ConfigOptions.Options.HomeDir = workspace
      ConfigOptions.Options.TmpDir = workspace
      ConfigOptions.Options.SharedDir = workspace
      ConfigOptions.Options.DryRun = true
      ConfigOptions.Options.Debug = false
      ConfigOptions.Options.MaxConcurrency = 4
      ConfigOptions.Options.Force = true
      ConfigOptions.Options.Retry = false
      ConfigOptions.Options.MaxRetries = 1
      ConfigOptions.Options.LocalOnly = true
      ConfigOptions.Options.StartedAt = DateTime.UtcNow
      ConfigOptions.Options.Targets = targets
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
        { Sha = "deadbeef"
          Author = "test"
          Email = "test@example.com"
          Message = "test"
          Timestamp = DateTime.UtcNow }
      ConfigOptions.Options.CommitLog = []
      ConfigOptions.Options.Run = None }

let private writeFile (root: string) (path: string) (content: string) =
    let full = Path.Combine(root, path)
    match Path.GetDirectoryName(full) with
    | null -> ()
    | directory when String.IsNullOrWhiteSpace(directory) -> ()
    | directory -> Directory.CreateDirectory(directory) |> ignore
    File.WriteAllText(full, content)

let private withEnvironmentVariable name value action =
    let previous = Environment.GetEnvironmentVariable(name)
    Environment.SetEnvironmentVariable(name, value)
    try action ()
    finally Environment.SetEnvironmentVariable(name, previous)

[<Test>]
let ``forwarded environment values affect operation cache identity without being retained`` () =
    let operation =
        { ContaineredShellOperation.Image = Some "example/image"
          ContaineredShellOperation.Platform = None
          ContaineredShellOperation.CachePlatform = GraphDef.OperationPlatform.Portable
          ContaineredShellOperation.Cpus = None
          ContaineredShellOperation.Variables = Set [ "TB_SECRET_CACHE_INPUT" ]
          ContaineredShellOperation.Envs = Map.empty
          ContaineredShellOperation.MetaCommand = "test"
          ContaineredShellOperation.Command = "test"
          ContaineredShellOperation.Arguments = ""
          ContaineredShellOperation.ErrorLevel = 0 }

    let firstHash, firstInput =
        withEnvironmentVariable "TB_SECRET_CACHE_INPUT" "first-secret-value" (fun () ->
            operationCacheHash operation, operationCacheInput operation)
    let secondHash, secondInput =
        withEnvironmentVariable "TB_SECRET_CACHE_INPUT" "second-secret-value" (fun () ->
            operationCacheHash operation, operationCacheInput operation)

    firstHash |> should not' (equal secondHash)
    firstInput |> should not' (contain "first-secret-value")
    secondInput |> should not' (contain "second-secret-value")

[<Test>]
let ``cache inputs distinguish execution platforms only for sensitive commands or commands with unknown sensitivity`` () =
    let operation: ContaineredShellOperation =
        { ContaineredShellOperation.Image = Some "example/image"
          Platform = Some "linux/amd64"
          CachePlatform = OperationPlatform.Portable
          Cpus = None
          Variables = Set.empty
          Envs = Map.empty
          MetaCommand = "@example build"
          Command = "build"
          Arguments = ""
          ErrorLevel = 0 }

    let resolve host engine platform sensitivity =
        let cachePlatform = resolveOperationPlatform (Some host) engine operation.Image platform sensitivity
        { operation with Platform = platform; CachePlatform = cachePlatform }

    let host = ConfigOptions.Engine.Host
    let docker = ConfigOptions.Engine.Docker
    let pinned = operation.Platform
    let sensitive = Some Terrabuild.ScriptingContracts.PlatformSensitivity.Sensitive
    let portable = Some Terrabuild.ScriptingContracts.PlatformSensitivity.Portable
    let linux = resolve "linux/amd64" host pinned sensitive
    let mac = resolve "darwin/amd64" host pinned sensitive
    let arm = resolve "linux/arm64" host pinned sensitive
    let linuxContainer = resolve "linux/amd64" docker pinned sensitive
    let macContainer = resolve "darwin/arm64" docker pinned sensitive

    operationCacheHash linux |> should not' (equal (operationCacheHash mac))
    operationCacheHash linux |> should not' (equal (operationCacheHash arm))
    operationCacheHash linux |> should not' (equal (operationCacheHash linuxContainer))
    operationCacheHash linuxContainer |> shouldEqual (operationCacheHash macContainer)
    operationCacheHash (resolve "linux/amd64" host pinned None) |> shouldEqual (operationCacheHash linux)
    operationCacheHash (resolve "darwin/arm64" host pinned portable) |> shouldEqual (operationCacheHash operation)
    operationCacheInput operation |> shouldEqual (Json.Serialize operation)
    operationCacheInput operation |> should not' (contain "cachePlatform")
    operationHasKnownPlatform (resolve "darwin/arm64" docker None sensitive) |> shouldEqual false
    operationHasKnownPlatform (resolve "darwin/arm64" docker None portable) |> shouldEqual true

let private writeDotnetProject root dir name references =
    let refs =
        references
        |> List.map (fun includePath -> $"    <ProjectReference Include=\"{includePath}\" />")
        |> String.concat "\n"

    let itemGroup =
        if String.IsNullOrWhiteSpace(refs) then ""
        else $"\n  <ItemGroup>\n{refs}\n  </ItemGroup>"

    writeFile root $"{dir}/{name}.csproj" $"""<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <TargetFramework>net8.0</TargetFramework>
    <Nullable>enable</Nullable>
  </PropertyGroup>{itemGroup}
</Project>
"""

let private withTempWorkspace action =
    let root = Path.Combine(Path.GetTempPath(), $"terrabuild-tests-{Guid.NewGuid():N}")
    Directory.CreateDirectory(root) |> ignore
    let gitInit = System.Diagnostics.ProcessStartInfo("git", "init -q")
    gitInit.WorkingDirectory <- root
    gitInit.RedirectStandardError <- true
    gitInit.RedirectStandardOutput <- true
    match System.Diagnostics.Process.Start(gitInit) with
    | null -> raiseBugError "Failed to start git init process"
    | git ->
        use git = git
        git.WaitForExit()
    try
        action root
    finally
        if Directory.Exists(root) then
            Directory.Delete(root, true)

type private NoopEntry() =
    interface Cache.IEntry with
        member _.Dispose() = ()
        member _.NextLogFile() = raiseBugError "Not expected in this test"
        member _.StoreOutputs _ _ = raiseBugError "Not expected in this test"
        member _.StoreLogs _ = raiseBugError "Not expected in this test"
        member _.Complete(_summary) = []

type private NoopCache() =
    interface Cache.ICache with
        member _.TryGetSummaryOnly _useRemote _id = None
        member _.CanRestore _useRemote _id _summary = false
        member _.TryGetSummary _useRemote _id = None
        member _.Restore _useRemote _id _outputs _projectDirectory = None
        member _.GetEntry _useRemote _id = new NoopEntry() :> Cache.IEntry

let private buildTargetSummary isSuccessful =
    { Cache.TargetSummary.Provenance = None
      Cache.TargetSummary.Project = "."
      Cache.TargetSummary.Target = "build"
      Cache.TargetSummary.Operations = []
      Cache.TargetSummary.Outputs = Cache.OutputState.Empty
      Cache.TargetSummary.IsSuccessful = isSuccessful
      Cache.TargetSummary.StartedAt = DateTime.UtcNow.AddMinutes(-1.0)
      Cache.TargetSummary.EndedAt = DateTime.UtcNow
      Cache.TargetSummary.Duration = TimeSpan.FromSeconds(1.0)
      Cache.TargetSummary.Cache = ArtifactMode.Workspace }

type private SummaryCache(summaries: Map<string, Cache.TargetSummary>, ?canRestore: bool) =

    let canRestore = defaultArg canRestore true

    interface Cache.ICache with
        member _.TryGetSummaryOnly _useRemote id =
            summaries
            |> Map.tryFind id
            |> Option.map (fun summary -> Cache.Origin.Local, summary)

        member _.CanRestore _useRemote _id _summary = canRestore

        member _.TryGetSummary _useRemote id =
            summaries |> Map.tryFind id

        member _.Restore _useRemote id _outputs _projectDirectory =
            summaries |> Map.tryFind id

        member _.GetEntry _useRemote _id = new NoopEntry() :> Cache.IEntry

let private successCache summaryIds =
    summaryIds
    |> Seq.map (fun id -> id, buildTargetSummary true)
    |> Map.ofSeq
    |> fun summaries -> SummaryCache(summaries) :> Cache.ICache

let private failedCache summaryIds =
    summaryIds
    |> Seq.map (fun id -> id, buildTargetSummary false)
    |> Map.ofSeq
    |> fun summaries -> SummaryCache(summaries) :> Cache.ICache

type private PipelineStages =
    { Options: ConfigOptions.Options
      Config: Configuration.Workspace
      FullGraph: Graph
      SourceGraph: Graph
      ResolvedGraph: Graph
      ActionGraph: Graph
      CascadedGraph: Graph
      FinalGraph: Graph }

let private runPipelineWithCacheAndPlatform platform (cache: Cache.ICache) options =
    DiagnosticsTelemetry.reset true
    let options, config = Configuration.read options
    let fullGraph = GraphPipeline.Node.build options config |> GraphPipeline.Phase.build
    let sourceGraph = GraphPipeline.Selection.build options config fullGraph
    GraphPipeline.Selection.withHashInputs fullGraph sourceGraph |> GraphPipeline.EnvironmentSensitivity.validate |> ignore
    let resolvedGraph = GraphPipeline.Resolve.buildWithPlatform (fun () -> platform) options config fullGraph sourceGraph
    let actionGraph = GraphPipeline.Action.build options cache resolvedGraph
    let cascadedGraph = GraphPipeline.Cascade.build actionGraph
    let finalGraph = GraphPipeline.Batch.build options config cascadedGraph
    { Options = options
      Config = config
      FullGraph = fullGraph
      SourceGraph = sourceGraph
      ResolvedGraph = resolvedGraph
      ActionGraph = actionGraph
      CascadedGraph = cascadedGraph
      FinalGraph = finalGraph }

let private runPipelineWithCache cache options =
    runPipelineWithCacheAndPlatform None cache options

let private recordedImpactGraph (pipeline: PipelineStages) : Contracts.CommitGraph =
    // Mirror Runner's full-graph upload: selected nodes are resolved, other nodes are not.
    let nodes =
        pipeline.FullGraph.Nodes
        |> Map.map (fun id node -> pipeline.ResolvedGraph.Nodes |> Map.tryFind id |> Option.defaultValue node)
        |> Map.values
        |> Seq.map (fun node ->
            { Contracts.BuildGraphNode.Id = node.Id
              ProjectId = node.ProjectId
              ProjectName = node.ProjectName
              ProjectDir = node.ProjectDir
              Target = node.Target
              Phase = node.Phase
              ProjectHash = node.ProjectHash
              TargetHash = node.TargetHash
              Dependencies = Set.toList node.Dependencies
              PhaseDependencies = Set.toList node.PhaseDependencies
              Transformations = []
              TargetHashResolved = Some node.Provenance.IsSome
              Retryable = None
              Artifacts = string node.Artifacts
              Build = string node.Build
              Batch = string node.Batch
              Action = string node.Action
              Required = node.Required
              IsBatchNode = false })
        |> Seq.toList
    { Repository = "acme/repo"; Commit = "ancestor"; GraphHash = "graph"; Nodes = nodes }

[<Test>]
let ``unknown container platform prevents reuse by the target and consumers`` () =
    withTempWorkspace (fun workspace ->
        writeFile workspace "WORKSPACE" """
workspace {}
target build { artifacts = ~managed }
target package { artifacts = ~managed depends_on = [ target.build ] }
extension @shell { image = "example/image" }
"""
        writeFile workspace "app/PROJECT" """
project app { @shell {} @null {} }
target build { @shell echo { args = "native output" } }
target package { @null fake {} }
"""
        let options =
            { baseOptions workspace (Set.singleton "package") with
                Force = false
                LocalOnly = false
                Engine = ConfigOptions.Engine.Docker }
        let baseline = runPipelineWithCache (NoopCache() :> Cache.ICache) options
        let nodes = baseline.ResolvedGraph.Nodes |> Map.values |> Seq.toList
        nodes |> List.map _.Target |> Set.ofList |> shouldEqual (Set [ "build"; "package" ])
        let cached = nodes |> List.map buildCacheKey |> successCache
        let current = runPipelineWithCache cached options
        for node in current.ActionGraph.Nodes.Values do
            node.CanReuseCache |> shouldEqual false
            isRemoteCacheable options node |> shouldEqual false
            node.Action |> shouldEqual RunAction.Exec

        let host = runPipelineWithCache (NoopCache() :> Cache.ICache) { options with Engine = ConfigOptions.Engine.Host }
        for node in host.ResolvedGraph.Nodes.Values do
            node.CanReuseCache |> shouldEqual true
            node.TargetHash |> should not' (equal baseline.ResolvedGraph.Nodes[node.Id].TargetHash))

[<Test>]
let ``inferred container platforms reuse a successful build on retry and isolate architectures`` () =
    withTempWorkspace (fun workspace ->
        writeFile workspace "WORKSPACE" """
workspace {}
target build { artifacts = ~managed }
target package { artifacts = ~managed depends_on = [ target.build ] }
extension @shell { image = "example/image" }
"""
        writeFile workspace "app/PROJECT" """
project app { @shell {} @null {} }
target build { @shell echo { args = "native output" } }
target package { @null fake {} }
"""
        let options =
            { baseOptions workspace (Set.singleton "package") with
                Force = false
                LocalOnly = false
                Engine = ConfigOptions.Engine.Docker }
        let baseline = runPipelineWithCacheAndPlatform (Some "linux/amd64") (NoopCache() :> Cache.ICache) options
        let cached = baseline.ResolvedGraph.Nodes.Values |> Seq.map buildCacheKey |> Seq.toList |> successCache
        let rerun = runPipelineWithCacheAndPlatform (Some "linux/amd64") cached { options with Retry = true }
        for node in rerun.ActionGraph.Nodes.Values do
            node.CanReuseCache |> shouldEqual true
            node.Action |> shouldEqual RunAction.Restore
        let containerOperation = baseline.ResolvedGraph.Nodes.Values |> Seq.collect _.Operations |> Seq.find (fun operation -> operation.Image.IsSome)
        containerOperation.Platform |> shouldEqual (Some "linux/amd64")
        let arm = runPipelineWithCacheAndPlatform (Some "linux/arm64") cached options
        for node in arm.ActionGraph.Nodes.Values do
            node.TargetHash |> should not' (equal baseline.ResolvedGraph.Nodes[node.Id].TargetHash)
            node.Action |> shouldEqual RunAction.Exec)

[<TestCase("unchanged")>]
[<TestCase("command")>]
[<TestCase("child")>]
[<TestCase("added")>]
[<TestCase("removed")>]
[<TestCase("removed-target")>]
let ``impact compares resolved Merkle graphs at ancestor and HEAD`` change =
    withTempWorkspace (fun workspace ->
        writeFile workspace "WORKSPACE" """
workspace {}
target build { depends_on = [ target.^build ] }
target test {}
"""
        writeFile workspace "toolchain/PROJECT" """
project toolchain { @shell {} }
target build { @shell echo { args = "toolchain" } }
"""
        writeFile workspace "app/PROJECT" """
project app { depends_on = [ project.toolchain ] @shell {} }
target build { @shell echo { args = "app" } }
target test { @shell echo { args = "test" } }
"""
        writeFile workspace "side/PROJECT" """
project side { @shell {} }
target build { @shell echo { args = "side" } }
"""
        let options = baseOptions workspace (Set [ "build" ])
        let baseline = runPipelineWithCache (NoopCache() :> Cache.ICache) options
        let stored = recordedImpactGraph baseline
        match change with
        | "command" ->
            writeFile workspace "app/PROJECT" """
project app { depends_on = [ project.toolchain ] @shell {} }
target build { @shell echo { args = "new command" } }
target test { @shell echo { args = "test" } }
"""
        | "child" ->
            writeFile workspace "toolchain/PROJECT" """
project toolchain { @shell {} }
target build { @shell echo { args = "new toolchain command" } }
"""
        | "added" ->
            writeFile workspace "extra/PROJECT" """
project extra { @shell {} }
target build { @shell echo { args = "extra" } }
"""
        | "removed" -> Directory.Delete(Path.Combine(workspace, "side"), true)
        | "removed-target" ->
            writeFile workspace "side/PROJECT" """
project side { @shell {} }
target test { @shell echo { args = "side" } }
"""
        | _ -> ()
        let current = runPipelineWithCache (NoopCache() :> Cache.ICache) options
        let baselineScope = global.Program.selectImpactBaseGraph current.Options current.Config stored
        let result = global.Program.buildImpactResult "ancestor" current.Options.HeadCommit options.Targets current.ResolvedGraph baselineScope
        let expected =
            match change with
            | "unchanged" -> []
            | "command" -> [ "app:build" ]
            | "child" -> [ "app:build"; "toolchain:build" ]
            | "added" -> [ "extra:build" ]
            | _ -> [ "side:build" ]
        result.Impacts |> should equal (expected |> List.map (fun key -> key, "changed") |> Map.ofList)
        if change = "child" then
            let appId = current.ResolvedGraph.Nodes |> Map.values |> Seq.find (fun node -> node.ProjectName = Some "app") |> _.Id
            current.ResolvedGraph.Nodes[appId].TargetHash |> should not' (equal baseline.ResolvedGraph.Nodes[appId].TargetHash)
        // A narrower project selection must not turn unrelated stored projects into removals.
        let filtered = runPipelineWithCache (NoopCache() :> Cache.ICache) { options with Projects = Some (Set [ "app" ]) }
        let filteredBase = global.Program.selectImpactBaseGraph filtered.Options filtered.Config stored
        let filteredImpact = global.Program.buildImpactResult "ancestor" filtered.Options.HeadCommit options.Targets filtered.ResolvedGraph filteredBase
        let filteredExpected = expected |> List.filter (fun key -> key = "app:build" || key = "toolchain:build")
        filteredImpact.Impacts |> should equal (filteredExpected |> List.map (fun key -> key, "changed") |> Map.ofList))

[<Test>]
let ``impact reports a requested target removed from the workspace and rejects unknown targets`` () =
    withTempWorkspace (fun workspace ->
        writeFile workspace "WORKSPACE" "workspace {}\ntarget build {}\ntarget test {}"
        writeFile workspace "app/PROJECT" """
project app { @shell {} }
target build { @shell echo { args = "build" } }
"""
        let options = baseOptions workspace (Set [ "build" ])
        let stored = runPipelineWithCache (NoopCache() :> Cache.ICache) options |> recordedImpactGraph
        writeFile workspace "WORKSPACE" "workspace {}\ntarget test {}"
        writeFile workspace "app/PROJECT" """
project app { @shell {} }
target test { @shell echo { args = "test" } }
"""
        let options, config = Configuration.read options
        let current =
            global.Program.buildImpactNodes options config
            |> GraphPipeline.Phase.build
            |> fun full -> GraphPipeline.Selection.build options config full |> GraphPipeline.Resolve.build options config full
        let baseline = global.Program.selectImpactBaseGraph options config stored
        let result = global.Program.buildImpactResult "ancestor" options.HeadCommit options.Targets current baseline
        result.Impacts |> should equal (Map [ "app:build", "changed" ])
        let error = Assert.Throws<TerrabuildException>(fun () ->
            global.Program.selectImpactBaseGraph { options with Targets = Set [ "typo" ] } config stored |> ignore) |> nonNull
        error.Message |> should contain "not defined at HEAD or in the impact baseline")

let private actionDecision nodeId =
    DiagnosticsTelemetry.snapshot().Actions
    |> List.find (fun decision -> decision.NodeId = nodeId)

let private runPipeline options =
    runPipelineWithCache (NoopCache() :> Cache.ICache) options

let private assertKnownErrorContainsAll (expectedMessages: string list) action =
    try
        action()
        Assert.Fail("Expected TerrabuildException")
    with
    | :? TerrabuildException as ex ->
        let dumped = ex |> dumpKnownException |> String.concat "\n"
        expectedMessages
        |> List.iter (fun expected -> Assert.That(dumped, Does.Contain(expected)))

let private assertKnownErrorContains (expected: string) action =
    assertKnownErrorContainsAll [ expected ] action

[<Test>]
let ``retry eligibility follows resolved exports and target override precedence`` () =
    withTempWorkspace (fun workspace ->
        writeFile workspace "WORKSPACE" """
workspace {}
target safe {}
target fallback {}
target unannotated {}
target mixed {}
target inherited { retryable = true }
target disabled { retryable = true }
target enabled { retryable = false }
"""
        writeFile workspace "PROJECT" """
project app { @shell {} }
target safe { @null fake {} }
target fallback { @null unknown {} }
target unannotated { @shell echo {} }
target mixed {
  @null fake {}
  @shell echo {}
}
target inherited { @shell echo {} }
target disabled {
  retryable = false
  @null fake {}
}
target enabled {
  retryable = true
  @shell echo {}
}
"""
        let expected = Map [ "safe", true; "fallback", true; "unannotated", false; "mixed", false
                             "inherited", true; "disabled", false; "enabled", true ]
        let stages = runPipeline (baseOptions workspace (expected |> Map.keys |> Set.ofSeq))
        stages.ResolvedGraph.Nodes
        |> Map.values
        |> Seq.map (fun node -> node.Target, node.Retryable)
        |> Map.ofSeq
        |> shouldEqual (expected |> Map.map (fun _ -> Some)))

[<Test>]
let ``Build group is available as a predefined variable`` () =
    withTempWorkspace (fun workspace ->
        writeFile workspace "WORKSPACE" """
workspace {}

target build {
  environment_sensitive = true
}
"""
        writeFile workspace "PROJECT" """
project app { @shell {} }
target build {
  @shell echo { args = terrabuild.group }
}
"""

        let options =
            { baseOptions workspace (Set [ "build" ]) with
                ConfigOptions.Options.GroupId = Some "deployment-123" }

        let stages = runPipeline options
        stages.ResolvedGraph.Nodes
        |> Map.values
        |> Seq.exactlyOne
        |> fun node -> node.Operations.Head.Arguments
        |> should equal "deployment-123")

[<Test>]
let ``Diagnostic report keeps safe resolved operation inputs`` () =
    withTempWorkspace (fun workspace ->
        writeFile workspace "WORKSPACE" """
workspace {}

variable deployment_token {
  default = "sensitive-value"
}

locals {
  deployment_environment = terrabuild.environment ?? "dev"
}

extension @shell {
  variables = [ "CI" ]
  env {
    DEPLOYMENT_ENVIRONMENT = local.deployment_environment
    DEPLOYMENT_TOKEN = var.deployment_token
  }
}

target build {
  environment_sensitive = true
  lock = "deployment"
}
"""
        writeFile workspace "PROJECT" """
project app { @shell {} }
target build {
  @shell echo { args = "build" }
}
"""

        let options =
            { baseOptions workspace (Set [ "build" ]) with
                ConfigOptions.Options.Environment = Some "staging"
                ConfigOptions.Options.Force = false }

        let stages = runPipeline options
        let report =
            Diagnostics.build {
                Diagnostics.Context.Options = stages.Options
                Configuration = Some stages.Config
                FullGraph = Some stages.FullGraph
                SelectedGraph = Some stages.SourceGraph
                ResolvedGraph = Some stages.ResolvedGraph
                FinalGraph = Some stages.FinalGraph
                Cache = None
                Summary = None
                Status = "success"
                Completeness = "complete"
                Error = None
            }
        let node = report.Nodes |> List.exactlyOne
        let operation = node.ResolvedOperations |> List.exactlyOne

        node.EvaluationInputs |> List.map _.Name
        |> should equal [ "terrabuild.environment"; "var.deployment_token" ]
        node.EnvironmentSensitiveInputs |> List.map _.Name
        |> should equal [ "terrabuild.environment" ]
        node.EnvironmentSensitive |> shouldEqual (Some true)
        node.EnvironmentSensitivityStatus |> should equal "opted-in"
        node.Locks |> should equal [ "deployment" ]
        operation.ForwardedVariableNames |> should equal [ "CI" ]
        operation.ForwardedVariablesFingerprint.IsSome |> should equal true
        operation.InjectedEnvironment |> List.map _.Name
        |> should equal [ "DEPLOYMENT_ENVIRONMENT"; "DEPLOYMENT_TOKEN" ]
        operation.Container |> shouldEqual None
        report |> Json.Serialize |> should not' (contain "sensitive-value")

        let explanation = Diagnostics.renderExplanation report
        explanation |> should contain "app:build"
        explanation |> should contain "selection: explicit-root"
        explanation |> should contain "action: exec (non-cacheable)"
        explanation |> should contain "outcome: execute (explicit-root)"
        explanation |> should contain "terrabuild.environment"
        explanation |> should contain "environment-sensitive inputs:"
        explanation |> should contain "environment sensitivity: opted-in"
        explanation |> should contain "locks: deployment"
        explanation |> should contain "forwarded variables: CI"
        explanation |> should contain "forwarded variables fingerprint:"
        explanation |> should contain "injected environment: DEPLOYMENT_ENVIRONMENT, DEPLOYMENT_TOKEN"
        explanation |> should not' (contain "sensitive-value"))

[<Test>]
let ``Environment-sensitive inputs exclude deterministic build dimensions`` () =
    [ "terrabuild.arch"
      "terrabuild.branch_or_tag"
      "terrabuild.ci"
      "terrabuild.configuration"
      "terrabuild.environment"
      "terrabuild.group"
      "terrabuild.head_commit"
      "terrabuild.note"
      "terrabuild.os"
      "terrabuild.tag"
      "var.toolchain_version" ]
    |> List.map (fun name -> {
        GraphDef.EvaluationInput.Name = name
        GraphDef.EvaluationInput.ValueHash = "hash"
    })
    |> GraphDef.environmentSensitiveInputs
    |> List.map _.Name
    |> should equal
        [ "terrabuild.branch_or_tag"
          "terrabuild.ci"
          "terrabuild.environment"
          "terrabuild.group"
          "terrabuild.head_commit"
          "terrabuild.note"
          "terrabuild.tag" ]

[<Test>]
let ``Environment sensitivity status supports opt-in migration diagnostics`` () =
    let sensitiveInput = {
        GraphDef.EvaluationInput.Name = "terrabuild.environment"
        GraphDef.EvaluationInput.ValueHash = "hash"
    }

    GraphDef.environmentSensitivityStatus None [] |> should equal "neutral"
    GraphDef.environmentSensitivityStatus (Some true) [] |> should equal "opted-in-unused"
    GraphDef.environmentSensitivityStatus None [ sensitiveInput ] |> should equal "missing-opt-in"
    GraphDef.environmentSensitivityStatus (Some false) [ sensitiveInput ] |> should equal "declared-neutral"
    GraphDef.environmentSensitivityStatus (Some true) [ sensitiveInput ] |> should equal "opted-in"

[<Test>]
let ``Environment-neutral targets reject sensitive inputs before resolution`` () =
    withTempWorkspace (fun workspace ->
        writeFile workspace "WORKSPACE" """
workspace {}

locals {
  deployment_environment = terrabuild.environment ?? "dev"
}

extension @shell {
  env {
    DEPLOYMENT_ENVIRONMENT = local.deployment_environment
  }
}

target build {}
"""
        writeFile workspace "PROJECT" """
project app { @shell {} }
target build { @shell echo { args = "build" } }
"""

        let options = {
            baseOptions workspace (Set [ "build" ]) with
                ConfigOptions.Options.Environment = Some "staging"
        }

        (fun () -> runPipeline options |> ignore)
        |> assertKnownErrorContainsAll
            [ "Environment-neutral targets consume environment-sensitive inputs"
              "workspace/path#.:build: terrabuild.environment"
              "Set environment_sensitive = true"
              "Run 'terrabuild explain <target>' with the same options" ])

[<Test>]
let ``Environment-sensitive opt-in adds evaluated values to target hashes`` () =
    withTempWorkspace (fun workspace ->
        writeFile workspace "WORKSPACE" """
workspace {}

extension @shell {
  env {
    DEPLOYMENT_ENVIRONMENT = terrabuild.environment
  }
}

target build {
  environment_sensitive = true
}
"""
        writeFile workspace "PROJECT" """
project app { @shell {} }
target build { @shell echo { args = "build" } }
"""

        let targetHash environment =
            let options = {
                baseOptions workspace (Set [ "build" ]) with
                    ConfigOptions.Options.Environment = Some environment
            }
            (runPipeline options).SourceGraph.Nodes
            |> Map.values
            |> Seq.exactlyOne
            |> _.TargetHash

        targetHash "staging" |> should not' (equal (targetHash "live")))

[<Test>]
let ``Environment-sensitive opt-in adds evaluated values to resolved cache keys`` () =
    withTempWorkspace (fun workspace ->
        writeFile workspace "WORKSPACE" """
workspace {}
extension @shell {}
target build {
  environment_sensitive = true
}
"""
        // The sensitive value only selects the lock: it never reaches the resolved operations.
        writeFile workspace "PROJECT" """
project app { @shell {} }
target build {
  lock = terrabuild.environment
  @shell echo { args = "build" }
}
"""

        let resolvedNode environment =
            let options = {
                baseOptions workspace (Set [ "build" ]) with
                    ConfigOptions.Options.Environment = Some environment
            }
            (runPipeline options).ResolvedGraph.Nodes
            |> Map.values
            |> Seq.exactlyOne

        let staging = resolvedNode "staging"
        let live = resolvedNode "live"
        staging.Operations |> List.map GraphDef.operationCacheInput
        |> should equal (live.Operations |> List.map GraphDef.operationCacheInput)
        GraphDef.buildCacheKey staging |> should not' (equal (GraphDef.buildCacheKey live)))

[<Test>]
let ``Environment-neutral target hashes stay stable across environments`` () =
    withTempWorkspace (fun workspace ->
        writeFile workspace "WORKSPACE" """
workspace {}
extension @shell {}
target build {}
"""
        writeFile workspace "PROJECT" """
project app { @shell {} }
target build { @shell echo { args = "build" } }
"""

        let targetHash environment =
            let options = {
                baseOptions workspace (Set [ "build" ]) with
                    ConfigOptions.Options.Environment = Some environment
            }
            (runPipeline options).SourceGraph.Nodes
            |> Map.values
            |> Seq.exactlyOne
            |> _.TargetHash

        targetHash "staging" |> should equal (targetHash "live"))

[<Test>]
let ``Configuration pipeline keeps non-batch operations ungrouped`` () =
    withTempWorkspace (fun workspace ->
        writeFile workspace "WORKSPACE" """
workspace {}

target build {
  batch = ~single
}
"""
        writeFile workspace "src/a/PROJECT" """
project a { @shell {} }
target build {
  @shell echo { arguments = "a" }
}
"""
        writeFile workspace "src/b/PROJECT" """
project b { @shell {} }
target build {
  @shell echo { arguments = "b" }
}
"""

        let options = baseOptions workspace (Set [ "build" ])
        let stages = runPipeline options

        stages.FullGraph.Nodes.Count |> should equal 2
        stages.FullGraph.Nodes |> Map.values |> Seq.forall (fun node -> node.ClusterHash.IsNone) |> should equal true
        stages.FinalGraph.Batches.Count |> should equal 0
        stages.FinalGraph.Nodes.Count |> should equal stages.FullGraph.Nodes.Count)

[<Test>]
let ``Configuration pipeline applies project selection before resolving actions`` () =
    withTempWorkspace (fun workspace ->
        writeFile workspace "WORKSPACE" """
workspace {}

target build {}
"""
        writeFile workspace "apps/app/PROJECT" """
project app { @shell {} }
target build {
  @shell echo { args = "app" }
}
"""
        writeFile workspace "libs/lib/PROJECT" """
project lib { @shell {} }
target build {
  @shell echo { args = "lib" }
}
"""

        let options =
            { baseOptions workspace (Set [ "build" ]) with
                ConfigOptions.Options.Projects = Some (Set [ "app" ]) }

        let stages = runPipeline options
        let appNodeId = "workspace/path#apps/app:build"
        let libNodeId = "workspace/path#libs/lib:build"
        let selectedNodeIds = Set [ appNodeId ]
        let ids (graph: Graph) = graph.Nodes |> Map.keys |> Set.ofSeq

        stages.Config.SelectedProjects |> should equal (Set [ "workspace/path#apps/app" ])
        ids stages.FullGraph |> should equal (Set [ appNodeId; libNodeId ])
        ids stages.SourceGraph |> should equal selectedNodeIds
        ids stages.ResolvedGraph |> should equal selectedNodeIds
        ids stages.ActionGraph |> should equal selectedNodeIds
        ids stages.CascadedGraph |> should equal selectedNodeIds
        ids stages.FinalGraph |> should equal selectedNodeIds
        stages.FinalGraph.Nodes[appNodeId].Operations.Head.Arguments |> should equal "app")

[<Test>]
let ``Configuration pipeline selects an unnamed project by workspace-relative path`` () =
    withTempWorkspace (fun workspace ->
        writeFile workspace "WORKSPACE" """
workspace {}

target test {}
"""
        writeFile workspace "src/apps/Api.Tests/PROJECT" """
project { @shell {} }
target test {
  @shell echo { args = "tests" }
}
"""

        let options =
            { baseOptions workspace (Set [ "test" ]) with
                ConfigOptions.Options.Projects = Some (Set [ "SRC/APPS/API.TESTS/" ]) }

        let stages = runPipeline options
        let nodeId = "workspace/path#src/apps/api.tests:test"

        stages.Config.SelectedProjects |> should equal (Set [ "workspace/path#src/apps/api.tests" ])
        stages.FinalGraph.Nodes |> Map.keys |> Set.ofSeq |> should equal (Set [ nodeId ]))

[<Test>]
let ``Configuration rejects unknown project selectors`` () =
    withTempWorkspace (fun workspace ->
        writeFile workspace "WORKSPACE" """
workspace {}

target build {}
"""
        writeFile workspace "apps/app/PROJECT" """
project app { @shell {} }
target build {
  @shell echo { args = "app" }
}
"""

        let options =
            { baseOptions workspace (Set [ "build" ]) with
                ConfigOptions.Options.Projects = Some (Set [ "app"; "missing/project" ]) }

        Assert.That(
            Action(fun () -> runPipeline options |> ignore),
            Throws.TypeOf<TerrabuildException>()
                .With.Message.Contains("Unknown project selector(s): missing/project")))

[<Test>]
let ``Graph node stage expands current and upstream target dependencies`` () =
    withTempWorkspace (fun workspace ->
        writeFile workspace "WORKSPACE" """
workspace {}

target gen {}

target build {
  depends_on = [ target.gen
                 target.^build ]
}
"""
        writeFile workspace "apps/app/PROJECT" """
project app {
  depends_on = [ project.lib ]
  @shell {}
}
target gen {
  @shell echo { args = "gen" }
}
target build {
  @shell echo { args = "app" }
}
"""
        writeFile workspace "libs/lib/PROJECT" """
project lib { @shell {} }
target build {
  @shell echo { args = "lib" }
}
"""

        let stages = runPipeline (baseOptions workspace (Set [ "build" ]))
        let appBuild = "workspace/path#apps/app:build"
        let appGen = "workspace/path#apps/app:gen"
        let libBuild = "workspace/path#libs/lib:build"

        stages.FullGraph.Nodes[appBuild].Dependencies |> should equal (Set [ appGen; libBuild ])
        stages.FullGraph.Nodes[appGen].Dependencies |> should equal Set.empty<string>
        stages.FullGraph.Nodes[libBuild].Dependencies |> should equal Set.empty<string>
        stages.FullGraph.RootNodes |> should equal (Set [ appBuild ]))

[<Test>]
let ``Resolve stage honors explicit artifact mode and clears non-cacheable outputs`` () =
    withTempWorkspace (fun workspace ->
        writeFile workspace "WORKSPACE" """
workspace {}

target build {
  artifacts = ~none
  outputs = [ "dist/" ]
}
"""
        writeFile workspace "apps/app/PROJECT" """
project app { @shell {} }
target build {
  @shell echo { args = "build" }
}
"""

        let stages = runPipeline (baseOptions workspace (Set [ "build" ]))
        let node = stages.ResolvedGraph.Nodes["workspace/path#apps/app:build"]

        node.Operations.Length |> should equal 1
        node.Operations.Head.MetaCommand |> should equal "@shell echo"
        node.Artifacts |> should equal ArtifactMode.None
        node.DeclaredOutputs |> shouldEqual (Set.singleton "dist/")
        node.Outputs |> should equal Set.empty<string>
        node.ClusterHash |> shouldEqual None)

[<Test>]
let ``Resolve stage uses the last command cacheability as the target default`` () =
    withTempWorkspace (fun workspace ->
        writeFile workspace "WORKSPACE" """
workspace {}

target remote_last {}
target local_last {}

extension @pnpm {}
"""
        writeFile workspace "apps/app/PROJECT" """
project app { @shell {} }

target remote_last {
  @pnpm install {}
  @pnpm build {}
}

target local_last {
  @pnpm build {}
  @pnpm install {}
}
"""

        let stages = runPipeline (baseOptions workspace (Set [ "remote_last"; "local_last" ]))
        let remoteLast = stages.ResolvedGraph.Nodes["workspace/path#apps/app:remote_last"]
        let localLast = stages.ResolvedGraph.Nodes["workspace/path#apps/app:local_last"]

        remoteLast.Artifacts |> should equal ArtifactMode.Managed
        localLast.Artifacts |> should equal ArtifactMode.Workspace)

[<Test>]
let ``Resolved output patterns participate in target hash`` () =
    withTempWorkspace (fun workspace ->
        writeFile workspace "WORKSPACE" """
workspace {}

target build {
  artifacts = ~workspace
  outputs = terrabuild.configuration == "debug" ? [ "debug/**" ] : [ "release/**" ]
}
"""
        writeFile workspace "apps/app/PROJECT" """
project app { @shell {} }
target build {
  @shell echo { args = "build" }
}
"""

        let debug =
            runPipeline
                { baseOptions workspace (Set [ "build" ]) with
                    Configuration = Some "debug" }
        let release =
            runPipeline
                { baseOptions workspace (Set [ "build" ]) with
                    Configuration = Some "release" }
        let nodeId = "workspace/path#apps/app:build"
        let debugNode = debug.ResolvedGraph.Nodes[nodeId]
        let releaseNode = release.ResolvedGraph.Nodes[nodeId]

        debugNode.Outputs |> should equal (Set [ "debug/**" ])
        releaseNode.Outputs |> should equal (Set [ "release/**" ])
        debugNode.TargetHash = releaseNode.TargetHash |> should equal false)

[<Test>]
let ``Configuration pipeline includes repository in project hash`` () =
    withTempWorkspace (fun workspace ->
        writeFile workspace "WORKSPACE" """
workspace {}

target build {
  batch = ~single
}
"""
        writeFile workspace "src/a/PROJECT" """
project a { @shell {} }
target build {
  @shell echo { arguments = "a" }
}
"""

        let firstOptions =
            { baseOptions workspace (Set [ "build" ]) with
                ConfigOptions.Options.Repository = "acme/repo-a" }
        let secondOptions =
            { baseOptions workspace (Set [ "build" ]) with
                ConfigOptions.Options.Repository = "acme/repo-b" }

        let firstStages = runPipeline firstOptions
        let secondStages = runPipeline secondOptions
        let firstNode = firstStages.FullGraph.Nodes["workspace/path#src/a:build"]
        let secondNode = secondStages.FullGraph.Nodes["workspace/path#src/a:build"]

        firstNode.ProjectHash = secondNode.ProjectHash |> should equal false)

[<Test>]
let ``Configuration pipeline normalizes equivalent repository identities in project hash`` () =
    withTempWorkspace (fun workspace ->
        writeFile workspace "WORKSPACE" """
workspace {}

target build {
  batch = ~single
}
"""
        writeFile workspace "src/a/PROJECT" """
project a { @shell {} }
target build {
  @shell echo { arguments = "a" }
}
"""

        let firstOptions =
            { baseOptions workspace (Set [ "build" ]) with
                ConfigOptions.Options.Repository = "git@github.com:acme/repo.git" }
        let secondOptions =
            { baseOptions workspace (Set [ "build" ]) with
                ConfigOptions.Options.Repository = "acme/repo" }

        let firstStages = runPipeline firstOptions
        let secondStages = runPipeline secondOptions
        let firstNode = firstStages.FullGraph.Nodes["workspace/path#src/a:build"]
        let secondNode = secondStages.FullGraph.Nodes["workspace/path#src/a:build"]

        firstNode.ProjectHash |> should equal secondNode.ProjectHash)

[<Test>]
let ``Configuration pipeline keeps disconnected nodes unbatched in partition mode`` () =
    withTempWorkspace (fun workspace ->
        writeFile workspace "WORKSPACE" """
workspace {}

target build {
  batch = ~partition
}
"""
        writeFile workspace "src/a/PROJECT" """
project a {
  depends_on = [ project.b ]
  @dotnet {}
}
target build {
  @dotnet build {}
}
"""
        writeDotnetProject workspace "src/a" "a" [ "../b/b.csproj" ]

        writeFile workspace "src/b/PROJECT" """
project b { @dotnet {} }
target build {
  @dotnet build {}
}
"""
        writeDotnetProject workspace "src/b" "b" []

        writeFile workspace "src/c/PROJECT" """
project c { @dotnet {} }
target build {
  @dotnet build {}
}
"""
        writeDotnetProject workspace "src/c" "c" []

        let options = baseOptions workspace (Set [ "build" ])
        let stages = runPipeline options

        stages.FinalGraph.Batches.Count |> should equal 0
        stages.FinalGraph.Nodes.Count |> should equal 3
        stages.FinalGraph.Nodes |> Map.values |> Seq.forall (fun node -> node.Operations.Head.Arguments.Contains(".slnx") |> not) |> should equal true)

[<Test>]
let ``Configuration pipeline resolves project map lookups for current project version`` () =
    withTempWorkspace (fun workspace ->
        writeFile workspace "WORKSPACE" """
workspace {}

target build {}
"""
        writeFile workspace "src/a/PROJECT" """
project a { @shell {} }
target build {
  @shell echo { args = "${project.[terrabuild.project].version}" }
}
"""

        let options = baseOptions workspace (Set [ "build" ])
        let stages = runPipeline options
        let node = stages.ResolvedGraph.Nodes["workspace/path#src/a:build"]

        node.Operations.Head.Arguments |> should equal node.ProjectHash)

[<Test>]
let ``Configuration pipeline does not create dependency for static current project version`` () =
    withTempWorkspace (fun workspace ->
        writeFile workspace "WORKSPACE" """
workspace {}

target build {}
"""
        writeFile workspace "src/a/PROJECT" """
project a { @shell {} }
target build {
  @shell echo { args = "${project.a.version}" }
}
"""

        let options = baseOptions workspace (Set [ "build" ])
        let stages = runPipeline options
        let node = stages.ResolvedGraph.Nodes["workspace/path#src/a:build"]

        node.Operations.Head.Arguments |> should equal node.ProjectHash)

[<TestCase(true)>]
[<TestCase(false)>]
let ``Configuration pipeline creates single batch and respects member retry eligibility`` retryable =
    withTempWorkspace (fun workspace ->
        writeFile workspace "WORKSPACE" """
workspace {}

target build {
  batch = ~single
}
"""
        writeFile workspace "src/a/PROJECT" """
project a { @dotnet {} }
target build {
  @dotnet build {}
}
"""
        writeDotnetProject workspace "src/a" "a" []

        writeFile workspace "src/b/PROJECT" """
project b { @dotnet {} }
target build {
  @dotnet build {}
}
"""
        writeDotnetProject workspace "src/b" "b" []

        let retryableValue = if retryable then "true" else "false"
        writeFile workspace "src/c/PROJECT" $"""
project c {{ @dotnet {{}} }}
target build {{
  retryable = {retryableValue}
  @dotnet build {{}}
}}
"""
        writeDotnetProject workspace "src/c" "c" []

        let options = baseOptions workspace (Set [ "build" ])
        let stages = runPipeline options

        stages.FinalGraph.Batches.Count |> should equal 1
        let (batchId, members) = stages.FinalGraph.Batches |> Seq.head |> (|KeyValue|)
        members |> should equal (Set [ "workspace/path#src/a:build"; "workspace/path#src/b:build"; "workspace/path#src/c:build" ])
        let batchNode = stages.FinalGraph.Nodes[batchId]
        batchNode.Retryable |> shouldEqual (Some retryable)
        batchNode.Operations.Head.Arguments.Contains(".slnx") |> should equal true)

[<Test>]
let ``Batching restored nodes realizes their lazy dependencies`` () =
    withTempWorkspace (fun workspace ->
        writeFile workspace "WORKSPACE" """
workspace {}

target gen {
  outputs = [ "generated/**" ]
  build = ~lazy
  artifacts = ~workspace
}

target build {
  outputs = [ "bin/**" ]
  artifacts = ~managed
  batch = ~partition
  depends_on = [ target.gen
                 target.^build ]
}
"""
        writeFile workspace "src/a/PROJECT" """
project a {
  depends_on = [ project.b ]
  @dotnet {}
  @shell {}
}
target gen { @shell echo { args = "gen a" } }
target build { @dotnet build {} }
"""
        writeDotnetProject workspace "src/a" "a" [ "../b/b.csproj" ]

        writeFile workspace "src/b/PROJECT" """
project b {
  @dotnet {}
  @shell {}
}
target gen { @shell echo { args = "gen b" } }
target build { @dotnet build {} }
"""
        writeDotnetProject workspace "src/b" "b" []

        let options = { baseOptions workspace (Set [ "build" ]) with Force = false }
        let uncachedStages = runPipeline options
        let aBuildId = "workspace/path#src/a:build"
        let bBuildId = "workspace/path#src/b:build"
        let bGenId = "workspace/path#src/b:gen"
        let cache = successCache [ GraphDef.buildCacheKey uncachedStages.ResolvedGraph.Nodes[bBuildId] ]
        let stages = runPipelineWithCache cache options

        stages.ActionGraph.Nodes[aBuildId].Action |> should equal RunAction.Exec
        stages.ActionGraph.Nodes[bBuildId].Action |> should equal RunAction.Restore
        stages.CascadedGraph.Nodes[bGenId].Required |> should equal false
        stages.FinalGraph.Nodes[bGenId].Required |> should equal true
        stages.FinalGraph.Batches
        |> Map.values
        |> Seq.exactlyOne
        |> should equal (Set [ aBuildId; bBuildId ]))

[<Test>]
let ``Configuration pipeline disables clustering when one step is non-batchable`` () =
    withTempWorkspace (fun workspace ->
        writeFile workspace "WORKSPACE" """
workspace {}

target build {
  batch = ~single
}
"""
        writeFile workspace "src/a/PROJECT" """
project a {
  @dotnet {}
  @shell {}
}
target build {
  @dotnet build {}
  @shell echo { arguments = "a" }
}
"""
        writeDotnetProject workspace "src/a" "a" []

        writeFile workspace "src/b/PROJECT" """
project b {
  @dotnet {}
  @shell {}
}
target build {
  @dotnet build {}
  @shell echo { arguments = "b" }
}
"""
        writeDotnetProject workspace "src/b" "b" []

        let options = baseOptions workspace (Set [ "build" ])
        let stages = runPipeline options

        stages.FullGraph.Nodes |> Map.values |> Seq.forall (fun node -> node.ClusterHash.IsNone) |> should equal true
        stages.ResolvedGraph.Nodes |> Map.values |> Seq.forall (fun node -> node.ClusterHash.IsNone) |> should equal true
        stages.FinalGraph.Batches.Count |> should equal 0)

[<Test>]
let ``Configuration read fails on invalid batch value`` () =
    withTempWorkspace (fun workspace ->
        writeFile workspace "WORKSPACE" """
workspace {}

target build {
  batch = ~invalid
}
"""
        writeFile workspace "src/a/PROJECT" """
project a { @shell {} }
target build {
  @shell echo { arguments = "a" }
}
"""

        let options = baseOptions workspace (Set [ "build" ])
        assertKnownErrorContains "invalid" (fun () -> Configuration.read options |> ignore))

[<Test>]
let ``Configuration read reports undefined extension with project context`` () =
    withTempWorkspace (fun workspace ->
        writeFile workspace "WORKSPACE" """
workspace {}

target build {}
"""
        writeFile workspace "src/a/PROJECT" """
project a {}
target build {
  @missing run {}
}
"""

        let options = baseOptions workspace (Set [ "build" ])
        assertKnownErrorContainsAll
            [ "Error while parsing project 'src/a'"
              "Extension @missing is not defined" ]
            (fun () -> Configuration.read options |> ignore))

[<Test>]
let ``Graph node build fails when target is not defined in workspace`` () =
    withTempWorkspace (fun workspace ->
        writeFile workspace "WORKSPACE" """
workspace {}

target build {
  batch = ~single
}
"""
        writeFile workspace "src/a/PROJECT" """
project a { @shell {} }
target build {
  @shell echo { arguments = "a" }
}
"""

        let options = baseOptions workspace (Set [ "unknown" ])
        let options, config = Configuration.read options
        (fun () -> GraphPipeline.Node.build options config |> ignore)
        |> should (throwWithMessage "Target unknown is not defined in WORKSPACE") typeof<TerrabuildException>)

[<Test>]
let ``Graph node build reports circular target dependencies`` () =
    withTempWorkspace (fun workspace ->
        writeFile workspace "WORKSPACE" """
workspace {}

target build {
  depends_on = [ target.test ]
}

target test {
  depends_on = [ target.build ]
}
"""
        writeFile workspace "src/a/PROJECT" """
project a { @shell {} }
target build {
  @shell echo { args = "build" }
}
target test {
  @shell echo { args = "test" }
}
"""

        let options = baseOptions workspace (Set [ "build" ])
        let options, config = Configuration.read options

        assertKnownErrorContains
            "Circular target dependency detected: workspace/path#src/a:build -> workspace/path#src/a:test -> workspace/path#src/a:build"
            (fun () -> GraphPipeline.Node.build options config |> ignore))

[<Test>]
let ``Action pipeline excludes cached selected roots from runnable roots`` () =
    withTempWorkspace (fun workspace ->
        writeFile workspace "WORKSPACE" """
workspace {}

target gen {
  outputs = []
  build = ~lazy
  artifacts = ~workspace
}

target build {
  outputs = []
  artifacts = ~workspace
  depends_on = [ target.gen ]
}
"""
        writeFile workspace "src/a/PROJECT" """
project a { @shell {} }
target gen {
  @shell echo { arguments = "gen" }
}
target build {
  @shell echo { arguments = "build" }
}
"""

        let options = { baseOptions workspace (Set [ "build" ]) with Force = false }
        let uncachedStages = runPipeline options
        let buildNode = uncachedStages.ResolvedGraph.Nodes["workspace/path#src/a:build"]
        let genNode = uncachedStages.ResolvedGraph.Nodes["workspace/path#src/a:gen"]
        let cachedIds = Set [ GraphDef.buildCacheKey buildNode; GraphDef.buildCacheKey genNode ]
        let stages = runPipelineWithCache (successCache cachedIds) options

        stages.ActionGraph.RootNodes |> should equal Set.empty<string>
        stages.ActionGraph.Nodes[buildNode.Id].Action |> should equal RunAction.Restore
        stages.ActionGraph.Nodes[genNode.Id].Action |> should equal RunAction.Restore)

[<Test>]
let ``Cascade does not realize lazy dependencies behind restored nodes`` () =
    withTempWorkspace (fun workspace ->
        writeFile workspace "WORKSPACE" """
workspace {}

target install {
  outputs = []
  artifacts = ~workspace
  build = ~lazy
}

target build {
  outputs = [ "dist/**" ]
  artifacts = ~managed
  depends_on = [ target.install ]
}

target plan {
  outputs = []
  artifacts = ~managed
  depends_on = [ target.build ]
}
"""
        writeFile workspace "src/a/PROJECT" """
project a { @shell {} }
target install { @shell echo { args = "install" } }
target build { @shell echo { args = "build" } }
target plan { @shell echo { args = "plan" } }
"""

        let options = { baseOptions workspace (Set [ "plan" ]) with Force = false }
        let uncachedStages = runPipeline options
        let installId = "workspace/path#src/a:install"
        let buildId = "workspace/path#src/a:build"
        let planId = "workspace/path#src/a:plan"
        let cache = successCache [ GraphDef.buildCacheKey uncachedStages.ResolvedGraph.Nodes[buildId] ]
        let stages = runPipelineWithCache cache options

        stages.ActionGraph.Nodes[installId].Action |> should equal RunAction.Exec
        stages.ActionGraph.Nodes[buildId].Action |> should equal RunAction.Restore
        stages.ActionGraph.Nodes[planId].Action |> should equal RunAction.Exec
        stages.CascadedGraph.Nodes[installId].Required |> should equal false
        stages.CascadedGraph.Nodes[buildId].Required |> should equal true
        stages.CascadedGraph.Nodes[planId].Required |> should equal true)

[<Test>]
let ``Cascade realizes direct lazy dependencies of executing nodes`` () =
    withTempWorkspace (fun workspace ->
        writeFile workspace "WORKSPACE" """
workspace {}

target install {
  outputs = []
  artifacts = ~workspace
  build = ~lazy
}

target plan {
  outputs = []
  artifacts = ~managed
  depends_on = [ target.install ]
}
"""
        writeFile workspace "src/a/PROJECT" """
project a { @shell {} }
target install { @shell echo { args = "install" } }
target plan { @shell echo { args = "plan" } }
"""

        let options = { baseOptions workspace (Set [ "plan" ]) with Force = false }
        let stages = runPipeline options
        let installId = "workspace/path#src/a:install"
        let planId = "workspace/path#src/a:plan"

        stages.ActionGraph.Nodes[installId].Action |> should equal RunAction.Exec
        stages.ActionGraph.Nodes[planId].Action |> should equal RunAction.Exec
        stages.CascadedGraph.Nodes[installId].Required |> should equal true
        stages.CascadedGraph.Nodes[planId].Required |> should equal true)

[<Test>]
let ``Cascade never restores externally managed artifacts`` () =
    withTempWorkspace (fun workspace ->
        writeFile workspace "WORKSPACE" """
workspace {}

target image {
  outputs = []
  artifacts = ~external
}

target build {
  outputs = []
  artifacts = ~none
  depends_on = [ target.image ]
}
"""
        writeFile workspace "src/app/PROJECT" """
project app { @shell {} }
target image { @shell echo { args = "publish image" } }
target build { @shell echo { args = "consume image" } }
"""

        let options = { baseOptions workspace (Set [ "build" ]) with Force = false }
        let uncached = runPipeline options
        let imageId = "workspace/path#src/app:image"
        let buildId = "workspace/path#src/app:build"
        let imageCacheKey = GraphDef.buildCacheKey uncached.ResolvedGraph.Nodes[imageId]
        let stages = runPipelineWithCache (successCache [ imageCacheKey ]) options

        stages.ActionGraph.Nodes[imageId].Action |> should equal RunAction.Restore
        stages.ActionGraph.Nodes[buildId].Action |> should equal RunAction.Exec
        stages.CascadedGraph.Nodes[imageId].Required |> should equal false
        stages.CascadedGraph.Nodes[buildId].Required |> should equal true)

[<Test>]
let ``Action diagnostics distinguish forced and configured always builds`` () =
    withTempWorkspace (fun workspace ->
        writeFile workspace "WORKSPACE" """
workspace {}
target build {
  outputs = []
  artifacts = ~workspace
}
"""
        writeFile workspace "src/a/PROJECT" """
project a { @shell {} }
target build { @shell echo { args = "build" } }
"""
        let forced = runPipeline { baseOptions workspace (Set [ "build" ]) with Force = true }
        let forcedNode = forced.ActionGraph.Nodes["workspace/path#src/a:build"]
        (actionDecision forcedNode.Id).Reason |> should equal "forced-cli"

        writeFile workspace "src/a/PROJECT" """
project a { @shell {} }
target build {
  build = ~always
  @shell echo { args = "build" }
}
"""
        let configured = runPipeline { baseOptions workspace (Set [ "build" ]) with Force = false }
        let configuredNode = configured.ActionGraph.Nodes["workspace/path#src/a:build"]
        (actionDecision configuredNode.Id).Reason |> should equal "configured-always")

[<Test>]
let ``Action diagnostics report cache miss and cache hit evidence`` () =
    withTempWorkspace (fun workspace ->
        writeFile workspace "WORKSPACE" """
workspace {}
target build {
  outputs = []
  artifacts = ~workspace
}
"""
        writeFile workspace "src/a/PROJECT" """
project a { @shell {} }
target build { @shell echo { args = "build" } }
"""
        let options = { baseOptions workspace (Set [ "build" ]) with Force = false }
        let uncached = runPipeline options
        let node = uncached.ResolvedGraph.Nodes["workspace/path#src/a:build"]
        let miss = actionDecision node.Id
        miss.Reason |> should equal "cache-miss"
        miss.Cache.Value.Lookup |> should equal "miss"

        runPipelineWithCache (successCache [ GraphDef.buildCacheKey node ]) options |> ignore
        let hit = actionDecision node.Id
        hit.Reason |> should equal "cache-hit"
        hit.Cache.Value.Lookup |> should equal "hit"
        hit.Cache.Value.Origin |> shouldEqual (Some "local"))

[<Test>]
let ``Action rebuilds a successful summary whose outputs are unavailable offline`` () =
    withTempWorkspace (fun workspace ->
        writeFile workspace "WORKSPACE" """
workspace {}
target build {
  outputs = ["dist/**"]
  artifacts = ~managed
}
"""
        writeFile workspace "src/a/PROJECT" """
project a { @shell {} }
target build { @shell echo { args = "build" } }
"""
        let options = { baseOptions workspace (Set [ "build" ]) with Force = false; LocalOnly = true }
        let uncached = runPipeline options
        let node = uncached.ResolvedGraph.Nodes["workspace/path#src/a:build"]
        let cachedSummary = { buildTargetSummary true with Outputs = Cache.OutputState.Stored; Cache = ArtifactMode.Managed }
        let cache = SummaryCache(Map [ GraphDef.buildCacheKey node, cachedSummary ], canRestore = false) :> Cache.ICache

        let stages = runPipelineWithCache cache options

        stages.ActionGraph.Nodes[node.Id].Action |> should equal RunAction.Exec
        let decision = actionDecision node.Id
        decision.Reason |> should equal "cache-outputs-missing"
        decision.Cache.Value.Lookup |> should equal "miss")

[<Test>]
let ``Action diagnostics identify dependencies that propagate execution`` () =
    withTempWorkspace (fun workspace ->
        writeFile workspace "WORKSPACE" """
workspace {}
target gen {
  outputs = []
  artifacts = ~none
}
target build {
  outputs = []
  artifacts = ~workspace
  depends_on = [target.gen]
}
"""
        writeFile workspace "src/a/PROJECT" """
project a { @shell {} }
target gen { @shell echo { args = "gen" } }
target build { @shell echo { args = "build" } }
"""
        let stages = runPipeline { baseOptions workspace (Set [ "build" ]) with Force = false }
        let buildId = "workspace/path#src/a:build"
        let genId = "workspace/path#src/a:gen"
        let decision = actionDecision buildId
        decision.Reason |> should equal "dependency-executed"
        decision.Dependencies |> should equal [ genId ]
        stages.ActionGraph.Nodes[buildId].Action |> should equal RunAction.Exec)

[<Test>]
let ``Action pipeline keeps failed cached selected roots schedulable as summaries`` () =
    withTempWorkspace (fun workspace ->
        writeFile workspace "WORKSPACE" """
workspace {}

target build {
  outputs = []
  artifacts = ~workspace
}
"""
        writeFile workspace "src/a/PROJECT" """
project a { @shell {} }
target build {
  @shell echo { args = "build" }
}
"""

        let options = { baseOptions workspace (Set [ "build" ]) with Force = false }
        let uncachedStages = runPipeline options
        let node = uncachedStages.ResolvedGraph.Nodes["workspace/path#src/a:build"]
        let cache = failedCache (Set [ GraphDef.buildCacheKey node ])
        let stages = runPipelineWithCache cache options

        stages.ActionGraph.Nodes[node.Id].Action |> should equal RunAction.Summary
        stages.ActionGraph.RootNodes |> should equal (Set [ node.Id ])
        stages.CascadedGraph.RootNodes |> should equal (Set [ node.Id ])
        stages.FinalGraph.RootNodes |> should equal (Set [ node.Id ]))

[<Test>]
let ``Action pipeline realizes selected lazy roots when they must execute`` () =
    withTempWorkspace (fun workspace ->
        writeFile workspace "WORKSPACE" """
workspace {}

target gen {
  outputs = []
  build = ~lazy
  artifacts = ~workspace
}
"""
        writeFile workspace "src/a/PROJECT" """
project a { @shell {} }
target gen {
  @shell echo { arguments = "gen" }
}
"""

        let options = { baseOptions workspace (Set [ "gen" ]) with Force = false }
        let stages = runPipeline options
        let genNode = stages.ActionGraph.Nodes["workspace/path#src/a:gen"]

        genNode.Action |> should equal RunAction.Exec
        genNode.Required |> should equal true
        stages.ActionGraph.RootNodes |> should equal (Set [ genNode.Id ])
        stages.CascadedGraph.Nodes[genNode.Id].Required |> should equal true
        stages.CascadedGraph.RootNodes |> should equal (Set [ genNode.Id ])
        stages.FinalGraph.Nodes[genNode.Id].Required |> should equal true
        stages.FinalGraph.RootNodes |> should equal (Set [ genNode.Id ])

        let report =
            Diagnostics.build {
                Diagnostics.Context.Options = stages.Options
                Configuration = Some stages.Config
                FullGraph = Some stages.FullGraph
                SelectedGraph = Some stages.SourceGraph
                ResolvedGraph = Some stages.ResolvedGraph
                FinalGraph = Some stages.FinalGraph
                Cache = None
                Summary = None
                Status = "success"
                Completeness = "complete"
                Error = None
            }
        let explanation = Diagnostics.renderExplanation report
        explanation |> should contain "selection: explicit-root"
        explanation |> should contain "action: exec (cache-miss)"
        explanation |> should contain "outcome: execute (explicit-root)"

        let invalidReport =
            { report with
                Nodes = report.Nodes |> List.map (fun node -> { node with Scheduled = Some false; Outcome = Some "skip" }) }
        (fun () -> Diagnostics.renderExplanation invalidReport |> ignore)
        |> assertKnownErrorContainsAll [ "Explicitly selected root"; genNode.Id ])

[<Test>]
let ``Phase graph enlists transitive prerequisite targets without selecting phase peers`` () =
    withTempWorkspace (fun workspace ->
        writeFile workspace "WORKSPACE" """
workspace {}

phase toolchains {}
phase empty { depends_on = [ phase.toolchains ] }
phase application { depends_on = [ phase.empty ] }

target prepare {}
target dist {}
target build { phase = phase.application }
"""
        writeFile workspace "tools/pnpm/PROJECT" """
project pnpm { @shell {} }
target prepare { @shell echo { args = "prepare pnpm" } }
target dist {
  phase = phase.toolchains
  depends_on = [ target.prepare ]
  @shell echo { args = "dist pnpm" }
}
"""
        writeFile workspace "apps/app/PROJECT" """
project app { @shell {} }
target build { @shell echo { args = "build app" } }
"""
        writeFile workspace "apps/peer/PROJECT" """
project peer { @shell {} }
target build { @shell echo { args = "build peer" } }
"""

        let options =
            { baseOptions workspace (Set [ "build" ]) with
                ConfigOptions.Options.Projects = Some (Set [ "app" ]) }
        let stages = runPipeline options
        let appBuild = "workspace/path#apps/app:build"
        let peerBuild = "workspace/path#apps/peer:build"
        let pnpmDist = "workspace/path#tools/pnpm:dist"
        let pnpmPrepare = "workspace/path#tools/pnpm:prepare"

        stages.SourceGraph.Nodes.Keys |> Set.ofSeq
        |> should equal (Set [ appBuild; pnpmDist; pnpmPrepare ])
        stages.SourceGraph.Nodes[appBuild].Dependencies |> should contain pnpmDist
        stages.SourceGraph.Nodes[pnpmDist].Dependencies |> should contain pnpmPrepare
        stages.SourceGraph.Nodes.ContainsKey peerBuild |> should equal false)

[<Test>]
let ``Phase barriers do not propagate execution into cached downstream targets`` () =
    withTempWorkspace (fun workspace ->
        writeFile workspace "WORKSPACE" """
workspace {}

phase toolchains {}
phase application { depends_on = [ phase.toolchains ] }

target dist {}
target build { phase = phase.application }
"""
        writeFile workspace "toolchains/pnpm/PROJECT" """
project pnpm { @shell {} }
target dist {
  phase = phase.toolchains
  artifacts = ~external
  @shell echo { args = "build toolchain" }
}
"""
        writeFile workspace "apps/app/PROJECT" """
project app { @shell {} }
target build {
  artifacts = ~workspace
  @shell echo { args = "build app" }
}
"""

        let options = { baseOptions workspace (Set [ "build" ]) with Force = false }
        let uncached = runPipeline options
        let toolchainId = "workspace/path#toolchains/pnpm:dist"
        let appId = "workspace/path#apps/app:build"
        let appCacheKey = GraphDef.buildCacheKey uncached.ResolvedGraph.Nodes[appId]
        let stages = runPipelineWithCache (successCache [ appCacheKey ]) options

        stages.SourceGraph.Nodes[appId].PhaseDependencies |> should contain toolchainId
        stages.ActionGraph.Nodes[toolchainId].Action |> should equal RunAction.Exec
        stages.ActionGraph.Nodes[appId].Action |> should equal RunAction.Restore
        let decision = actionDecision appId
        decision.Reason |> should equal "cache-hit"
        decision.Dependencies.Length |> should equal 0)

[<Test>]
let ``Project phase nothing cancels workspace target phase inheritance`` () =
    withTempWorkspace (fun workspace ->
        writeFile workspace "WORKSPACE" """
workspace {}
phase application {}
target build { phase = phase.application }
"""
        writeFile workspace "apps/inherit/PROJECT" """
project inherit { @shell {} }
target build { @shell echo { args = terrabuild.phase } }
"""
        writeFile workspace "apps/optout/PROJECT" """
project optout { @shell {} }
target build {
  phase = nothing
  @shell echo { args = terrabuild.phase }
}
"""

        let stages = runPipeline (baseOptions workspace (Set [ "build" ]))
        stages.FullGraph.Nodes["workspace/path#apps/inherit:build"].Phase |> shouldEqual (Some "application")
        stages.FullGraph.Nodes["workspace/path#apps/optout:build"].Phase |> shouldEqual None
        stages.ResolvedGraph.Nodes["workspace/path#apps/inherit:build"].Operations.Head.Arguments |> should equal "application"
        stages.ResolvedGraph.Nodes["workspace/path#apps/optout:build"].Operations.Head.Arguments |> should equal "")

[<Test>]
let ``Phase assignment does not affect target hash`` () =
    withTempWorkspace (fun workspace ->
        let project = """
project app { @shell {} }
target build { @shell echo { args = "build" } }
"""
        writeFile workspace "apps/app/PROJECT" project
        writeFile workspace "tools/pnpm/PROJECT" """
project pnpm { @shell {} }
target dist {
  phase = phase.toolchains
  @shell echo { args = "dist" }
}
"""
        writeFile workspace "WORKSPACE" """
workspace {}
phase toolchains {}
phase application { depends_on = [ phase.toolchains ] }
target dist {}
target build { phase = phase.application }
"""
        let phased = runPipeline (baseOptions workspace (Set [ "build" ]))
        let nodeId = "workspace/path#apps/app:build"

        writeFile workspace "WORKSPACE" """
workspace {}
phase toolchains {}
phase application { depends_on = [ phase.toolchains ] }
target dist {}
target build {}
"""
        let unphased = runPipeline (baseOptions workspace (Set [ "build" ]))
        phased.ResolvedGraph.Nodes[nodeId].TargetHash |> should equal unphased.ResolvedGraph.Nodes[nodeId].TargetHash)

[<Test>]
let ``Configuration rejects undefined and cyclic phases`` () =
    withTempWorkspace (fun workspace ->
        writeFile workspace "WORKSPACE" """
workspace {}
phase application { depends_on = [ phase.missing ] }
target build {}
"""
        let options = baseOptions workspace (Set [ "build" ])
        assertKnownErrorContains "depends on undefined phase 'missing'" (fun () -> Configuration.read options |> ignore)

        writeFile workspace "WORKSPACE" """
workspace {}
target build { phase = phase.missing }
"""
        assertKnownErrorContains "Phase 'missing' is not defined in WORKSPACE" (fun () -> Configuration.read options |> ignore)

        writeFile workspace "WORKSPACE" """
workspace {}
phase first { depends_on = [ phase.second ] }
phase second { depends_on = [ phase.first ] }
target build {}
"""
        assertKnownErrorContains "Circular phase dependency detected" (fun () -> Configuration.read options |> ignore))

[<Test>]
let ``Phase lowering rejects cycles combined with ordinary dependencies`` () =
    withTempWorkspace (fun workspace ->
        writeFile workspace "WORKSPACE" """
workspace {}
phase toolchains {}
phase application { depends_on = [ phase.toolchains ] }
target build {}
target dist { depends_on = [ target.build ] }
"""
        writeFile workspace "app/PROJECT" """
project app { @shell {} }
target build {
  phase = phase.application
  @shell echo { args = "build" }
}
target dist {
  phase = phase.toolchains
  @shell echo { args = "dist" }
}
"""

        let options, config = Configuration.read (baseOptions workspace (Set [ "build" ]))
        let nodeGraph = GraphPipeline.Node.build options config
        assertKnownErrorContains "Circular target dependency detected after applying phases" (fun () -> GraphPipeline.Phase.build nodeGraph |> ignore))

[<Test>]
let ``Action evaluation fails closed when dependencies cannot be fulfilled`` () =
    withTempWorkspace (fun workspace ->
        let buildNode id dependency : GraphDef.Node =
            { GraphDef.Node.Id = id
              ProjectId = id
              ProjectName = Some id
              ProjectDir = workspace
              Target = "build"
              Phase = None
              Locks = Set.empty
              Dependencies = Set [ dependency ]
              PhaseDependencies = Set.empty
              HashOnly = Map.empty
              DeclaredOutputs = Set.empty
              Outputs = Set.empty
              ProjectHash = $"project-{id}"
              TargetHash = $"target-{id}"
              ClusterHash = None
              Node.CanReuseCache = true
              Node.Retryable = None
              Provenance = None
              Operations = []
              EvaluationInputs = []
              EnvironmentSensitive = None
              Artifacts = ArtifactMode.None
              Build = BuildMode.Auto
              Batch = BatchMode.Never
              Action = RunAction.Ignore
              Required = true }

        let graph : GraphDef.Graph =
            { Nodes = Map [ "a", buildNode "a" "b"; "b", buildNode "b" "a" ]
              RootNodes = Set [ "a" ]
              Batches = Map.empty
              Phases = Map.empty }

        assertKnownErrorContains "Unable to compute action" (fun () ->
            GraphPipeline.Action.build
                (baseOptions workspace (Set [ "build" ]))
                (NoopCache() :> Cache.ICache)
                graph
            |> ignore))

[<Test>]
let ``Hash dependencies resolve transitive inputs without scheduling producers`` () =
    withTempWorkspace (fun workspace ->
        writeFile workspace "WORKSPACE" """
workspace {}
target prepare {}
target build { depends_on = [ target.prepare ] }
target plan { depends_on = [ target.^build.hash ] artifacts = ~managed }
target apply { depends_on = [ target.plan, target.^build ] }
"""
        writeFile workspace "image/PROJECT" """
project image { @shell {} }
target prepare { @shell echo { args = "prepare" } }
target build { @shell echo { args = "build" } }
"""
        writeFile workspace "infra/PROJECT" """
project infra { depends_on = [ project.image ] }
target plan { @shell echo { args = "plan" } }
target apply { @shell echo { args = "apply" } }
"""
        let plan = "workspace/path#infra:plan"
        let build = "workspace/path#image:build"
        let apply = "workspace/path#infra:apply"
        let run target = runPipeline (baseOptions workspace (Set.singleton target))
        let planning = run "plan"
        planning.FinalGraph.Nodes |> Map.keys |> Seq.toList |> should equal [plan]
        let deployment = run "apply"
        deployment.SourceGraph.Nodes[apply].Dependencies |> should equal (Set [ plan; build ])
        let node = planning.ResolvedGraph.Nodes[plan]
        node.HashOnly |> should equal (Map [ build, deployment.ResolvedGraph.Nodes[build].TargetHash ])
        node.TargetHash |> should equal deployment.ResolvedGraph.Nodes[plan].TargetHash
        node.Dependencies.IsEmpty |> should equal true
        let cached =
            let options = { baseOptions workspace (Set.singleton "apply") with Force = false }
            runPipelineWithCache (successCache [ GraphDef.buildCacheKey node ]) options
        cached.ActionGraph.Nodes[build].Action |> should equal RunAction.Exec
        cached.ActionGraph.Nodes[plan].Action |> should equal RunAction.Restore
        let full = planning.FullGraph
        let config = planning.Config
        let image = config.Projects["workspace/path#image"]
        let prepare = { image.Targets["prepare"] with Hash = "changed" }
        let changed = { image with Targets = image.Targets.Add("prepare", prepare) }
        let altered = { config with Projects = config.Projects.Add("workspace/path#image", changed) }
        let resolved = GraphPipeline.Resolve.buildWithPlatform (fun () -> None) planning.Options altered full planning.SourceGraph
        resolved.Nodes[plan].TargetHash |> should not' (equal node.TargetHash))

[<TestCase("target.build.hash", "target.build")>]
[<TestCase("target.build", "target.build.hash")>]
let ``Strong dependency wins across scopes`` (inherited: string, local: string) =
    withTempWorkspace (fun workspace ->
        writeFile workspace "WORKSPACE" $"""
workspace {{}}
target build {{}}
target plan {{ depends_on = [ {inherited} ] }}
"""
        writeFile workspace "app/PROJECT" $"""
project app {{ @shell {{}} }}
target build {{ @shell echo {{ args = "build" }} }}
target plan {{
  depends_on = [ {local} ]
  @shell echo {{ args = "plan" }}
}}
"""
        let stages = runPipeline (baseOptions workspace (Set.singleton "plan"))
        let node = stages.ResolvedGraph.Nodes["workspace/path#app:plan"]
        node.HashOnly.IsEmpty |> should equal true
        node.Dependencies |> should equal (Set.singleton "workspace/path#app:build"))

[<Test>]
let ``Hash dependencies reject mixed cycles`` () =
    withTempWorkspace (fun workspace ->
        writeFile workspace "WORKSPACE" """
workspace {}
target build { depends_on = [ target.plan.hash ] }
target plan { depends_on = [ target.build ] }
"""
        writeFile workspace "app/PROJECT" """
project app { @shell {} }
target build { @shell echo { args = "build" } }
target plan { @shell echo { args = "plan" } }
"""
        assertKnownErrorContains "Circular target dependency" (fun () ->
            runPipeline (baseOptions workspace (Set.singleton "plan")) |> ignore))

[<Test>]
let ``Hash selector rejects unknown suffixes`` () =
    withTempWorkspace (fun workspace ->
        writeFile workspace "WORKSPACE" """
workspace {}
target plan { depends_on = [ target.build.digest ] }
"""
        assertKnownErrorContains "Expected a target reference" (fun () ->
            runPipeline (baseOptions workspace (Set.singleton "plan")) |> ignore))

[<Test>]
let ``Discovery exports unselected projects and separates fingerprint inputs from scheduled work`` () =
    withTempWorkspace (fun workspace ->
        // Match the canonical checkout path LibGit2 uses for ignore rules (macOS /var is a symlink).
        use repo = new LibGit2Sharp.Repository(workspace)
        let workspace = Path.TrimEndingDirectorySeparator(repo.Info.WorkingDirectory)
        writeFile workspace "WORKSPACE" """
workspace {}
target build {}
target plan { depends_on = [ target.^build.hash ] }
"""
        writeFile workspace "library/PROJECT" """
project lib { includes = [ "**/*" ] }
target build { @shell echo { args = "private-command" } }
"""
        writeFile workspace "library/source.txt" "input"
        writeFile workspace "app/PROJECT" """
project app { depends_on = [ project.lib ] }
target plan { @shell echo { args = "plan" } }
"""
        let options, config = Configuration.read (baseOptions workspace Set.empty)
        let graph = GraphPipeline.Node.build options config |> GraphPipeline.Phase.build
        let report = global.Program.discoveryReport options config graph
        let lib = report.Projects |> List.find (fun p -> p.Name = Some "lib")
        Assert.That(lib.Files, Does.Contain("library/source.txt"))
        let app = report.Projects |> List.find (fun p -> p.Name = Some "app")
        app.Dependencies |> should equal [lib.Id]
        let plan = report.Nodes |> List.find (fun n -> n.ProjectId = app.Id)
        plan.HashOnly |> should equal [lib.Id + ":build"]
        plan.Dependencies.IsEmpty |> should equal true
        let json = Json.Serialize report
        json.Contains("private-command") |> should equal false
        json.Contains(workspace) |> should equal false)
