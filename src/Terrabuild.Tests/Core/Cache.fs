module Terrabuild.Tests.Core.Cache
open System
open System.IO
open System.Text.Json
open FsUnit
open FsUnitTyped
open NUnit.Framework
open Collections

type private FakeStorage() =
    let uploads = ResizeArray<string>()
    let blobs = Collections.Generic.Dictionary<string, byte[]>()
    let mutable downloads = 0
    let downloadPaths = ResizeArray<string>()
    let mutable failReads = false
    let mutable failUploads = false

    member _.Uploads = uploads |> Seq.toList
    member _.Downloads = downloads
    member _.DownloadPaths = lock downloadPaths (fun () -> downloadPaths |> Seq.toList)
    member _.FailReads with get() = failReads and set value = failReads <- value
    member _.FailUploads with get() = failUploads and set value = failUploads <- value
    member _.Delete id = blobs.Remove(id) |> ignore
    member _.Corrupt id = blobs[id] <- [| 0uy; 1uy; 2uy |]
    member _.CorruptMetadata id =
        let document = System.Text.Json.Nodes.JsonNode.Parse(blobs[id]) |> Option.ofObj |> Option.get
        let metadata = document["metadata"] |> Option.ofObj |> Option.get
        metadata["data"] <- System.Text.Json.Nodes.JsonValue.Create("AAAA")
        blobs[id] <- System.Text.Encoding.UTF8.GetBytes(document.ToJsonString())
    member _.RemoveSummaryReference id =
        let document =
            System.Text.Json.Nodes.JsonNode.Parse(blobs[id])
            |> Option.ofObj
            |> Option.defaultWith (fun () -> failwith "Expected a manifest object")
        document.AsObject().Remove("metadata") |> ignore
        blobs[id] <- System.Text.Encoding.UTF8.GetBytes(document.ToJsonString())

    interface Contracts.IStorage with
        member _.Exists id =
            if failReads then failwith "remote read unavailable"
            blobs.ContainsKey(id)
        member _.TryDownload id =
            if failReads then failwith "remote read unavailable"
            match blobs.TryGetValue(id) with
            | true, contents ->
                System.Threading.Interlocked.Increment(&downloads) |> ignore
                lock downloadPaths (fun () -> downloadPaths.Add(id))
                let file = Path.GetTempFileName()
                File.WriteAllBytes(file, contents)
                Some file
            | _ -> None
        member _.Upload id sourceFile =
            if failUploads then failwith "remote upload unavailable"
            uploads.Add(id)
            blobs[id] <- File.ReadAllBytes(sourceFile)
        member _.Name = "fake"

let private withTempDir action =
    let root = Path.Combine(Path.GetTempPath(), $"terrabuild-cache-tests-{Guid.NewGuid():N}")
    Directory.CreateDirectory(root) |> ignore
    try
        action root
    finally
        if Directory.Exists(root) then
            Directory.Delete(root, true)

let private withHomeDir root action =
    let previousHome = Environment.GetEnvironmentVariable("HOME")
    Environment.SetEnvironmentVariable("HOME", root)
    try
        action ()
    finally
        Environment.SetEnvironmentVariable("HOME", previousHome)

let private summary (outputsDir: string option) =
    { Cache.TargetSummary.Provenance = None
      Cache.TargetSummary.Project = "."
      Cache.TargetSummary.Target = "build"
      Cache.TargetSummary.Operations = []
      Cache.TargetSummary.Outputs =
        if outputsDir.IsSome then Cache.OutputState.Stored
        else Cache.OutputState.Empty
      Cache.TargetSummary.IsSuccessful = true
      Cache.TargetSummary.StartedAt = DateTime.UtcNow.AddSeconds(-1.0)
      Cache.TargetSummary.EndedAt = DateTime.UtcNow
      Cache.TargetSummary.Duration = TimeSpan.FromSeconds(1.0)
      Cache.TargetSummary.Cache = GraphDef.ArtifactMode.Workspace }

let private createLocalCacheEntry (root: string) (id: string) entrySummary =
    let entryDir = Path.Combine(root, ".terrabuild", "cache", id.Replace('/', Path.DirectorySeparatorChar))
    let logsDir = Path.Combine(entryDir, "logs")
    Directory.CreateDirectory(logsDir) |> ignore
    File.WriteAllText(Path.Combine(logsDir, "summary.json"), entrySummary |> Json.Serialize)
    File.WriteAllText(Path.Combine(entryDir, "origin"), Cache.Origin.Local |> Json.Serialize)
    entryDir

[<Test>]
let ``cache completion returns logs when outputs do not exist`` () =
    withTempDir (fun root ->
        let storage = FakeStorage()
        let entryDir = Path.Combine(root, "entry")
        let entry = new Cache.NewEntry(entryDir, true, "project-hash/build/target-hash", storage, None) :> Cache.IEntry

        let files = entry.Complete(summary None)

        files.Length |> should equal 2
        files.Head.StartsWith("logs-") |> should equal true
        files.Tail |> should equal [ "manifest" ]
        storage.Uploads.Length |> should equal 2
        storage.Uploads.Head.StartsWith("project-hash/build/target-hash/logs-") |> should equal true
        storage.Uploads.Head.Split('/').Length |> should equal 4
        storage.Uploads.Tail |> should equal [ "project-hash/build/target-hash/manifest" ])

[<Test>]
let ``cache completion reports flat generation filenames for Insights`` () =
    withTempDir (fun root ->
        let storage = FakeStorage()
        let entryDir = Path.Combine(root, "entry")
        let entry = new Cache.NewEntry(entryDir, true, "project-hash/build/target-hash", storage, None) :> Cache.IEntry
        let sourceDir = Path.Combine(root, "source")
        Directory.CreateDirectory(sourceDir) |> ignore
        let artifact = Path.Combine(sourceDir, "artifact.txt")
        File.WriteAllText(artifact, "artifact")
        entry.StoreOutputs sourceDir [ artifact ] |> ignore

        let files = entry.Complete(summary (Some "outputs"))

        files.Length |> should equal 3
        files[0].StartsWith("outputs-") |> should equal true
        files[1].StartsWith("logs-") |> should equal true
        files[2] |> should equal "manifest"
        storage.Uploads.Length |> should equal 3
        storage.Uploads[0].StartsWith("project-hash/build/target-hash/outputs-") |> should equal true
        storage.Uploads[0].Split('/').Length |> should equal 4
        storage.Uploads[1].StartsWith("project-hash/build/target-hash/logs-") |> should equal true
        storage.Uploads[1].Split('/').Length |> should equal 4
        storage.Uploads[2] |> should equal "project-hash/build/target-hash/manifest")

