module Terrabuild.Tests.Core.Logs
open System
open System.IO
open System.Text.RegularExpressions
open Collections
open FsUnit
open NUnit.Framework
open Cache

let private buildOptions (markdownFile: string) =
    { ConfigOptions.Options.Workspace = "."
      ConfigOptions.Options.HomeDir = "."
      ConfigOptions.Options.TmpDir = "."
      ConfigOptions.Options.SharedDir = "."
      ConfigOptions.Options.DryRun = false
      ConfigOptions.Options.Debug = false
      ConfigOptions.Options.MaxConcurrency = 1
      ConfigOptions.Options.Force = false
      ConfigOptions.Options.Retry = false
      ConfigOptions.Options.MaxRetries = 1
      ConfigOptions.Options.LocalOnly = true
      ConfigOptions.Options.StartedAt = DateTime.UtcNow.AddMinutes(-1.0)
      ConfigOptions.Options.Targets = Set [ "build" ]
      ConfigOptions.Options.Configuration = None
      ConfigOptions.Options.Environment = None
      ConfigOptions.Options.LogTypes = [ Contracts.LogType.Markdown markdownFile ]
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
        { Sha = "sha"
          Message = "msg"
          Author = "author"
          Email = "mail"
          Timestamp = DateTime.UtcNow }
      ConfigOptions.Options.CommitLog = []
      ConfigOptions.Options.Run = None }

let private buildTerminalOptions () =
    let markdownFile = Path.Combine(Path.GetTempPath(), $"terrabuild-tests-{Guid.NewGuid():N}.md")
    { buildOptions markdownFile with
        ConfigOptions.Options.LogTypes = [ Contracts.LogType.Terminal ] }

let private buildGitHubActionsOptions () =
    let markdownFile = Path.Combine(Path.GetTempPath(), $"terrabuild-tests-{Guid.NewGuid():N}.md")
    { buildOptions markdownFile with
        ConfigOptions.Options.LogTypes = [ Contracts.LogType.GitHubActions ] }

let private buildNode id projectDir projectHash targetHash =
    { GraphDef.Node.Id = id
      GraphDef.Node.ProjectId = id
      GraphDef.Node.ProjectName = None
      GraphDef.Node.ProjectDir = projectDir
      GraphDef.Node.Target = "build"
      GraphDef.Node.Phase = None
      GraphDef.Node.Locks = Set.empty
      GraphDef.Node.Dependencies = Set.empty
      GraphDef.Node.PhaseDependencies = Set.empty
      GraphDef.Node.HashOnly = Map.empty
      GraphDef.Node.DeclaredOutputs = Set.empty
      GraphDef.Node.Outputs = Set.empty
      GraphDef.Node.ProjectHash = projectHash
      GraphDef.Node.TargetHash = targetHash
      GraphDef.Node.ClusterHash = Some "cluster"
      GraphDef.Node.CanReuseCache = true
      GraphDef.Node.Retryable = None
      GraphDef.Node.Provenance = None
      GraphDef.Node.Operations = []
      GraphDef.Node.EvaluationInputs = []
      GraphDef.Node.EnvironmentSensitive = None
      GraphDef.Node.Artifacts = GraphDef.ArtifactMode.Workspace
      GraphDef.Node.Build = GraphDef.BuildMode.Auto
      GraphDef.Node.Batch = GraphDef.BatchMode.Single
      GraphDef.Node.Action = GraphDef.RunAction.Exec
      GraphDef.Node.Required = true }

let private buildSummaryInfo () =
    { Runner.NodeInfo.Provenance = None
      Runner.NodeInfo.Request = Runner.TaskRequest.Exec
      Runner.NodeInfo.Status = Runner.TaskStatus.Success DateTime.UtcNow
      Runner.NodeInfo.Project = "."
      Runner.NodeInfo.Target = "build"
      Runner.NodeInfo.ProjectHash = "ph"
      Runner.NodeInfo.TargetHash = "th" }

let private buildStep (logFile: string) =
    { OperationSummary.MetaCommand = "@dotnet build"
      OperationSummary.Command = "dotnet"
      OperationSummary.Arguments = "build"
      OperationSummary.Container = None
      OperationSummary.StartedAt = DateTime.UtcNow.AddSeconds(-2.0)
      OperationSummary.EndedAt = DateTime.UtcNow.AddSeconds(-1.0)
      OperationSummary.Duration = TimeSpan.FromSeconds(1.0)
      OperationSummary.Log = logFile
      OperationSummary.ExitCode = 0 }

let private buildTargetSummary (logFile: string) =
    { TargetSummary.Provenance = None
      TargetSummary.Project = "."
      TargetSummary.Target = "build"
      TargetSummary.Operations = [ [ buildStep logFile ] ]
      TargetSummary.Outputs = OutputState.Empty
      TargetSummary.IsSuccessful = true
      TargetSummary.StartedAt = DateTime.UtcNow.AddSeconds(-5.0)
      TargetSummary.EndedAt = DateTime.UtcNow.AddSeconds(-1.0)
      TargetSummary.Duration = TimeSpan.FromSeconds(4.0)
      TargetSummary.Cache = GraphDef.ArtifactMode.Workspace }

let private buildFailedTargetSummary (logFile: string) =
    let failedStep = { buildStep logFile with OperationSummary.ExitCode = 1 }
    { TargetSummary.Provenance = None
      TargetSummary.Project = "."
      TargetSummary.Target = "build"
      TargetSummary.Operations = [ [ failedStep ] ]
      TargetSummary.Outputs = OutputState.Empty
      TargetSummary.IsSuccessful = false
      TargetSummary.StartedAt = DateTime.UtcNow.AddSeconds(-5.0)
      TargetSummary.EndedAt = DateTime.UtcNow.AddSeconds(-1.0)
      TargetSummary.Duration = TimeSpan.FromSeconds(4.0)
      TargetSummary.Cache = GraphDef.ArtifactMode.Workspace }

type private FakeCache(summaries: Map<string, Origin * TargetSummary>) =
    interface ICache with
        member _.TryGetSummaryOnly _ id = summaries |> Map.tryFind id
        member _.CanRestore _ _ _ = true
        member _.TryGetSummary _ id = summaries |> Map.tryFind id |> Option.map snd
        member _.Restore _ id _outputs _projectDirectory = summaries |> Map.tryFind id |> Option.map snd
        member _.GetEntry _ _ = raise (NotImplementedException("unused in Logs tests"))

let private markdownAnchorCount (content: string) =
    Regex.Matches(content, "## <a name=\"user-content-").Count

let private captureConsoleOutput (run: unit -> unit) =
    let previousOut = Console.Out
    use writer = new StringWriter()
    Console.SetOut(writer)
    try
        run ()
        writer.ToString()
    finally
        Console.SetOut(previousOut)