[<Test>]
let ``cache completion records an empty output snapshot when outputs are not materialized`` () =
    withTempDir (fun root ->
        let storage = FakeStorage()
        let entryDir = Path.Combine(root, "entry")
        let entry = new Cache.NewEntry(entryDir, false, "project-hash/build/target-hash", storage, None) :> Cache.IEntry

        entry.Complete(summary (Some "outputs")) |> ignore

        use writtenSummary =
            Path.Combine(entryDir, "logs", "summary.json")
            |> File.ReadAllText
            |> JsonDocument.Parse

        writtenSummary.RootElement.GetProperty("outputs").GetString()
        |> shouldEqual "empty")

[<Test>]
let ``remote summary downloads become durable local entries`` () =
    withTempDir (fun root ->
        withHomeDir root (fun () ->
            let storage = FakeStorage()
            let id = "project-hash/build/remote-summary"
            let cache = Cache.Cache(storage, None) :> Cache.ICache
            let fixture = Path.Combine(TestContext.CurrentContext.TestDirectory, "TestFiles", "provenance-declaration-v1.json")
            let provenance = File.ReadAllText fixture |> Json.Deserialize<Contracts.ProvenanceDeclaration>
            let original = { summary None with Provenance = Some provenance }
            cache.GetEntry true id |> fun entry -> entry.Complete(original) |> ignore

            IO.deleteAny (Path.Combine(root, ".terrabuild", "cache"))

            let downloaded = Cache.Cache(storage, None) :> Cache.ICache
            (downloaded.TryGetSummaryOnly true id).Value |> snd |> _.Provenance |> shouldEqual original.Provenance
            storage.Downloads |> should equal 1

            let offline = Cache.Cache(storage, None) :> Cache.ICache
            (offline.TryGetSummaryOnly false id).Value |> snd |> _.Provenance |> shouldEqual original.Provenance
            storage.Downloads |> should equal 1
        ))

[<Test>]
let ``remote summary without downloaded outputs is not offline-restorable`` () =
    withTempDir (fun root ->
        withHomeDir root (fun () ->
            let storage = FakeStorage()
            let id = "project-hash/build/remote-outputs"
            let source = Path.Combine(root, "source")
            Directory.CreateDirectory(source) |> ignore
            let output = Path.Combine(source, "artifact.txt")
            File.WriteAllText(output, "artifact")

            let producer = Cache.Cache(storage, None) :> Cache.ICache
            let entry = producer.GetEntry true id
            entry.StoreOutputs source [ output ] |> ignore
            entry.Complete(summary (Some "outputs")) |> ignore
            IO.deleteAny (Path.Combine(root, ".terrabuild", "cache"))

            let consumer = Cache.Cache(storage, None) :> Cache.ICache
            let _, downloadedSummary = consumer.TryGetSummaryOnly true id |> Option.get

            consumer.CanRestore false id downloadedSummary |> should equal false
            consumer.CanRestore true id downloadedSummary |> should equal true
        ))

[<Test>]
let ``remote summary is not restorable when its output blob is missing`` () =
    withTempDir (fun root ->
        withHomeDir root (fun () ->
            let storage = FakeStorage()
            let id = "project-hash/build/missing-remote-outputs"
            let source = Path.Combine(root, "source")
            Directory.CreateDirectory(source) |> ignore
            let output = Path.Combine(source, "artifact.txt")
            File.WriteAllText(output, "artifact")

            let producer = Cache.Cache(storage, None) :> Cache.ICache
            let entry = producer.GetEntry true id
            entry.StoreOutputs source [ output ] |> ignore
            entry.Complete(summary (Some "outputs")) |> ignore
            let outputBlob = storage.Uploads |> List.find (fun path -> (path.Split('/')[3]).StartsWith("outputs-"))
            storage.Delete outputBlob
            IO.deleteAny (Path.Combine(root, ".terrabuild", "cache"))

            let consumer = Cache.Cache(storage, None) :> Cache.ICache
            let _, downloadedSummary = consumer.TryGetSummaryOnly true id |> Option.get

            consumer.CanRestore true id downloadedSummary |> should equal false
        ))

[<Test>]
let ``corrupt remote generations are treated as cache misses`` () =
    withTempDir (fun root ->
        withHomeDir root (fun () ->
            let storage = FakeStorage()
            let id = "project-hash/build/corrupt-generation"
            let producer = Cache.Cache(storage, None) :> Cache.ICache
            producer.GetEntry true id |> fun entry -> entry.Complete(summary None) |> ignore
            storage.CorruptMetadata (id + "/manifest")
            IO.deleteAny (Path.Combine(root, ".terrabuild", "cache"))

            let consumer = Cache.Cache(storage, None) :> Cache.ICache
            consumer.TryGetSummaryOnly true id |> shouldEqual None
        ))

[<Test>]
let ``remote transport failures are treated as cache misses`` () =
    withTempDir (fun root ->
        withHomeDir root (fun () ->
            let storage = FakeStorage()
            storage.FailReads <- true
            let cache = Cache.Cache(storage, None) :> Cache.ICache

            cache.TryGetSummaryOnly true "project-hash/build/unavailable" |> shouldEqual None
        ))

[<Test>]
let ``remote availability failures make missing outputs non-restorable`` () =
    withTempDir (fun root ->
        withHomeDir root (fun () ->
            let storage = FakeStorage()
            let id = "project-hash/build/unavailable-outputs"
            let entrySummary = summary (Some "outputs")
            createLocalCacheEntry root id entrySummary |> ignore
            storage.FailReads <- true
            let cache = Cache.Cache(storage, None) :> Cache.ICache

            cache.CanRestore true id entrySummary |> should equal false
        ))

[<Test>]
let ``remote publication failure preserves the completed local entry`` () =
    withTempDir (fun root ->
        withHomeDir root (fun () ->
            let storage = FakeStorage()
            storage.FailUploads <- true
            let id = "project-hash/build/upload-unavailable"
            let cache = Cache.Cache(storage, None) :> Cache.ICache
            let entry = cache.GetEntry true id

            entry.Complete(summary None) |> should be Empty

            let offline = Cache.Cache(storage, None) :> Cache.ICache
            offline.TryGetSummaryOnly false id |> shouldNotEqual None
        ))