[<Test>]
let ``Markdown links batch members to single batch anchor`` () =
    let root = Path.Combine(Path.GetTempPath(), $"terrabuild-tests-{Guid.NewGuid():N}")
    Directory.CreateDirectory(root) |> ignore
    let markdownFile = Path.Combine(root, "summary.md")
    let logFile = Path.Combine(root, "batch.log")
    File.WriteAllText(logFile, "batch log")

    try
        let nodeA = buildNode "node-a" "src/a" "project-a" "target-a"
        let nodeB = buildNode "node-b" "src/b" "project-b" "target-b"
        let batchId = "batch-id-123"
        let graph =
            { GraphDef.Graph.Nodes = [ nodeA.Id, nodeA; nodeB.Id, nodeB ] |> Map.ofList
              GraphDef.Graph.RootNodes = Set [ nodeA.Id; nodeB.Id ]
              GraphDef.Graph.Batches = Map [ batchId, Set [ nodeA.Id; nodeB.Id ] ]
              GraphDef.Graph.Phases = Map.empty }

        let summaries =
            [ nodeA; nodeB ]
            |> List.map (fun node ->
                let key = GraphDef.buildCacheKey node
                key, (Origin.Local, buildTargetSummary logFile))
            |> Map.ofList

        let runnerSummary =
            { Runner.Summary.Commit = "c"
              Runner.Summary.BranchOrTag = "main"
              Runner.Summary.StartedAt = DateTime.UtcNow.AddMinutes(-2.0)
              Runner.Summary.EndedAt = DateTime.UtcNow
              Runner.Summary.IsSuccess = true
              Runner.Summary.Targets = Set [ "build" ]
              Runner.Summary.Nodes = [ nodeA.Id, buildSummaryInfo (); nodeB.Id, buildSummaryInfo () ] |> Map.ofList }

        let logId = Guid.Parse("11111111-2222-3333-4444-555555555555")
        let options = buildOptions markdownFile
        let cache = FakeCache(summaries) :> ICache
        Logs.dumpLogs logId options cache graph runnerSummary

        let markdown = File.ReadAllText(markdownFile)
        let batchAnchor = Hash.md5 $"{logId} {batchId}" |> String.toLower
        let nodeAAnchor = Hash.md5 $"{logId} {nodeA.Id}" |> String.toLower
        let nodeBAnchor = Hash.md5 $"{logId} {nodeB.Id}" |> String.toLower

        markdown.Contains($"(#user-content-{batchAnchor})") |> should equal true
        markdown.Contains($"[build {nodeA.ProjectDir}](#user-content-{batchAnchor})") |> should equal true
        markdown.Contains($"[build {nodeB.ProjectDir}](#user-content-{batchAnchor})") |> should equal true
        markdown.Contains($"[build {nodeA.ProjectDir}](#user-content-{batchAnchor}) | 2s") |> should equal true
        markdown.Contains($"[build {nodeB.ProjectDir}](#user-content-{batchAnchor}) | 2s") |> should equal true
        markdown.Contains($"[build batch {batchId}]") |> should equal false
        markdown.Contains($"build {batchId}") |> should equal true
        markdown.Contains($"build {batchId} [src/a src/b]") |> should equal false
        markdown.Contains("Projects:") |> should equal false
        markdown.Contains("- src/a") |> should equal true
        markdown.Contains("- src/b") |> should equal true
        markdown.Contains("*Members:*") |> should equal false
        markdown.Contains($"## <a name=\"user-content-{batchAnchor}\"></a>") |> should equal true
        markdown.Contains($"## <a name=\"user-content-{nodeAAnchor}\"></a>") |> should equal false
        markdown.Contains($"## <a name=\"user-content-{nodeBAnchor}\"></a>") |> should equal false
        markdownAnchorCount markdown |> should equal 1
    finally
        if Directory.Exists(root) then Directory.Delete(root, true)

[<Test>]
let ``Markdown keeps separate anchors for non batched nodes`` () =
    let root = Path.Combine(Path.GetTempPath(), $"terrabuild-tests-{Guid.NewGuid():N}")
    Directory.CreateDirectory(root) |> ignore
    let markdownFile = Path.Combine(root, "summary.md")
    let logFile = Path.Combine(root, "single.log")
    File.WriteAllText(logFile, "single log")

    try
        let nodeA = buildNode "node-a" "src/a" "project-a" "target-a"
        let nodeB = buildNode "node-b" "src/b" "project-b" "target-b"
        let graph =
            { GraphDef.Graph.Nodes = [ nodeA.Id, nodeA; nodeB.Id, nodeB ] |> Map.ofList
              GraphDef.Graph.RootNodes = Set [ nodeA.Id; nodeB.Id ]
              GraphDef.Graph.Batches = Map.empty
              GraphDef.Graph.Phases = Map.empty }

        let summaries =
            [ nodeA; nodeB ]
            |> List.map (fun node ->
                let key = GraphDef.buildCacheKey node
                key, (Origin.Local, buildTargetSummary logFile))
            |> Map.ofList

        let runnerSummary =
            { Runner.Summary.Commit = "c"
              Runner.Summary.BranchOrTag = "main"
              Runner.Summary.StartedAt = DateTime.UtcNow.AddMinutes(-2.0)
              Runner.Summary.EndedAt = DateTime.UtcNow
              Runner.Summary.IsSuccess = true
              Runner.Summary.Targets = Set [ "build" ]
              Runner.Summary.Nodes = [ nodeA.Id, buildSummaryInfo (); nodeB.Id, buildSummaryInfo () ] |> Map.ofList }

        let logId = Guid.Parse("aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee")
        let options = buildOptions markdownFile
        let cache = FakeCache(summaries) :> ICache
        Logs.dumpLogs logId options cache graph runnerSummary

        let markdown = File.ReadAllText(markdownFile)
        let nodeAAnchor = Hash.md5 $"{logId} {nodeA.Id}" |> String.toLower
        let nodeBAnchor = Hash.md5 $"{logId} {nodeB.Id}" |> String.toLower

        markdown.Contains($"[build {nodeA.ProjectDir}](#user-content-{nodeAAnchor})") |> should equal true
        markdown.Contains($"[build {nodeB.ProjectDir}](#user-content-{nodeBAnchor})") |> should equal true
        markdown.Contains($"## <a name=\"user-content-{nodeAAnchor}\"></a>") |> should equal true
        markdown.Contains($"## <a name=\"user-content-{nodeBAnchor}\"></a>") |> should equal true
        markdownAnchorCount markdown |> should equal 2
    finally
        if Directory.Exists(root) then Directory.Delete(root, true)

[<Test>]
let ``Terminal renders batch label with hash and members`` () =
    let root = Path.Combine(Path.GetTempPath(), $"terrabuild-tests-{Guid.NewGuid():N}")
    Directory.CreateDirectory(root) |> ignore
    let logFile = Path.Combine(root, "batch.log")
    File.WriteAllText(logFile, "batch log")

    try
        let nodeA = buildNode "node-a" "src/apidefs/artapi" "project-a" "target-a"
        let nodeB = buildNode "node-b" "src/apidefs/investapi" "project-b" "target-b"
        let batchId = "978E73C1F15716974171313CD1EEEEA652866E985D0592BF3FF0C387F2EF6366"
        let graph =
            { GraphDef.Graph.Nodes = [ nodeA.Id, nodeA; nodeB.Id, nodeB ] |> Map.ofList
              GraphDef.Graph.RootNodes = Set [ nodeA.Id; nodeB.Id ]
              GraphDef.Graph.Batches = Map [ batchId, Set [ nodeA.Id; nodeB.Id ] ]
              GraphDef.Graph.Phases = Map.empty }

        let summaries =
            [ nodeA; nodeB ]
            |> List.map (fun node ->
                let key = GraphDef.buildCacheKey node
                key, (Origin.Local, buildTargetSummary logFile))
            |> Map.ofList

        let runnerSummary =
            { Runner.Summary.Commit = "c"
              Runner.Summary.BranchOrTag = "main"
              Runner.Summary.StartedAt = DateTime.UtcNow.AddMinutes(-2.0)
              Runner.Summary.EndedAt = DateTime.UtcNow
              Runner.Summary.IsSuccess = true
              Runner.Summary.Targets = Set [ "build" ]
              Runner.Summary.Nodes = [ nodeA.Id, buildSummaryInfo (); nodeB.Id, buildSummaryInfo () ] |> Map.ofList }

        let output =
            captureConsoleOutput (fun () ->
                let options = buildTerminalOptions ()
                let cache = FakeCache(summaries) :> ICache
                Logs.dumpLogs (Guid.NewGuid()) options cache graph runnerSummary)

        output.Contains($"build {batchId} [src/apidefs/artapi src/apidefs/investapi]") |> should equal true
    finally
        if Directory.Exists(root) then Directory.Delete(root, true)