[<Test>]
let ``new entries publish atomically over completed entries`` () =
    withTempDir (fun root ->
        let storage = FakeStorage()
        let entryDir = createLocalCacheEntry root "project-hash/build/target-hash" (summary None)
        let oldSummary = Path.Combine(entryDir, "logs", "summary.json") |> File.ReadAllText
        let entry = new Cache.NewEntry(entryDir, false, "project-hash/build/target-hash", storage, None) :> Cache.IEntry

        Path.Combine(entryDir, "logs", "summary.json") |> File.ReadAllText |> should equal oldSummary

        entry.Complete({ summary None with Target = "replacement" }) |> ignore

        use published =
            Path.Combine(entryDir, "logs", "summary.json")
            |> File.ReadAllText
            |> JsonDocument.Parse
        published.RootElement.GetProperty("target").GetString() |> shouldEqual "replacement")

[<TestCase(false)>]
[<TestCase(true)>]
let ``failed cache renames preserve the last completed entry`` (backupOccupied: bool) =
    withTempDir (fun root ->
        let entryDir = createLocalCacheEntry root "project-hash/build/target-hash" (summary None)
        let previous = Path.Combine(entryDir, "logs", "summary.json")
        let contents = File.ReadAllText(previous)
        let backup = $"{entryDir}.old-test"
        let stage = $"{entryDir}.tmp-test"
        if backupOccupied then
            Directory.CreateDirectory(backup) |> ignore
            File.WriteAllText(Path.Combine(backup, "sentinel"), "keep")
            Directory.CreateDirectory(stage) |> ignore
        // An occupied backup fails the first rename. A missing stage fails the second.
        Assert.Catch<IOException>(fun () -> Cache.replaceDirectoryWithBackup entryDir stage backup) |> ignore
        File.ReadAllText(previous) |> should equal contents
        if backupOccupied then
            File.ReadAllText(Path.Combine(backup, "sentinel")) |> should equal "keep"
        else Directory.Exists(backup) |> should equal false)

[<Test>]
let ``cache lookup recovers an entry interrupted after its previous version was moved`` () =
    withTempDir (fun root ->
        withHomeDir root (fun () ->
            let id = "project-hash/build/interrupted-publication"
            let entryDir = createLocalCacheEntry root id (summary None)
            let backupDir = $"{entryDir}.old-interrupted"
            Directory.Move(entryDir, backupDir)

            let cache = Cache.Cache(FakeStorage(), None) :> Cache.ICache
            cache.TryGetSummaryOnly false id |> shouldNotEqual None

            Directory.Exists(entryDir) |> should equal true
            Directory.Exists(backupDir) |> should equal false
        ))

[<Test>]
let ``cache lookup removes a stale publication backup after the new entry is visible`` () =
    withTempDir (fun root ->
        withHomeDir root (fun () ->
            let id = "project-hash/build/completed-publication"
            let entryDir = createLocalCacheEntry root id (summary None)
            let backupDir = $"{entryDir}.old-interrupted"
            Directory.CreateDirectory(backupDir) |> ignore

            let cache = Cache.Cache(FakeStorage(), None) :> Cache.ICache
            cache.TryGetSummaryOnly false id |> shouldNotEqual None

            Directory.Exists(entryDir) |> should equal true
            Directory.Exists(backupDir) |> should equal false
        ))

[<Test>]
let ``disposing an incomplete entry removes its staging directory`` () =
    withTempDir (fun root ->
        let entryDir = Path.Combine(root, "entry")
        let entry = new Cache.NewEntry(entryDir, false, "project-hash/build/target-hash", FakeStorage(), None) :> Cache.IEntry
        let logFile = entry.NextLogFile()
        File.WriteAllText(logFile, "scratch")

        entry.Dispose()

        Directory.EnumerateDirectories(root, ".entry.tmp-*")
        |> Seq.isEmpty
        |> should equal true)

[<Test>]
let ``restore replaces the complete declared output set`` () =
    withTempDir (fun root ->
        withHomeDir root (fun () ->
            let project = Path.Combine(root, "project")
            let generated = Path.Combine(project, "generated")
            let source = Path.Combine(root, "source")
            Directory.CreateDirectory(generated) |> ignore
            Directory.CreateDirectory(Path.Combine(source, "generated")) |> ignore
            File.WriteAllText(Path.Combine(generated, "cached.txt"), "old")
            File.WriteAllText(Path.Combine(generated, "stale.txt"), "stale")
            File.WriteAllText(Path.Combine(source, "generated", "cached.txt"), "cached")
            File.WriteAllText(Path.Combine(source, "generated", "new.txt"), "new")

            let id = "project-hash/build/restore"
            let cache = Cache.Cache(FakeStorage(), None) :> Cache.ICache
            let entry = cache.GetEntry false id
            entry.StoreOutputs source (IO.enumerateFiles source) |> ignore
            entry.Complete(summary (Some "outputs")) |> ignore

            cache.Restore false id (Set [ "generated/**" ]) project |> shouldNotEqual None

            File.ReadAllText(Path.Combine(generated, "cached.txt")) |> should equal "cached"
            File.ReadAllText(Path.Combine(generated, "new.txt")) |> should equal "new"
            File.Exists(Path.Combine(generated, "stale.txt")) |> should equal false
        ))

[<Test>]
let ``restore removes stale declared files for an empty cached output set`` () =
    withTempDir (fun root ->
        withHomeDir root (fun () ->
            let project = Path.Combine(root, "project")
            let generated = Path.Combine(project, "generated")
            Directory.CreateDirectory(generated) |> ignore
            let stale = Path.Combine(generated, "stale.txt")
            File.WriteAllText(stale, "stale")

            let id = "project-hash/build/restore-empty"
            let cache = Cache.Cache(FakeStorage(), None) :> Cache.ICache
            cache.GetEntry false id
            |> fun entry -> entry.Complete(summary None) |> ignore

            cache.Restore false id (Set [ "generated/**" ]) project |> shouldNotEqual None

            File.Exists(stale) |> should equal false
        ))

[<Test>]
let ``failed restore rolls the workspace back`` () =
    withTempDir (fun root ->
        withHomeDir root (fun () ->
            let project = Path.Combine(root, "project")
            let generated = Path.Combine(project, "generated")
            let source = Path.Combine(root, "source")
            Directory.CreateDirectory(generated) |> ignore
            Directory.CreateDirectory(Path.Combine(source, "generated")) |> ignore
            File.WriteAllText(Path.Combine(generated, "a.txt"), "original")
            Directory.CreateDirectory(Path.Combine(generated, "z-conflict")) |> ignore
            File.WriteAllText(Path.Combine(source, "generated", "a.txt"), "replacement")
            File.WriteAllText(Path.Combine(source, "generated", "z-conflict"), "cannot replace a directory")

            let id = "project-hash/build/rollback"
            let cache = Cache.Cache(FakeStorage(), None) :> Cache.ICache
            let entry = cache.GetEntry false id
            entry.StoreOutputs source (IO.enumerateFiles source) |> ignore
            entry.Complete(summary (Some "outputs")) |> ignore

            (fun () -> cache.Restore false id (Set [ "generated/**" ]) project |> ignore)
            |> should throw typeof<IOException>

            File.ReadAllText(Path.Combine(generated, "a.txt")) |> should equal "original"
            Directory.Exists(Path.Combine(generated, "z-conflict")) |> should equal true
            Directory.EnumerateDirectories(root, ".terrabuild-restore-*") |> Seq.isEmpty |> should equal true
        ))

[<Test>]
let ``restore brings back outputs declared outside the project directory`` () =
    withTempDir (fun root ->
        withHomeDir root (fun () ->
            let project = Path.Combine(root, "workspace", "src", "apps", "api")
            let output = Path.Combine(root, "workspace", "src", "apidefs", "api.json")
            Directory.CreateDirectory(project) |> ignore
            Directory.CreateDirectory(Path.GetDirectoryName(output)) |> ignore
            File.WriteAllText(output, "cached")

            let id = "project-hash/build/outside-project"
            let cache = Cache.Cache(FakeStorage(), None) :> Cache.ICache
            let entry = cache.GetEntry false id
            entry.StoreOutputs project [ output ] |> should equal Cache.OutputState.Stored
            entry.Complete(summary (Some "outputs")) |> ignore
            File.WriteAllText(output, "stale")

            cache.Restore false id (Set [ "../../apidefs/api.json" ]) project |> shouldNotEqual None

            File.ReadAllText(output) |> should equal "cached"
            Directory.Exists(Path.Combine(root, "workspace", "src", "apps", "apidefs")) |> should equal false
            Directory.EnumerateDirectories(Path.Combine(root, "workspace"), "apidefs", SearchOption.AllDirectories)
            |> Seq.toList
            |> should equal [ Path.GetDirectoryName(output) ]
            Directory.Exists(Path.Combine(root, ".terrabuild", "cache", "project-hash", "build", "apidefs")) |> should equal false
        ))