[<Test>]
let ``Terminal truncates batch members after five projects`` () =
    let root = Path.Combine(Path.GetTempPath(), $"terrabuild-tests-{Guid.NewGuid():N}")
    Directory.CreateDirectory(root) |> ignore
    let logFile = Path.Combine(root, "batch.log")
    File.WriteAllText(logFile, "batch log")

    try
        let nodes =
            [ "node-1", "src/a1", "project-1", "target-1"
              "node-2", "src/a2", "project-2", "target-2"
              "node-3", "src/a3", "project-3", "target-3"
              "node-4", "src/a4", "project-4", "target-4"
              "node-5", "src/a5", "project-5", "target-5"
              "node-6", "src/a6", "project-6", "target-6"
              "node-7", "src/a7", "project-7", "target-7" ]
            |> List.map (fun (id, projectDir, projectHash, targetHash) -> buildNode id projectDir projectHash targetHash)
        let batchId = "ABCDEF"
        let graph =
            { GraphDef.Graph.Nodes = nodes |> List.map (fun node -> node.Id, node) |> Map.ofList
              GraphDef.Graph.RootNodes = nodes |> List.map (fun node -> node.Id) |> Set.ofList
              GraphDef.Graph.Batches = Map [ batchId, nodes |> List.map (fun node -> node.Id) |> Set.ofList ]
              GraphDef.Graph.Phases = Map.empty }

        let summaries =
            nodes
            |> List.map (fun node ->
                let key = GraphDef.buildCacheKey node
                key, (Origin.Local, buildTargetSummary logFile))
            |> Map.ofList

        let runnerSummary =
            { Runner.Summary.Commit = "c"
              Runner.Summary.BranchOrTag = "main"
              Runner.Summary.StartedAt = DateTime.UtcNow.AddMinutes(-2.0)
              Runner.Summary.EndedAt = DateTime.UtcNow
              Runner.Summary.IsSuccess = true
              Runner.Summary.Targets = Set [ "build" ]
              Runner.Summary.Nodes = nodes |> List.map (fun node -> node.Id, buildSummaryInfo ()) |> Map.ofList }

        let output =
            captureConsoleOutput (fun () ->
                let options = buildTerminalOptions ()
                let cache = FakeCache(summaries) :> ICache
                Logs.dumpLogs (Guid.NewGuid()) options cache graph runnerSummary)

        output.Contains("build ABCDEF [src/a1 src/a2 src/a3 src/a4 src/a5 ... +2]") |> should equal true
    finally
        if Directory.Exists(root) then Directory.Delete(root, true)

[<Test>]
let ``GitHubActions renders batch label with hash in failure annotation`` () =
    let root = Path.Combine(Path.GetTempPath(), $"terrabuild-tests-{Guid.NewGuid():N}")
    Directory.CreateDirectory(root) |> ignore
    let logFile = Path.Combine(root, "batch.log")
    File.WriteAllText(logFile, "batch log")

    try
        let nodeA = buildNode "node-a" "src/apps/ArtApi" "project-a" "target-a"
        let nodeB = buildNode "node-b" "src/apps/InvestApi" "project-b" "target-b"
        let nodeC = buildNode "node-c" "src/apps/PrintServer" "project-c" "target-c"
        let batchId = "4653FC463A16962B1E6E4B90900B46B5EDF33E89317E34E8F14AFA56D60786D4"
        let graph =
            { GraphDef.Graph.Nodes = [ nodeA.Id, nodeA; nodeB.Id, nodeB; nodeC.Id, nodeC ] |> Map.ofList
              GraphDef.Graph.RootNodes = Set [ nodeA.Id; nodeB.Id; nodeC.Id ]
              GraphDef.Graph.Batches = Map [ batchId, Set [ nodeA.Id; nodeB.Id; nodeC.Id ] ]
              GraphDef.Graph.Phases = Map.empty }

        let summaries =
            [ nodeA; nodeB; nodeC ]
            |> List.map (fun node ->
                let key = GraphDef.buildCacheKey node
                key, (Origin.Local, buildFailedTargetSummary logFile))
            |> Map.ofList

        let runnerSummary =
            { Runner.Summary.Commit = "c"
              Runner.Summary.BranchOrTag = "main"
              Runner.Summary.StartedAt = DateTime.UtcNow.AddMinutes(-2.0)
              Runner.Summary.EndedAt = DateTime.UtcNow
              Runner.Summary.IsSuccess = false
              Runner.Summary.Targets = Set [ "build" ]
              Runner.Summary.Nodes = [ nodeA.Id, buildSummaryInfo (); nodeB.Id, buildSummaryInfo (); nodeC.Id, buildSummaryInfo () ] |> Map.ofList }

        let output =
            captureConsoleOutput (fun () ->
                let options = buildGitHubActionsOptions ()
                let cache = FakeCache(summaries) :> ICache
                Logs.dumpLogs (Guid.NewGuid()) options cache graph runnerSummary)

        output.Contains($"::error title=build failed::build batch {batchId}") |> should equal true
    finally
        if Directory.Exists(root) then Directory.Delete(root, true)

[<TestCase("markdown", false, false)>]
[<TestCase("markdown", false, true)>]
[<TestCase("terminal", false, false)>]
[<TestCase("terminal", false, true)>]
[<TestCase("github", false, false)>]
[<TestCase("github", false, true)>]
[<TestCase("markdown", true, false)>]
[<TestCase("terminal", true, false)>]
[<TestCase("github", true, false)>]
let ``Renderers load operation logs before reading metadata-only entries`` (renderer: string) (localOnly: bool) (successful: bool) =
    let root = Path.Combine(Path.GetTempPath(), $"terrabuild-lazy-logs-{Guid.NewGuid():N}")
    Directory.CreateDirectory(root) |> ignore
    try
        let logFile = Path.Combine(root, "step1.log")
        let markdownFile = Path.Combine(root, "summary.md")
        let node = buildNode "node" "src/app" "project" "target"
        let targetSummary = if successful then buildTargetSummary logFile else buildFailedTargetSummary logFile
        let mutable loads = 0
        let cache =
            { new ICache with
                member _.TryGetSummaryOnly _ _ = Some (Origin.Remote, targetSummary)
                member _.CanRestore _ _ _ = true
                member _.TryGetSummary useRemote _ =
                    useRemote |> should equal (not localOnly)
                    loads <- loads + 1
                    if localOnly then None
                    else
                        File.WriteAllText(logFile, "downloaded operation log")
                        Some targetSummary
                member _.Restore _ _ _ _ = failwith "Rendering must not restore outputs"
                member _.GetEntry _ _ = failwith "Rendering must not execute commands" }
        let graph: GraphDef.Graph =
            { GraphDef.Graph.Nodes = Map [node.Id, node]
              RootNodes = Set [node.Id]
              Batches = Map.empty
              Phases = Map.empty }
        let runnerSummary: Runner.Summary =
            { Runner.Summary.Commit = "commit"
              BranchOrTag = "main"
              StartedAt = DateTime.UtcNow.AddMinutes(-1.0)
              EndedAt = DateTime.UtcNow
              IsSuccess = successful
              Targets = Set ["build"]
              Nodes = Map [node.Id, { buildSummaryInfo () with
                                        Status = if successful then Runner.TaskStatus.Success DateTime.UtcNow
                                                 else Runner.TaskStatus.Failure (DateTime.UtcNow, "failed") }] }
        let logType =
            match renderer with
            | "markdown" -> Contracts.LogType.Markdown markdownFile
            | "terminal" -> Contracts.LogType.Terminal
            | _ -> Contracts.LogType.GitHubActions
        let options = { buildOptions markdownFile with LocalOnly = localOnly; LogTypes = [logType] }
        let console = captureConsoleOutput (fun () -> Logs.dumpLogs (Guid.NewGuid()) options cache graph runnerSummary)
        let output = if renderer = "markdown" then File.ReadAllText(markdownFile) else console
        let needsLogs = renderer <> "github" || not successful
        loads |> should equal (if needsLogs then 1 else 0)
        output.Contains("downloaded operation log") |> should equal (not localOnly && needsLogs)
        File.Exists(logFile) |> should equal (not localOnly && needsLogs)
    finally
        Directory.Delete(root, true)