[<Test>]
let ``cache entries written before the external output layout are never reused`` () =
    // Before layout 2, outputs outside the project were copied outside the cache entry and the entry
    // was recorded as empty: restoring it deleted the output. Such targets must not get their pre-fix key.
    let preFixOutputsCacheInput (outputs: string list) = outputs |> List.sort |> Hash.sha256strings

    let external = [ "dist/**"; "../../apidefs/api.json" ]
    GraphPipeline.Resolve.outputsCacheInput external
    |> shouldNotEqual (preFixOutputsCacheInput external)

    let internal' = [ "dist/**"; "bin/" ]
    GraphPipeline.Resolve.outputsCacheInput internal'
    |> should equal (preFixOutputsCacheInput internal')

[<Test>]
let ``failed restore rolls back outputs declared outside the project directory`` () =
    withTempDir (fun root ->
        withHomeDir root (fun () ->
            let project = Path.Combine(root, "workspace", "app")
            let shared = Path.Combine(root, "workspace", "shared")
            let sourceProject = Path.Combine(root, "source", "app")
            let sourceShared = Path.Combine(root, "source", "shared")
            Directory.CreateDirectory(project) |> ignore
            Directory.CreateDirectory(Path.Combine(shared, "z-conflict")) |> ignore
            Directory.CreateDirectory(sourceProject) |> ignore
            Directory.CreateDirectory(sourceShared) |> ignore
            File.WriteAllText(Path.Combine(shared, "a.txt"), "original")
            File.WriteAllText(Path.Combine(sourceShared, "a.txt"), "replacement")
            File.WriteAllText(Path.Combine(sourceShared, "z-conflict"), "cannot replace a directory")

            let id = "project-hash/build/outside-project-rollback"
            let cache = Cache.Cache(FakeStorage(), None) :> Cache.ICache
            let entry = cache.GetEntry false id
            entry.StoreOutputs sourceProject (IO.enumerateFiles sourceShared) |> ignore
            entry.Complete(summary (Some "outputs")) |> ignore

            (fun () -> cache.Restore false id (Set [ "../shared/**" ]) project |> ignore)
            |> should throw typeof<IOException>

            File.ReadAllText(Path.Combine(shared, "a.txt")) |> should equal "original"
            Directory.Exists(Path.Combine(shared, "z-conflict")) |> should equal true
            Directory.EnumerateDirectories(Path.Combine(root, "workspace"), ".terrabuild-restore-*") |> Seq.isEmpty |> should equal true
        ))

[<Test>]
let ``restore recovery rolls back a transaction interrupted while applying`` () =
    withTempDir (fun root ->
        withHomeDir root (fun () ->
            let project = Path.Combine(root, "project") |> Path.GetFullPath
            let generated = Path.Combine(project, "generated")
            let projectHash = (Hash.sha256 project).Substring(0, 12).ToLowerInvariant()
            let transactionDir = Path.Combine(root, $".terrabuild-restore-{projectHash}-interrupted")
            let backup = Path.Combine(transactionDir, "backup", "generated")
            let staged = Path.Combine(transactionDir, "staged", "generated")
            Directory.CreateDirectory(generated) |> ignore
            Directory.CreateDirectory(backup) |> ignore
            Directory.CreateDirectory(staged) |> ignore
            File.WriteAllText(Path.Combine(generated, "cached.txt"), "partially restored")
            File.WriteAllText(Path.Combine(generated, "extra.txt"), "new cached output")
            File.WriteAllText(Path.Combine(backup, "cached.txt"), "original")
            File.WriteAllText(Path.Combine(staged, "remaining.txt"), "not applied")
            {| ProjectDirectory = project; Outputs = [ "generated/**" ] |}
            |> Json.Serialize
            |> IO.writeTextFile (Path.Combine(transactionDir, "transaction.json"))
            File.WriteAllText(Path.Combine(transactionDir, "state"), "applying")

            Cache.recoverOutputTransactions project

            File.ReadAllText(Path.Combine(generated, "cached.txt")) |> should equal "original"
            File.Exists(Path.Combine(generated, "extra.txt")) |> should equal false
            Directory.Exists(transactionDir) |> should equal false
        ))

[<Test>]
let ``restore recovery keeps a transaction committed before process death`` () =
    withTempDir (fun root ->
        withHomeDir root (fun () ->
            let project = Path.Combine(root, "project") |> Path.GetFullPath
            let generated = Path.Combine(project, "generated")
            let projectHash = (Hash.sha256 project).Substring(0, 12).ToLowerInvariant()
            let transactionDir = Path.Combine(root, $".terrabuild-restore-{projectHash}-committed")
            let backup = Path.Combine(transactionDir, "backup", "generated")
            Directory.CreateDirectory(generated) |> ignore
            Directory.CreateDirectory(backup) |> ignore
            File.WriteAllText(Path.Combine(generated, "cached.txt"), "restored")
            File.WriteAllText(Path.Combine(backup, "cached.txt"), "original")
            {| ProjectDirectory = project; Outputs = [ "generated/**" ] |}
            |> Json.Serialize
            |> IO.writeTextFile (Path.Combine(transactionDir, "transaction.json"))
            File.WriteAllText(Path.Combine(transactionDir, "state"), "committed")

            Cache.recoverOutputTransactions project

            File.ReadAllText(Path.Combine(generated, "cached.txt")) |> should equal "restored"
            Directory.Exists(transactionDir) |> should equal false
        ))

[<Test>]
let ``workspace recovery repairs nested projects before graph preparation`` () =
    withTempDir (fun root ->
        withHomeDir root (fun () ->
            let workspace = Path.Combine(root, "workspace")
            let project = Path.Combine(workspace, "apps", "api") |> Path.GetFullPath
            let generated = Path.Combine(project, "generated")
            let projectHash = (Hash.sha256 project).Substring(0, 12).ToLowerInvariant()
            let transactionDir = Path.Combine(workspace, "apps", $".terrabuild-restore-{projectHash}-interrupted")
            let backup = Path.Combine(transactionDir, "backup", "generated")
            Directory.CreateDirectory(generated) |> ignore
            Directory.CreateDirectory(backup) |> ignore
            File.WriteAllText(Path.Combine(generated, "value.txt"), "partial")
            File.WriteAllText(Path.Combine(backup, "value.txt"), "original")
            {| ProjectDirectory = project; Outputs = [ "generated/**" ] |}
            |> Json.Serialize
            |> IO.writeTextFile (Path.Combine(transactionDir, "transaction.json"))
            File.WriteAllText(Path.Combine(transactionDir, "state"), "applying")

            Cache.recoverWorkspaceOutputTransactions workspace

            File.ReadAllText(Path.Combine(generated, "value.txt")) |> should equal "original"
            Directory.Exists(transactionDir) |> should equal false
        ))

[<Test>]
let ``workspace recovery uses the global index after its legacy migration scan`` () =
    withTempDir (fun root ->
        withHomeDir root (fun () ->
            let workspace = Path.Combine(root, "workspace")
            let project = Path.Combine(workspace, "apps", "api") |> Path.GetFullPath
            Directory.CreateDirectory(project) |> ignore

            // Establish the one-time migration marker before creating an indexed interrupted restore.
            Cache.recoverWorkspaceOutputTransactions workspace

            let generated = Path.Combine(project, "generated")
            let projectHash = (Hash.sha256 project).Substring(0, 12).ToLowerInvariant()
            let transactionDir = Path.Combine(workspace, "apps", $".terrabuild-restore-{projectHash}-indexed")
            let backup = Path.Combine(transactionDir, "backup", "generated")
            Directory.CreateDirectory(generated) |> ignore
            Directory.CreateDirectory(backup) |> ignore
            File.WriteAllText(Path.Combine(generated, "value.txt"), "partial")
            File.WriteAllText(Path.Combine(backup, "value.txt"), "original")
            {| ProjectDirectory = project; Outputs = [ "generated/**" ] |}
            |> Json.Serialize
            |> IO.writeTextFile (Path.Combine(transactionDir, "transaction.json"))
            File.WriteAllText(Path.Combine(transactionDir, "state"), "applying")

            let indexDir = Path.Combine(root, ".terrabuild", "transactions", "restores")
            Directory.CreateDirectory(indexDir) |> ignore
            {| TransactionDirectory = transactionDir; ProjectDirectory = project |}
            |> Json.Serialize
            |> IO.writeTextFile (Path.Combine(indexDir, "interrupted.json"))

            Cache.recoverWorkspaceOutputTransactions workspace

            File.ReadAllText(Path.Combine(generated, "value.txt")) |> should equal "original"
            Directory.Exists(transactionDir) |> should equal false
            Directory.EnumerateFiles(indexDir) |> Seq.isEmpty |> should equal true
        ))

[<Test>]
let ``workspace recovery scans conservatively when a restore index is unreadable`` () =
    withTempDir (fun root ->
        withHomeDir root (fun () ->
            let workspace = Path.Combine(root, "workspace")
            let project = Path.Combine(workspace, "apps", "api") |> Path.GetFullPath
            Directory.CreateDirectory(project) |> ignore

            // Establish the migration marker so only the unreadable index triggers a scan.
            Cache.recoverWorkspaceOutputTransactions workspace

            let generated = Path.Combine(project, "generated")
            let projectHash = (Hash.sha256 project).Substring(0, 12).ToLowerInvariant()
            let transactionDir = Path.Combine(workspace, "apps", $".terrabuild-restore-{projectHash}-corrupt-index")
            let backup = Path.Combine(transactionDir, "backup", "generated")
            Directory.CreateDirectory(generated) |> ignore
            Directory.CreateDirectory(backup) |> ignore
            File.WriteAllText(Path.Combine(generated, "value.txt"), "partial")
            File.WriteAllText(Path.Combine(backup, "value.txt"), "original")
            {| ProjectDirectory = project; Outputs = [ "generated/**" ] |}
            |> Json.Serialize
            |> IO.writeTextFile (Path.Combine(transactionDir, "transaction.json"))
            File.WriteAllText(Path.Combine(transactionDir, "state"), "applying")

            let indexDir = Path.Combine(root, ".terrabuild", "transactions", "restores")
            Directory.CreateDirectory(indexDir) |> ignore
            let indexFile = Path.Combine(indexDir, $"{(Hash.sha256 transactionDir).ToLowerInvariant()}.json")
            File.WriteAllText(indexFile, "not-json")

            Cache.recoverWorkspaceOutputTransactions workspace

            File.ReadAllText(Path.Combine(generated, "value.txt")) |> should equal "original"
            Directory.Exists(transactionDir) |> should equal false
            File.Exists(indexFile) |> should equal false
        ))

[<Test>]
let ``prune cache deletes stale entries and preserves fresh siblings`` () =
    withTempDir (fun root ->
        let staleEntry = createLocalCacheEntry root "project-hash/build/stale-target" (summary None)
        let freshEntry = createLocalCacheEntry root "project-hash/build/fresh-target" (summary None)
        let malformedEntry =
            Path.Combine(root, ".terrabuild", "cache", "project-hash", "build", "malformed-target")
        Directory.CreateDirectory(malformedEntry) |> ignore

        File.SetLastWriteTimeUtc(Path.Combine(staleEntry, "origin"), DateTime.UtcNow.AddDays(-10.0))
        File.SetLastWriteTimeUtc(Path.Combine(freshEntry, "origin"), DateTime.UtcNow.AddDays(-2.0))

        let pruneSummary =
            Cache.pruneCacheEntries (Path.Combine(root, ".terrabuild", "cache")) (DateTime.UtcNow.AddDays(-7.0))

        pruneSummary.Scanned |> should equal 3
        pruneSummary.Pruned |> should equal 1
        pruneSummary.Skipped |> should equal 2
        Directory.Exists(staleEntry) |> should equal false
        Directory.Exists(freshEntry) |> should equal true
        Directory.Exists(malformedEntry) |> should equal true
        Directory.Exists(Path.Combine(root, ".terrabuild", "cache", "project-hash", "build")) |> should equal true)

[<Test>]
let ``prune cache skips entries without touching home or tmp`` () =
    withTempDir (fun root ->
        let cacheRoot = Path.Combine(root, ".terrabuild", "cache")
        let homeRoot = Path.Combine(root, ".terrabuild", "home")
        let tmpRoot = Path.Combine(root, ".terrabuild", "tmp")
        let staleEntry = createLocalCacheEntry root "project-hash/build/stale-target" (summary None)

        Directory.CreateDirectory(homeRoot) |> ignore
        Directory.CreateDirectory(tmpRoot) |> ignore
        File.WriteAllText(Path.Combine(homeRoot, "keep.txt"), "home")
        File.WriteAllText(Path.Combine(tmpRoot, "keep.txt"), "tmp")
        File.SetLastWriteTimeUtc(Path.Combine(staleEntry, "origin"), DateTime.UtcNow.AddDays(-10.0))

        Cache.pruneCacheEntries cacheRoot (DateTime.UtcNow.AddDays(-7.0)) |> ignore

        Directory.Exists(staleEntry) |> should equal false
        File.Exists(Path.Combine(homeRoot, "keep.txt")) |> should equal true
        File.Exists(Path.Combine(tmpRoot, "keep.txt")) |> should equal true)

[<Test>]
let ``prune cache removes stale abandoned staging directories`` () =
    withTempDir (fun root ->
        let cacheRoot = Path.Combine(root, ".terrabuild", "cache")
        let staging = Path.Combine(cacheRoot, "project-hash", "build", ".target-hash.tmp-abandoned")
        Directory.CreateDirectory(staging) |> ignore
        File.WriteAllText(Path.Combine(staging, ".lease"), "")
        Directory.SetLastWriteTimeUtc(staging, DateTime.UtcNow.AddDays(-10.0))

        let result = Cache.pruneCacheEntries cacheRoot (DateTime.UtcNow.AddDays(-7.0))

        result.Scanned |> should equal 1
        result.Pruned |> should equal 1
        Directory.Exists(staging) |> should equal false)

[<TestCase(false, false)>]
[<TestCase(true, false)>]
[<TestCase(true, true)>]
let ``prune cache preserves staging directories with active leases`` (hasOrigin: bool, committing: bool) =
    withTempDir (fun root ->
        let cacheRoot = Path.Combine(root, ".terrabuild", "cache")
        let staging = Path.Combine(cacheRoot, "project-hash", "build", ".target-hash.tmp-active")
        Directory.CreateDirectory(staging) |> ignore
        let leaseFile = if committing then Path.Combine(cacheRoot, "project-hash", "build", "target-hash.lock") else Path.Combine(staging, ".lease")

        do
            use _lease = new FileStream(leaseFile, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None)
            if hasOrigin then
                let origin = Path.Combine(staging, "origin")
                File.WriteAllText(origin, "local")
                File.SetLastWriteTimeUtc(origin, DateTime.UtcNow.AddDays(-10.0))
            Directory.SetLastWriteTimeUtc(staging, DateTime.UtcNow.AddDays(-10.0))

            let result = Cache.pruneCacheEntries cacheRoot (DateTime.UtcNow.AddDays(-7.0))

            result.Pruned |> should equal 0
            result.Skipped |> should equal 1
            Directory.Exists(staging) |> should equal true

        Cache.pruneCacheEntries cacheRoot (DateTime.UtcNow.AddDays(-7.0)) |> ignore
        Directory.Exists(staging) |> should equal false)

[<Test>]
let ``profile clear refuses to race an active Terrabuild process`` () =
    withTempDir (fun root ->
        withHomeDir root (fun () ->
            use _usage = Cache.acquireProfileUsage()

            let failure =
                Assert.Throws<Errors.TerrabuildException>(Action(fun () -> Cache.acquireProfileClearLease() |> ignore))
                |> Option.ofObj
                |> Option.get

            failure.Message |> should contain "other Terrabuild process"
        ))

[<Test>]
let ``profile clear removes abandoned process leases`` () =
    withTempDir (fun root ->
        withHomeDir root (fun () ->
            let stale = Path.Combine(root, ".terrabuild", "locks", "runs", "abandoned.lease")
            Directory.CreateDirectory(Path.GetDirectoryName(stale) |> nonNull) |> ignore
            File.WriteAllText(stale, "")

            use _clear = Cache.acquireProfileClearLease()

            File.Exists(stale) |> should equal false
        ))

[<Test>]
let ``try get summary only refreshes origin timestamp for local cache entries`` () =
    withTempDir (fun root ->
        withHomeDir root (fun () ->
            let entryDir = createLocalCacheEntry root "project-hash/build/target-hash" (summary None)
            let originFile = Path.Combine(entryDir, "origin")
            let oldTimestamp = DateTime.UtcNow.AddDays(-10.0)
            File.SetLastWriteTimeUtc(originFile, oldTimestamp)

            let cache = Cache.Cache(FakeStorage(), None) :> Cache.ICache
            let result = cache.TryGetSummaryOnly false "project-hash/build/target-hash"
            let refreshedTimestamp = File.GetLastWriteTimeUtc(originFile)

            result |> shouldNotEqual None
            refreshedTimestamp |> should be (greaterThan oldTimestamp)
        )
    )

[<Test>]
let ``try get summary only does not refresh origin timestamp when summary load fails`` () =
    withTempDir (fun root ->
        withHomeDir root (fun () ->
            let entryDir = Path.Combine(root, ".terrabuild", "cache", "project-hash", "build", "target-hash")
            let logsDir = Path.Combine(entryDir, "logs")
            let originFile = Path.Combine(entryDir, "origin")

            Directory.CreateDirectory(logsDir) |> ignore
            File.WriteAllText(Path.Combine(logsDir, "summary.json"), "{ invalid json")
            File.WriteAllText(originFile, Cache.Origin.Local |> Json.Serialize)

            let oldTimestamp = DateTime.UtcNow.AddDays(-10.0)
            File.SetLastWriteTimeUtc(originFile, oldTimestamp)

            let cache = Cache.Cache(FakeStorage(), None) :> Cache.ICache
            let result = cache.TryGetSummaryOnly false "project-hash/build/target-hash"
            let refreshedTimestamp = File.GetLastWriteTimeUtc(originFile)

            result |> shouldEqual None
            refreshedTimestamp |> should equal oldTimestamp
        )
    )

[<Test>]
let ``summary lookup observes publication after a cached miss and replacement`` () =
    withTempDir (fun root ->
        withHomeDir root (fun () ->
            let id = "project-hash/build/fresh-summary"
            let cache = Cache.Cache(FakeStorage(), None) :> Cache.ICache
            cache.TryGetSummaryOnly false id |> shouldEqual None
            use first = cache.GetEntry false id
            first.Complete(summary None) |> ignore
            cache.TryGetSummary false id |> Option.map _.Target |> shouldEqual (Some "build")
            use replacement = cache.GetEntry false id
            // A reader runs after writing starts, before publication.
            cache.TryGetSummary false id |> Option.map _.Target |> shouldEqual (Some "build")
            replacement.Complete({ summary None with Target = "replacement" }) |> ignore
            cache.TryGetSummary false id |> Option.map _.Target |> shouldEqual (Some "replacement")
            let other = Cache.Cache(FakeStorage(), None) :> Cache.ICache
            use external = other.GetEntry false id
            external.Complete({ summary None with Target = "external" }) |> ignore
            cache.TryGetSummary false id |> Option.map _.Target |> shouldEqual (Some "external")))

[<Test>]
let ``pruning a completed replacement cannot resurrect its previous generation`` () =
    withTempDir (fun root ->
        withHomeDir root (fun () ->
            let id = "project-hash/build/target-hash"
            let entryDir = createLocalCacheEntry root id (summary None)
            let backup = entryDir + ".old-interrupted"
            Directory.Move(entryDir, backup)
            createLocalCacheEntry root id { summary None with Target = "replacement" } |> ignore
            File.SetLastWriteTimeUtc(Path.Combine(entryDir, "origin"), DateTime.UtcNow.AddDays(-30.0))
            let result = Cache.pruneCacheEntries (Path.Combine(root, ".terrabuild", "cache")) (DateTime.UtcNow.AddDays(-7.0))
            result.Pruned |> shouldEqual 1
            let cache = Cache.Cache(FakeStorage(), None) :> Cache.ICache
            cache.TryGetSummaryOnly false id |> shouldEqual None
            Directory.Exists(backup) |> shouldEqual false))

[<Test>]
let ``prune preserves publication backups for entry recovery`` () =
    withTempDir (fun root ->
        let id = "project-hash/build/target-hash"
        let entryDir = createLocalCacheEntry root id (summary None)
        File.SetLastWriteTimeUtc(Path.Combine(entryDir, "origin"), DateTime.UtcNow.AddDays(-30.0))
        let backup = entryDir + ".old-" + Guid.NewGuid().ToString("N")
        Directory.Move(entryDir, backup)
        use _publisher = ExclusiveFileLock.acquire "test publisher" (entryDir + ".lock")
        let result = Cache.pruneCacheEntries (Path.Combine(root, ".terrabuild", "cache")) (DateTime.UtcNow.AddDays(-7.0))
        result.Pruned |> shouldEqual 0
        Directory.Exists(backup) |> shouldEqual true)

[<Test>]
let ``encrypted summary lookup does not download operation logs or outputs`` () =
    withTempDir (fun root ->
        withHomeDir root (fun () ->
            let storage = FakeStorage()
            let id = "project-hash/build/metadata-only"
            let key = Some (Array.init 32 byte)
            let producer = Cache.Cache(storage, key) :> Cache.ICache
            use entry = producer.GetEntry true id
            let log = entry.NextLogFile()
            File.WriteAllText(log, String.replicate 10000 "operation output\n")
            entry.Complete(summary None) |> ignore
            IO.deleteAny (Path.Combine(root, ".terrabuild", "cache"))
            let consumer = Cache.Cache(storage, key, allowRemoteWrites = false) :> Cache.ICache
            let found = consumer.TryGetSummaryOnly true id
            found.IsSome |> should equal true
            storage.DownloadPaths |> List.exists (fun path -> path.Contains("/logs-")) |> should equal false
            storage.DownloadPaths |> List.exists (fun path -> path.Contains("/outputs-")) |> should equal false
            storage.Downloads |> should equal 1
            consumer.TryGetSummary true id |> Option.isSome |> should equal true
            storage.DownloadPaths |> List.exists (fun path -> path.Contains("/logs-")) |> should equal true
            consumer.TryGetSummary false id |> Option.isSome |> should equal true
        ))

[<Test>]
let ``incorrect master key cannot reuse encrypted summary metadata`` () =
    withTempDir (fun root ->
        withHomeDir root (fun () ->
            let storage = FakeStorage()
            let id = "project-hash/build/encrypted-metadata"
            let producer = Cache.Cache(storage, Some (Array.init 32 byte)) :> Cache.ICache
            use entry = producer.GetEntry true id
            entry.Complete(summary None) |> ignore
            IO.deleteAny (Path.Combine(root, ".terrabuild", "cache"))
            let consumer = Cache.Cache(storage, Some (Array.create 32 99uy)) :> Cache.ICache
            consumer.TryGetSummaryOnly true id |> shouldEqual None
        ))


[<Test>]
let ``legacy generation manifests without summary metadata still download logs`` () =
    withTempDir (fun root ->
        withHomeDir root (fun () ->
            let storage = FakeStorage()
            let id = "project-hash/build/legacy-generation"
            let producer = Cache.Cache(storage, None) :> Cache.ICache
            use entry = producer.GetEntry true id
            entry.Complete(summary None) |> ignore
            storage.RemoveSummaryReference (id + "/manifest")
            IO.deleteAny (Path.Combine(root, ".terrabuild", "cache"))
            let consumer = Cache.Cache(storage, None) :> Cache.ICache
            consumer.TryGetSummaryOnly true id |> Option.isSome |> should equal true
            storage.DownloadPaths |> List.exists (fun path -> path.Contains("/logs-")) |> should equal true
        ))


[<Test>]
let ``metadata prefetch overlaps independent reads and keeps concurrency bounded`` () =
    withTempDir (fun root ->
        withHomeDir root (fun () ->
            let underlying = FakeStorage()
            let ids = [ for index in 1..12 -> $"project-{index}/build/hash" ]
            let producer = Cache.Cache(underlying, None) :> Cache.ICache
            for id in ids do
                use entry = producer.GetEntry true id
                entry.Complete(summary None) |> ignore
            IO.deleteAny (Path.Combine(root, ".terrabuild", "cache"))
            let gate = obj()
            let mutable active = 0
            let mutable peak = 0
            let storage =
                { new Contracts.IStorage with
                    member _.Name = "delayed"
                    member _.Upload id file = (underlying :> Contracts.IStorage).Upload id file
                    member _.Exists id = (underlying :> Contracts.IStorage).Exists id
                    member _.TryDownload id =
                        lock gate (fun () -> active <- active + 1; peak <- max peak active)
                        try
                            System.Threading.Thread.Sleep(30)
                            (underlying :> Contracts.IStorage).TryDownload id
                        finally lock gate (fun () -> active <- active - 1) }
            let consumer = Cache.Cache(storage, None)
            (consumer :> Cache.ICacheLookup).PrepareReads ids
            Assert.That(peak, Is.GreaterThan(1))
            Assert.That(peak, Is.LessThanOrEqualTo(8))
            let downloaded = underlying.Downloads
            for id in ids do
                (consumer :> Cache.ICache).TryGetSummaryOnly true id |> Option.isSome |> should equal true
            underlying.Downloads |> should equal downloaded
        ))

[<Test>]
let ``prefetch reads each authorization window before requesting the next`` () =
    withTempDir (fun root ->
        withHomeDir root (fun () ->
            let windows = ResizeArray<int * int>()
            let manifestsRead = System.Collections.Concurrent.ConcurrentDictionary<string, byte>()
            let storage =
                { new Contracts.IStorage with
                    member _.Name = "windowed fixture"
                    member _.Upload _ _ = failwith "Unused in this test"
                    member _.Exists _ = false
                    member _.TryDownload path =
                        if path.EndsWith("/manifest", StringComparison.Ordinal) then
                            manifestsRead.TryAdd(path, 0uy) |> ignore
                        None
                  interface Contracts.IBatchStorage with
                    member _.PrepareReads entries =
                        windows.Add(entries.Length, manifestsRead.Count) }
            let cache = Cache.Cache(storage, None) :> Cache.ICacheLookup
            cache.PrepareReads [ for index in 1..130 -> $"project-{index}/build/hash" ]
            windows |> Seq.toList |> shouldEqual [64, 0; 64, 64; 2, 128]
            manifestsRead.Count |> shouldEqual 130
        ))

[<TestCase(false)>]
[<TestCase(true)>]
let ``restored npm launchers retain relative symbolic links`` remote =
    if OperatingSystem.IsWindows() then Assert.Ignore("Requires POSIX symbolic-link creation")
    withTempDir (fun root ->
        withHomeDir root (fun () ->
            let source = Path.Combine(root, "source")
            let bin = Path.Combine(source, "node_modules", ".bin")
            let package = Path.Combine(source, "node_modules", "package")
            Directory.CreateDirectory(bin) |> ignore
            Directory.CreateDirectory(package) |> ignore
            File.WriteAllText(Path.Combine(package, "launcher.js"), "launcher")
            File.CreateSymbolicLink(Path.Combine(bin, "tool"), "../package/launcher.js") |> ignore
            let storage = FakeStorage()
            let cache = Cache.Cache(storage, None) :> Cache.ICache
            let id = "project-hash/install/symlinks"
            let entry = cache.GetEntry remote id
            entry.StoreOutputs source (IO.enumerateOutputFiles [ "node_modules/**" ] source) |> ignore
            entry.Complete(summary (Some "outputs")) |> ignore
            if remote then
                Directory.Delete(Path.Combine(root, ".terrabuild", "cache", id), true)
            let project = Path.Combine(root, "project")
            Directory.CreateDirectory(project) |> ignore
            cache.Restore remote id (Set [ "node_modules/**" ]) project |> shouldNotEqual None
            let launcher = Path.Combine(project, "node_modules", ".bin", "tool")
            Assert.That(String.Equals(FileInfo(launcher).LinkTarget, "../package/launcher.js", StringComparison.Ordinal), Is.True)
            File.ReadAllText(launcher) |> should equal "launcher"))

[<Test>]
let ``read-only remote cache saves a cache miss locally without uploading`` () =
    withTempDir (fun root ->
        withHomeDir root (fun () ->
            let storage = FakeStorage()
            let cache = Cache.Cache(storage, None, allowRemoteWrites = false) :> Cache.ICache
            let id = "project-hash/build/local-miss"
            cache.TryGetSummaryOnly true id |> shouldEqual None
            use entry = cache.GetEntry true id
            entry.Complete(summary None) |> shouldEqual []
            storage.Uploads |> shouldEqual []
            cache.TryGetSummary false id |> Option.map _.Target |> shouldEqual (Some "build")))

[<Test>]
let ``prefetch makes encrypted outputs available offline without touching the workspace`` () =
    withTempDir (fun root ->
        withHomeDir root (fun () ->
            let storage = FakeStorage()
            let key = Some (Array.init 32 byte)
            let id = "project/build/prefetch"
            let project = Path.Combine(root, "project")
            Directory.CreateDirectory(project) |> ignore
            let output = Path.Combine(project, "artifact.txt")
            File.WriteAllText(output, "cached")
            let producer = Cache.Cache(storage, key) :> Cache.ICache
            use entry = producer.GetEntry true id
            entry.StoreOutputs project [output] |> ignore
            entry.Complete(summary (Some "outputs")) |> ignore
            IO.deleteAny (Path.Combine(root, ".terrabuild", "cache"))
            File.WriteAllText(output, "workspace")
            let cache = Cache.Cache(storage, key)
            let reader = cache :> Cache.ICache
            reader.TryGetSummaryOnly true id |> Option.isSome |> should equal true
            let prefetch = cache :> Cache.IOutputPrefetch
            prefetch.PrefetchOutputs id
            let downloads = storage.Downloads
            prefetch.PrefetchOutputs id
            File.ReadAllText(output) |> should equal "workspace"
            reader.Restore false id (Set.singleton "artifact.txt") project |> Option.isSome |> should equal true
            File.ReadAllText(output) |> should equal "cached"
            storage.Downloads |> should equal downloads))