[<TestCase(true, true, false)>]
[<TestCase(true, true, true)>]
[<TestCase(true, false, true)>]
[<TestCase(false, false, false)>]
[<TestCase(false, false, true)>]
let ``GitHub summaries prioritize failures and respect existing UTF8 content`` insights published oversizedFailure =
    let root = Directory.CreateTempSubdirectory()
    try
        let markdown = Path.Combine(root.FullName, "summary.md")
        let log = Path.Combine(root.FullName, "failed.log")
        let successLog = Path.Combine(root.FullName, "success.log")
        let prefix = String('é', 520000) + "\n"
        File.WriteAllText(markdown, prefix)
        File.WriteAllText(log, if oversizedFailure then String('界', 4000) + "last error" else "error XYZ123")
        File.WriteAllText(successLog, "success output" + String('界', 4000))
        let good = buildNode "good" "src/good" "good" "good"
        let bad = buildNode "bad" "src/bad" "bad" "bad"
        let cache = FakeCache(Map [
            GraphDef.buildCacheKey good, (Origin.Local, buildTargetSummary successLog)
            GraphDef.buildCacheKey bad, (Origin.Local, buildFailedTargetSummary log) ])
        let graph: GraphDef.Graph =
            { Nodes = Map [good.Id, good; bad.Id, bad]
              RootNodes = Set [good.Id; bad.Id]
              Batches = Map.empty
              Phases = Map.empty }
        let summary: Runner.Summary =
            { Commit = "commit"
              BranchOrTag = "main"
              StartedAt = DateTime.UtcNow
              EndedAt = DateTime.UtcNow
              IsSuccess = false
              Targets = Set ["build"]
              Nodes = Map [good.Id, buildSummaryInfo ()
                           bad.Id, { buildSummaryInfo () with Status = Runner.TaskStatus.Failure (DateTime.UtcNow, "failed") }] }
        let links: Logs.InsightsLinks option =
            if insights then Some { Build = "https://example.org/build"; Log = fun entry _ -> if published then Some $"https://example.org/{entry}" else None }
            else None
        Logs.dumpWithLinks links (Guid.NewGuid()) (buildOptions markdown) cache graph summary
        let report = File.ReadAllText(markdown)
        (FileInfo(markdown).Length <= 1048576L) |> should equal true
        report.StartsWith(prefix) |> should equal true
        report.Contains("src/good") |> should equal true
        report.Contains("src/bad") |> should equal true
        report.Contains("success output") |> should equal false
        report.Contains("error XYZ123") |> should equal (not oversizedFailure)
        report.Contains("[View logs](https://example.org/bad/") |> should equal published
        report.Contains("[View logs](https://example.org/good/") |> should equal published
        report.Contains("last error") |> should equal (oversizedFailure && not published)
        report.Contains("GitHub job log") |> should equal (oversizedFailure && not published)
        report.Contains("View build in Insights") |> should equal insights
    finally
        root.Delete(true)
