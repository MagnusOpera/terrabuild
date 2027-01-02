module Cache
open System
open System.IO
open Collections
open Errors
open Serilog

[<RequireQualifiedAccess>]
type Origin =
    | Local
    | Remote

[<RequireQualifiedAccess>]
type OperationSummary = {
    MetaCommand: string
    Command: string
    Arguments: string
    Container: string option
    StartedAt: DateTime
    EndedAt: DateTime
    Duration: TimeSpan
    Log: string
    ExitCode: int
}

[<RequireQualifiedAccess>]
type OutputState =
    | NotManaged
    | Empty
    | Stored

[<RequireQualifiedAccess>]
type TargetSummary = {
    Provenance: Contracts.ProvenanceDeclaration option
    Project: string
    Target: string
    Operations: OperationSummary list list
    Outputs: OutputState
    IsSuccessful: bool
    StartedAt: DateTime
    EndedAt: DateTime
    Duration: TimeSpan
    Cache: GraphDef.ArtifactMode
}

[<RequireQualifiedAccess>]
type private StoredTargetSummary = {
    Provenance: Contracts.ProvenanceDeclaration option
    Project: string
    Target: string
    Operations: OperationSummary list list
    Outputs: OutputState
    IsSuccessful: bool
    StartedAt: DateTime
    EndedAt: DateTime
    Duration: TimeSpan
    Cache: GraphDef.ArtifactMode
}

[<RequireQualifiedAccess>]
type private RemoteBlob = {
    Path: string
    Sha256: string
}

[<RequireQualifiedAccess>]
type private RemoteMetadata = {
    Data: string
    Sha256: string
}

[<RequireQualifiedAccess>]
type private RemoteManifest = {
    Version: int
    Generation: string
    Logs: RemoteBlob
    Outputs: RemoteBlob option
    Metadata: RemoteMetadata option
}

[<RequireQualifiedAccess>]
type private RemoteManifestResult =
    | Missing
    | Invalid
    | Found of RemoteManifest


type ArtifactInfo = {
    Path: string
    Size: int
}

[<RequireQualifiedAccess>]
type PruneSummary = {
    Scanned: int
    Pruned: int
    Skipped: int
}


type IEntry =
    inherit IDisposable
    abstract NextLogFile: unit -> string
    abstract StoreOutputs: sourceDir:string -> entries:string list -> OutputState
    abstract StoreLogs: entries:string list -> unit
    abstract Complete: summary:TargetSummary -> string list

type ICacheLookup =
    abstract PrepareReads: entries:string list -> unit

/// Warm the private cache only. Never materialize files in the workspace here.
type IOutputPrefetch =
    abstract PrefetchOutputs: id:string -> unit

type ICache =
    abstract TryGetSummaryOnly: useRemote:bool -> id:string -> (Origin * TargetSummary) option
    abstract CanRestore: useRemote:bool -> id:string -> summary:TargetSummary -> bool
    abstract TryGetSummary: useRemote:bool -> id:string -> TargetSummary option
    abstract Restore: useRemote:bool -> id:string -> outputs:string set -> projectDirectory:string -> TargetSummary option
    abstract GetEntry: useRemote:bool -> id:string -> IEntry


let private summaryFilename = "summary.json"

let private originFilename = "origin"
let private stagingLeaseFilename = ".lease"
let private remoteManifestFilename = "remote.json"

type private ProfileUsageLease(stream: FileStream, path: string) =
    interface IDisposable with
        member _.Dispose() =
            stream.Dispose()
            try File.Delete(path)
            with
            | :? FileNotFoundException
            | :? DirectoryNotFoundException -> ()

let createTerrabuildProfile() =
    let tbDir = FS.combinePath (Environment.homeDirectory ()) ".terrabuild"
    IO.createDirectory tbDir
    tbDir

let private acquireProfileGate profile =
    let path = FS.combinePath profile "locks/profile.lock"
    path |> FS.parentDirectory |> Option.iter IO.createDirectory

    ExclusiveFileLock.acquire "Terrabuild profile gate" path

let internal acquireProfileUsage () =
    let profile = createTerrabuildProfile()
    use _gate = acquireProfileGate profile
    let path = FS.combinePath profile $"locks/runs/{Guid.NewGuid():N}.lease"
    path |> FS.parentDirectory |> Option.iter IO.createDirectory
    let stream = new FileStream(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None)
    new ProfileUsageLease(stream, path) :> IDisposable

let internal acquireProfileClearLease () =
    let profile = createTerrabuildProfile()
    let gate = acquireProfileGate profile
    try
        let leasesDir = FS.combinePath profile "locks/runs"
        let active = ResizeArray<string>()
        if Directory.Exists leasesDir then
            for path in Directory.EnumerateFiles(leasesDir, "*.lease") do
                try
                    use stale = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None)
                    stale.Dispose()
                    File.Delete(path)
                with :? IOException ->
                    active.Add(path)

        if active.Count > 0 then
            raiseInvalidArg $"Cannot clear Terrabuild data while {active.Count} other Terrabuild process(es) are active."
        gate :> IDisposable
    with _ ->
        gate.Dispose()
        reraise()

let createCache() =
    let cacheDir = FS.combinePath (createTerrabuildProfile()) "cache"
    IO.createDirectory cacheDir
    cacheDir

let createHome() =
    let cacheDir = FS.combinePath (createTerrabuildProfile()) "home"
    IO.createDirectory cacheDir
    cacheDir

let createTmp() =
    let cacheDir = FS.combinePath (createTerrabuildProfile()) "tmp"
    IO.createDirectory cacheDir
    cacheDir

let private setOrigin (origin: Origin) entryDir =
    let originFile = FS.combinePath entryDir originFilename
    origin |> Json.Serialize |> IO.writeTextFile originFile

let private getOrigin entryDir =
    let originFile = FS.combinePath entryDir originFilename
    originFile |> IO.readTextFile |> Json.Deserialize<Origin>

let private touchOrigin entryDir =
    let originFile = FS.combinePath entryDir originFilename
    try
        if File.Exists originFile then
            File.SetLastWriteTimeUtc(originFile, DateTime.UtcNow)
    with
    | :? FileNotFoundException
    | :? DirectoryNotFoundException -> ()

let private withEntryLock entryDir action =
    let parent =
        entryDir
        |> FS.parentDirectory
        |> Option.defaultWith (fun () -> raiseBugError $"Cache entry '{entryDir}' has no parent directory")
    IO.createDirectory parent
    let lockFile = $"{entryDir}.lock"

    use lease = ExclusiveFileLock.acquire "cache entry lock" lockFile
    action ()

let private createStagingDirectory entryDir =
    let parent =
        entryDir
        |> FS.parentDirectory
        |> Option.defaultWith (fun () -> raiseBugError $"Cache entry '{entryDir}' has no parent directory")
    IO.createDirectory parent
    let name = IO.getFilename entryDir
    let stagingDir = FS.combinePath parent $".{name}.tmp-{Guid.NewGuid():N}"
    if OperatingSystem.IsWindows() then IO.createDirectory stagingDir
    else Directory.CreateDirectory(stagingDir, UnixFileMode.UserRead ||| UnixFileMode.UserWrite ||| UnixFileMode.UserExecute) |> ignore
    stagingDir

let private acquireStagingLease stagingDir =
    let leaseFile = FS.combinePath stagingDir stagingLeaseFilename
    new FileStream(leaseFile, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None)

let private isStagingDirectory entryDir =
    let name = IO.getFilename entryDir
    name.StartsWith(".", StringComparison.Ordinal)
    && name.LastIndexOf(".tmp-", StringComparison.Ordinal) > 1

let internal replaceDirectoryWithBackup entryDir stagingDir backupDir =
    let hadPrevious = Directory.Exists entryDir
    // A failed first rename leaves the original in place. Only attempt
    // rollback after we have successfully moved that original aside.
    if hadPrevious then Directory.Move(entryDir, backupDir)
    try
        Directory.Move(stagingDir, entryDir)
    with _ ->
        if hadPrevious && not (Directory.Exists entryDir) then Directory.Move(backupDir, entryDir)
        reraise()

    // Cleanup failure cannot undo a successful commit. Recovery retries it.
    if hadPrevious then
        try IO.deleteAny backupDir
        with exn -> Log.Warning(exn, "Failed to clean up cache backup {BackupDir}", backupDir)

let private replaceDirectory entryDir stagingDir =
    replaceDirectoryWithBackup entryDir stagingDir $"{entryDir}.old-{Guid.NewGuid():N}"

let private recoverReplacedDirectory entryDir =
    let parent =
        entryDir
        |> FS.parentDirectory
        |> Option.defaultWith (fun () -> raiseBugError $"Cache entry '{entryDir}' has no parent directory")

    if Directory.Exists parent then
        let backups =
            Directory.EnumerateDirectories(parent, $"{IO.getFilename entryDir}.old-*")
            |> Seq.sortByDescending Directory.GetLastWriteTimeUtc
            |> List.ofSeq

        match Directory.Exists entryDir, backups with
        | false, newest :: older ->
            Directory.Move(newest, entryDir)
            older |> List.iter IO.deleteAny
        | true, backups ->
            backups |> List.iter IO.deleteAny
        | false, [] -> ()

let private publishDirectory entryDir stagingDir releaseStagingLease =
    withEntryLock entryDir (fun () ->
        recoverReplacedDirectory entryDir
        releaseStagingLease ()
        replaceDirectory entryDir stagingDir)

type private RestoreTransaction = {
    ProjectDirectory: string
    Outputs: string list
}

[<RequireQualifiedAccess>]
type private RestoreTransactionIndex = {
    TransactionDirectory: string
    ProjectDirectory: string
}

let private restoreMetadataFilename = "transaction.json"
let private restoreStateFilename = "state"
let private restorePrepared = "prepared"
let private restoreApplying = "applying"
let private restoreCommitted = "committed"

let private restoreIndexDirectory () = FS.combinePath (createTerrabuildProfile()) "transactions/restores"

let private restoreIndexPath transactionDir =
    let id = (Hash.sha256 transactionDir).ToLowerInvariant()
    FS.combinePath (restoreIndexDirectory()) $"{id}.json"

let private maxOutputParentDepth (outputs: string seq) =
    outputs |> Seq.map IO.outputParentDepth |> Seq.fold max 0

let private moveStoredFiles maxParentDepth targetDir baseDir files =
    for file in files do
        let relative = FS.relativePath baseDir file |> IO.fromStoredRelativePath maxParentDepth
        let target = FS.combinePath targetDir relative
        target
        |> FS.parentDirectory
        |> Option.iter IO.createDirectory
        File.Move(file, target, true)

let private writeRestoreFile transactionDir filename contents =
    let destination = FS.combinePath transactionDir filename
    let temporary = $"{destination}.{Guid.NewGuid():N}.tmp"
    IO.writeTextFile temporary contents
    File.Move(temporary, destination, true)

let private registerRestoreTransaction transactionDir projectDirectory =
    let directory = restoreIndexDirectory()
    IO.createDirectory directory
    let index : RestoreTransactionIndex =
        { RestoreTransactionIndex.TransactionDirectory = transactionDir
          RestoreTransactionIndex.ProjectDirectory = projectDirectory }
    index |> Json.Serialize |> writeRestoreFile directory (IO.getFilename (restoreIndexPath transactionDir))
    restoreIndexPath transactionDir

let private writeRestoreState transactionDir state =
    writeRestoreFile transactionDir restoreStateFilename state

let private rollbackRestore transactionDir (transaction: RestoreTransaction) =
    let backupDir = FS.combinePath transactionDir "backup"
    (IO.createSnapshot (Set transaction.Outputs) transaction.ProjectDirectory).TimestampedFiles.Keys
    |> Seq.iter File.Delete
    if Directory.Exists backupDir then
        let maxParentDepth = maxOutputParentDepth transaction.Outputs
        IO.copyStoredFiles maxParentDepth transaction.ProjectDirectory backupDir (IO.enumerateFiles backupDir) |> ignore

let private restoreTransactionPrefix projectDirectory =
    let projectHash = (Hash.sha256 projectDirectory).Substring(0, 12).ToLowerInvariant()
    $".terrabuild-restore-{projectHash}-"

let private recoverOutputTransactionsUnlocked projectDirectory parent =
    let pattern = $"{restoreTransactionPrefix projectDirectory}*"
    for transactionDir in Directory.EnumerateDirectories(parent, pattern) do
        let metadataFile = FS.combinePath transactionDir restoreMetadataFilename
        if File.Exists metadataFile then
            let transaction = metadataFile |> IO.readTextFile |> Json.Deserialize<RestoreTransaction>
            if Path.GetFullPath(transaction.ProjectDirectory) = projectDirectory then
                let stateFile = FS.combinePath transactionDir restoreStateFilename
                let state =
                    if File.Exists stateFile then IO.readTextFile stateFile
                    else restorePrepared
                match state with
                | state when state = restoreApplying -> rollbackRestore transactionDir transaction
                | state when state = restorePrepared || state = restoreCommitted -> ()
                | state -> raiseBugError $"Unknown cache restore transaction state '{state}' in '{transactionDir}'"
                IO.deleteAny transactionDir
        else
            IO.deleteAny transactionDir

let private restoreLockEntry projectDirectory =
    let profile = createTerrabuildProfile()
    let projectHash = (Hash.sha256 projectDirectory).ToLowerInvariant()
    FS.combinePath profile $"locks/restores/{projectHash}"

let internal recoverOutputTransactions projectDirectory =
    let projectDirectory = Path.GetFullPath(projectDirectory)
    let parent =
        projectDirectory
        |> FS.parentDirectory
        |> Option.defaultWith (fun () -> raiseBugError $"Project directory '{projectDirectory}' has no parent")
    withEntryLock (restoreLockEntry projectDirectory) (fun () ->
        recoverOutputTransactionsUnlocked projectDirectory parent)

let private isWithinDirectory root path =
    let relative = Path.GetRelativePath(root, path)
    relative = "."
    || (Path.IsPathRooted(relative) |> not
        && relative <> ".."
        && relative.StartsWith($"..{Path.DirectorySeparatorChar}", StringComparison.Ordinal) |> not)

let internal recoverWorkspaceOutputTransactions workspaceDirectory =
    let workspaceDirectory = Path.GetFullPath(workspaceDirectory)
    let mutable requiresFallbackScan = false

    // A transaction for the workspace root is its sibling, not its child.
    recoverOutputTransactions workspaceDirectory

    let indexDirectory = restoreIndexDirectory()
    if Directory.Exists indexDirectory then
        for indexFile in Directory.EnumerateFiles(indexDirectory, "*.json") do
            try
                let index = indexFile |> IO.readTextFile |> Json.Deserialize<RestoreTransactionIndex>
                let projectDirectory = Path.GetFullPath(index.ProjectDirectory)
                if isWithinDirectory workspaceDirectory projectDirectory then
                    recoverOutputTransactions projectDirectory
                    IO.deleteAny indexFile
            with exn ->
                Log.Warning(exn, "Retaining unreadable restore transaction index {IndexFile} and scanning the workspace for recovery", indexFile)
                requiresFallbackScan <- true

    let legacyMarker =
        let workspaceHash = (Hash.sha256 workspaceDirectory).ToLowerInvariant()
        FS.combinePath (createTerrabuildProfile()) $"transactions/legacy-scans/{workspaceHash}.done"

    let needsLegacyScan = not (File.Exists legacyMarker)
    if Directory.Exists workspaceDirectory && (needsLegacyScan || requiresFallbackScan) then
        let transactions =
            Directory.EnumerateDirectories(workspaceDirectory, ".terrabuild-restore-*", SearchOption.AllDirectories)
            |> Seq.choose (fun transactionDir ->
                let metadataFile = FS.combinePath transactionDir restoreMetadataFilename
                if File.Exists metadataFile then
                    let transaction = metadataFile |> IO.readTextFile |> Json.Deserialize<RestoreTransaction>
                    let projectDirectory = Path.GetFullPath(transaction.ProjectDirectory)
                    if isWithinDirectory workspaceDirectory projectDirectory then Some (transactionDir, projectDirectory)
                    else None
                else
                    None)
            |> Set.ofSeq

        transactions
        |> Set.iter (fun (transactionDir, projectDirectory) ->
            recoverOutputTransactions projectDirectory
            IO.deleteAny (restoreIndexPath transactionDir))

        if needsLegacyScan then
            legacyMarker |> FS.parentDirectory |> Option.iter IO.createDirectory
            writeRestoreFile (FS.parentDirectory legacyMarker |> Option.get) (IO.getFilename legacyMarker) "complete"

let private restoreOutputsTransaction cachedOutputs outputs projectDirectory =
    let projectDirectory = Path.GetFullPath(projectDirectory)
    let parent =
        projectDirectory
        |> FS.parentDirectory
        |> Option.defaultWith (fun () -> raiseBugError $"Project directory '{projectDirectory}' has no parent")

    withEntryLock (restoreLockEntry projectDirectory) (fun () ->
        recoverOutputTransactionsUnlocked projectDirectory parent

        let transactionDir = FS.combinePath parent $"{restoreTransactionPrefix projectDirectory}{Guid.NewGuid():N}"
        let stagedDir = FS.combinePath transactionDir "staged"
        let backupDir = FS.combinePath transactionDir "backup"
        let cachedFiles =
            cachedOutputs
            |> Option.map IO.enumerateFiles
            |> Option.defaultValue []
        let currentFiles = (IO.createSnapshot outputs projectDirectory).TimestampedFiles.Keys |> List.ofSeq
        let transaction = {
            ProjectDirectory = projectDirectory
            Outputs = outputs |> Set.toList
        }
        let mutable cleanup = false
        let mutable indexFile: string option = None

        try
            IO.createDirectory stagedDir
            IO.createDirectory backupDir
            transaction
            |> Json.Serialize
            |> writeRestoreFile transactionDir restoreMetadataFilename
            cachedOutputs
            |> Option.iter (fun cachedOutputs -> IO.copyStoredTree stagedDir cachedOutputs cachedFiles |> ignore)
            IO.copyFiles backupDir projectDirectory currentFiles |> ignore
            writeRestoreState transactionDir restorePrepared
            // From this point forward the transaction may mutate workspace files and must be globally discoverable.
            indexFile <- Some (registerRestoreTransaction transactionDir projectDirectory)

            try
                writeRestoreState transactionDir restoreApplying
                currentFiles |> List.iter File.Delete
                IO.enumerateFiles stagedDir |> moveStoredFiles (maxOutputParentDepth outputs) projectDirectory stagedDir
                writeRestoreState transactionDir restoreCommitted
                cleanup <- true
            with _ ->
                rollbackRestore transactionDir transaction
                cleanup <- true
                reraise()
        finally
            if cleanup && Directory.Exists transactionDir then IO.deleteAny transactionDir
            if cleanup then indexFile |> Option.iter IO.deleteAny)

let clearCache () =
    IO.deleteAny (createCache())

let clearHomeCache () =
    IO.deleteAny (createHome())

let clearTemp () =
    IO.deleteAny (createTmp())

let createDirectories() =
    createTerrabuildProfile() |> ignore
    createCache() |> ignore
    createHome() |> ignore
    createTmp() |> ignore

let pruneCacheEntries cacheDir cutoff =
    let emptySummary: PruneSummary = {
        Scanned = 0
        Pruned = 0
        Skipped = 0
    }

    if Directory.Exists cacheDir |> not then
        emptySummary
    else
        let pruneEntry (summary: PruneSummary) entryDir =
            let originFile = FS.combinePath entryDir originFilename
            let summary =
                { summary with
                    Scanned = summary.Scanned + 1 }

            // Publication backups belong to the original entry's lock and recovery protocol.
            if (IO.getFilename entryDir).Contains(".old-", StringComparison.Ordinal) then
                { summary with Skipped = summary.Skipped + 1 }
            elif isStagingDirectory entryDir then
                let staleStaging = Directory.GetLastWriteTimeUtc(entryDir) <= cutoff

                if not staleStaging then
                    { summary with Skipped = summary.Skipped + 1 }
                else
                    try
                        // Origin is written before publication. The staging lease
                        // protects preparation, then the destination lock protects
                        // the interval between closing the lease and renaming.
                        let name = IO.getFilename entryDir
                        let key = name.Substring(1, name.LastIndexOf(".tmp-", StringComparison.Ordinal) - 1)
                        let parent = Directory.GetParent(entryDir) |> nonNull
                        let lockPath = Path.Combine(parent.FullName, $"{key}.lock")
                        use _destination = new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None)
                        // Close the handle before deletion on Windows.
                        (acquireStagingLease entryDir).Dispose()
                        if Directory.Exists entryDir then
                            Directory.Delete(entryDir, true)
                            { summary with Pruned = summary.Pruned + 1 }
                        else
                            { summary with Skipped = summary.Skipped + 1 }
                    with
                    | :? IOException as exn when ExclusiveFileLock.isContentionError exn ->
                        { summary with Skipped = summary.Skipped + 1 }
                    | exn ->
                        Log.Warning(exn, "Failed to prune cache staging directory {EntryDir}", entryDir)
                        { summary with Skipped = summary.Skipped + 1 }
            elif not (File.Exists originFile) then
                { summary with Skipped = summary.Skipped + 1 }
            else
                let lastAccessedAt = File.GetLastWriteTimeUtc(originFile)
                if lastAccessedAt > cutoff then
                    { summary with Skipped = summary.Skipped + 1 }
                else
                    try
                        withEntryLock entryDir (fun () ->
                            if File.Exists originFile && File.GetLastWriteTimeUtc(originFile) <= cutoff then
                                // A crash after installation can leave a stale backup.
                                // Retire it first so lookup cannot undo this prune.
                                recoverReplacedDirectory entryDir
                                Directory.Delete(entryDir, true)
                                true
                            else
                                false)
                        |> function
                            | true -> { summary with Pruned = summary.Pruned + 1 }
                            | false -> { summary with Skipped = summary.Skipped + 1 }
                    with exn ->
                        Log.Warning(exn, "Failed to prune cache entry {EntryDir}", entryDir)
                        { summary with Skipped = summary.Skipped + 1 }

        IO.enumerateDirs cacheDir
        |> Seq.collect IO.enumerateDirs
        |> Seq.collect IO.enumerateDirs
        |> Seq.fold pruneEntry emptySummary

let pruneCache days =
    let cutoff = DateTime.UtcNow - TimeSpan.FromDays(days |> float)
    pruneCacheEntries (createCache()) cutoff


type NewEntry(entryDir: string, useRemote: bool, id: string, storage: Contracts.IStorage, masterKey: byte[] option) =
    let stagingDir = createStagingDirectory entryDir
    let stagingLease =
        try acquireStagingLease stagingDir
        with _ ->
            IO.deleteAny stagingDir
            reraise()
    let logsDir = FS.combinePath stagingDir "logs"
    let outputsDir = FS.combinePath stagingDir "outputs"
    let mutable logNum = 1
    let mutable completed = false
    let mutable leaseReleased = false

    let releaseStagingLease () =
        if not leaseReleased then
            leaseReleased <- true
            stagingLease.Dispose()
            IO.deleteAny (FS.combinePath stagingDir stagingLeaseFilename)

    let hasMaterializedOutputs () =
        Directory.Exists outputsDir &&
        (IO.enumerateFiles outputsDir |> List.isEmpty |> not)

    do
        IO.createDirectory logsDir
        // NOTE: outputs is created on demand only

    let write (summary: TargetSummary) file =
        let stored =
            { StoredTargetSummary.Provenance = summary.Provenance
              StoredTargetSummary.Project = summary.Project
              StoredTargetSummary.Target = summary.Target
              StoredTargetSummary.Operations =
                summary.Operations
                |> List.map (fun stepGroup ->
                    stepGroup
                    |> List.map (fun step -> { step with Log = IO.getFilename step.Log }))
              StoredTargetSummary.Outputs =
                match summary.Outputs with
                | OutputState.Stored when hasMaterializedOutputs () -> OutputState.Stored
                | OutputState.Stored -> OutputState.Empty
                | state -> state
              StoredTargetSummary.IsSuccessful = summary.IsSuccessful
              StoredTargetSummary.StartedAt = summary.StartedAt
              StoredTargetSummary.EndedAt = summary.EndedAt
              StoredTargetSummary.Duration = summary.Duration
              StoredTargetSummary.Cache = summary.Cache }

        stored |> Json.Serialize |> IO.writeTextFile file

    let encodeMetadata (sourceDir: string) : RemoteMetadata =
        let mutable tarFile: string | null = null
        let mutable compressedFile: string | null = null
        let mutable encryptedFile: string | null = null
        try
            tarFile <- Compression.tar sourceDir
            compressedFile <- Compression.compress (tarFile |> nonNull)
            encryptedFile <- Encryption.encrypt masterKey id (compressedFile |> nonNull)
            { RemoteMetadata.Data = Convert.ToBase64String(File.ReadAllBytes(encryptedFile |> nonNull))
              Sha256 = Hash.sha256file (encryptedFile |> nonNull) }
        finally
            IO.deleteAny encryptedFile
            IO.deleteAny compressedFile
            IO.deleteAny tarFile

    let uploadBlob (sourceDir: string) (path: string) : RemoteBlob =
        let mutable tarFile: string | null = null
        let mutable compressFile: string | null = null
        let mutable encryptedFile: string | null = null
        try
            tarFile <- Compression.tar sourceDir
            compressFile <- Compression.compress (tarFile |> nonNull)
            encryptedFile <- Encryption.encrypt masterKey id (compressFile |> nonNull)
            let encryptedFile = encryptedFile |> nonNull
            storage.Upload path encryptedFile
            { RemoteBlob.Path = path
              RemoteBlob.Sha256 = Hash.sha256file encryptedFile }
        finally
            IO.deleteAny encryptedFile
            IO.deleteAny compressFile
            IO.deleteAny tarFile

    interface IEntry with

        member _.NextLogFile () =
            let rec nextLogFile() =
                let filename = FS.combinePath logsDir $"step{logNum}.log"
                if IO.exists filename then
                    logNum <- logNum + 1
                    nextLogFile()
                else
                    filename
            nextLogFile()

        member _.StoreOutputs sourceDir entries =
            match IO.copyFiles outputsDir sourceDir entries with
            | Some _ -> OutputState.Stored
            | None -> OutputState.Empty

        member _.StoreLogs entries =
            for entry in entries do
                File.Copy(entry, FS.combinePath logsDir (IO.getFilename entry), true)

        member _.Complete summary =
            if completed then raiseBugError $"Cache entry '{id}' has already been completed"
            completed <- true
            let genFinalSummary() =
                FS.combinePath logsDir "summary.json" |> write summary

            // The local entry is authoritative for this process. Remote publication is an
            // optimization and must not discard a completed execution when the backend is down.
            genFinalSummary()
            let files =
                if useRemote then
                    let manifestFile = FS.combinePath stagingDir remoteManifestFilename
                    let generation = Guid.NewGuid().ToString("N")
                    let workspaceStorage =
                        match storage with
                        | :? Contracts.IWorkspaceStorage as workspace -> Some workspace
                        | _ -> None
                    try
                        // Insights authorizes one artifact filename below the
                        // project/target/hash identity. Keep generations flat so
                        // atomic cache publication works with that storage contract.
                        let outputsFilename = $"outputs-{generation}"
                        let logsFilename = $"logs-{generation}"
                        let outputs =
                            if Directory.Exists outputsDir then
                                Some (uploadBlob outputsDir $"{id}/{outputsFilename}")
                            else
                                None
                        let logs = uploadBlob logsDir $"{id}/{logsFilename}"
                        let summaryDir = FS.combinePath stagingDir "metadata"
                        let metadata =
                            try
                                IO.createDirectory summaryDir
                                File.Copy(FS.combinePath logsDir "summary.json", FS.combinePath summaryDir "summary.json")
                                encodeMetadata summaryDir
                            finally IO.deleteAny summaryDir
                        let manifest : RemoteManifest =
                            { RemoteManifest.Version = 1
                              RemoteManifest.Generation = generation
                              RemoteManifest.Logs = logs
                              RemoteManifest.Outputs = outputs
                              RemoteManifest.Metadata = Some metadata }
                        manifest |> Json.Serialize |> IO.writeTextFile manifestFile
                        match workspaceStorage with
                        | Some workspace ->
                            storage.Upload $"{id}/manifest-{generation}" manifestFile
                            workspace.Commit id generation (summary.Provenance |> Option.map _.ProductionId) summary.IsSuccessful
                        | None -> storage.Upload $"{id}/manifest" manifestFile
                        match workspaceStorage with
                        | Some _ -> [] // The accepted publication tracks its objects independently of build reporting.
                        | None ->
                            [ if outputs.IsSome then yield outputsFilename
                              yield logsFilename
                              yield "manifest" ]
                    with exn ->
                        workspaceStorage |> Option.iter (fun workspace -> workspace.Abort id generation)
                        IO.deleteAny manifestFile
                        Log.Warning(exn, "Remote cache publication failed for {CacheEntryId}; retaining the completed local entry", id)
                        []
                else []

            stagingDir |> setOrigin Origin.Local
            publishDirectory entryDir stagingDir releaseStagingLease
            files

        member _.Dispose() =
            releaseStagingLease ()
            if Directory.Exists stagingDir then IO.deleteAny stagingDir


type Cache(storage: Contracts.IStorage, masterKey: byte[] option, ?allowRemoteWrites: bool, ?onDecryptionFailure: unit -> unit, ?cacheScope: string) =
    let allowRemoteWrites = defaultArg allowRemoteWrites true
    let workspaceStorage = storage :? Contracts.IWorkspaceStorage

    let entryDirectory id =
        let cache = createCache()
        match cacheScope with
        | Some scope -> FS.combinePath cache ("workspace-v2-" + scope + "-" + id)
        | None -> FS.combinePath cache id

    let manifests = System.Collections.Concurrent.ConcurrentDictionary<string, RemoteManifest>()
    let availableOutputs = System.Collections.Concurrent.ConcurrentDictionary<string, bool>()

    let tryRemoteDownload path =
        try storage.TryDownload path
        with exn ->
            Log.Warning(exn, "Remote cache read failed for {BlobPath}; treating it as a cache miss", path)
            None

    let remoteExists path =
        try storage.Exists path
        with exn ->
            Log.Warning(exn, "Remote cache availability check failed for {BlobPath}; treating it as unavailable", path)
            false

    let tryExtractBlob (targetDir: string) (id: string) expectedHash (file: string) =
        let mutable decryptedFile: string option = None
        let mutable decompressedFile: string | null = null
        try
            try
                if not (String.Equals(Hash.sha256file file, expectedHash, StringComparison.OrdinalIgnoreCase)) then
                    Log.Warning("Ignoring remote cache payload for {CacheEntryId} because its digest does not match", id)
                    false
                else
                    decryptedFile <- Encryption.tryDecrypt masterKey id file
                    match decryptedFile with
                    | Some decrypted ->
                        decompressedFile <- Compression.uncompress decrypted
                        Compression.untar targetDir (decompressedFile |> nonNull)
                        true
                    | None ->
                        onDecryptionFailure |> Option.iter (fun report -> report ())
                        false
            with exn ->
                Log.Warning(exn, "Ignoring unreadable remote cache payload for {CacheEntryId}", id)
                false
        finally
            IO.deleteAny decompressedFile
            decryptedFile |> Option.iter IO.deleteAny
            IO.deleteAny file

    let tryDownloadBlob (targetDir: string) (id: string) (blob: RemoteBlob) =
        match tryRemoteDownload blob.Path with
        | Some file -> tryExtractBlob targetDir id blob.Sha256 file
        | _ -> false

    let tryReadMetadata targetDir id (metadata: RemoteMetadata) =
        let temporary = Path.GetTempFileName()
        try
            try
                File.WriteAllBytes(temporary, Convert.FromBase64String(metadata.Data))
                tryExtractBlob targetDir id metadata.Sha256 temporary
            with exn ->
                Log.Warning(exn, "Ignoring unreadable cache metadata for {CacheEntryId}", id)
                false
        finally
            IO.deleteAny temporary

    let tryDownloadLegacy (targetDir: string) (id: string) (name: string) =
        match tryRemoteDownload $"{id}/{name}" with
        | Some file ->
            let mutable decryptedFile: string option = None
            let mutable decompressedFile: string | null = null
            try
                try
                    decryptedFile <- Encryption.tryDecrypt masterKey id file
                    match decryptedFile with
                    | Some decryptedFile ->
                        decompressedFile <- Compression.uncompress decryptedFile
                        Compression.untar targetDir (decompressedFile |> nonNull)
                        true
                    | None ->
                        onDecryptionFailure |> Option.iter (fun report -> report ())
                        false
                with exn ->
                    Log.Warning(exn, "Ignoring unreadable legacy remote cache blob {BlobPath}", $"{id}/{name}")
                    false
            finally
                IO.deleteAny decompressedFile
                IO.deleteAny file
        | _ -> false

    let downloadRemoteManifest (id: string) =
        match tryRemoteDownload $"{id}/manifest" with
        | None -> RemoteManifestResult.Missing
        | Some file ->
            try
                try
                    let manifest = file |> IO.readTextFile |> Json.Deserialize<RemoteManifest>
                    if manifest.Version = 1 && not (String.IsNullOrWhiteSpace manifest.Generation) then
                        RemoteManifestResult.Found manifest
                    else
                        Log.Warning("Ignoring unsupported remote cache manifest for {CacheEntryId}", id)
                        RemoteManifestResult.Invalid
                with exn ->
                    Log.Warning(exn, "Ignoring unreadable remote cache manifest for {CacheEntryId}", id)
                    RemoteManifestResult.Invalid
            finally
                IO.deleteAny file

    let tryReadRemoteManifest id =
        match manifests.TryGetValue(id) with
        | true, manifest -> RemoteManifestResult.Found manifest
        | _ ->
            let result = downloadRemoteManifest id
            match result with
            | RemoteManifestResult.Found manifest -> manifests[id] <- manifest
            | _ -> ()
            result

    let tryLoadLocalRemoteManifest (entryDir: string) =
        let file = FS.combinePath entryDir remoteManifestFilename
        if File.Exists file then
            try file |> IO.readTextFile |> Json.Deserialize<RemoteManifest> |> Some
            with exn ->
                Log.Warning(exn, "Ignoring unreadable local remote cache manifest {ManifestFile}", file)
                None
        else None

    let tryLoadSummary entryDir =
        let logsDir = FS.combinePath entryDir "logs"
        let summaryFile = FS.combinePath logsDir summaryFilename
        try
            let stored = summaryFile |> IO.readTextFile |> Json.Deserialize<StoredTargetSummary>
            let summary =
                { TargetSummary.Provenance = stored.Provenance
                  TargetSummary.Project = stored.Project
                  TargetSummary.Target = stored.Target
                  TargetSummary.Operations =
                    stored.Operations
                    |> List.map (fun stepGroup ->
                        stepGroup
                        |> List.map (fun stepLog -> { stepLog with Log = FS.combinePath logsDir stepLog.Log }))
                  TargetSummary.Outputs = stored.Outputs
                  TargetSummary.IsSuccessful = stored.IsSuccessful
                  TargetSummary.StartedAt = stored.StartedAt
                  TargetSummary.EndedAt = stored.EndedAt
                  TargetSummary.Duration = stored.Duration
                  TargetSummary.Cache = stored.Cache }
            Some summary
        with
            | exn ->
                Log.Error(exn, "Failed to process content {summaryFile}", summaryFile)
                None

    let tryLoadCompleteEntry entryDir =
        let originFile = FS.combinePath entryDir originFilename
        if File.Exists originFile then
            tryLoadSummary entryDir |> Option.map (fun summary -> getOrigin entryDir, summary)
        else
            None

    let downloadEntry (id: string) includeOutputs entryDir =
        let stagingDir = createStagingDirectory entryDir
        let stagingLease =
            try acquireStagingLease stagingDir
            with _ ->
                IO.deleteAny stagingDir
                reraise()
        let mutable leaseReleased = false
        let releaseStagingLease () =
            if not leaseReleased then
                leaseReleased <- true
                stagingLease.Dispose()
                IO.deleteAny (FS.combinePath stagingDir stagingLeaseFilename)
        let stagingLogs = FS.combinePath stagingDir "logs"
        let stagingOutputs = FS.combinePath stagingDir "outputs"
        try
            let manifestResult = tryReadRemoteManifest id
            let downloadedLogs, manifest =
                match manifestResult with
                | RemoteManifestResult.Found manifest ->
                    tryDownloadBlob stagingLogs id manifest.Logs, Some manifest
                | RemoteManifestResult.Missing when not workspaceStorage ->
                    tryDownloadLegacy stagingLogs id "logs", None
                | RemoteManifestResult.Missing -> false, None
                | RemoteManifestResult.Invalid -> false, None

            if not downloadedLogs then
                None
            else
                match tryLoadSummary stagingDir with
                | None -> None
                | Some summary ->
                    let outputsReady =
                        match includeOutputs, summary.Outputs, manifest with
                        | true, OutputState.Stored, Some manifest ->
                            manifest.Outputs
                            |> Option.map (tryDownloadBlob stagingOutputs id)
                            |> Option.defaultValue false
                        | true, OutputState.Stored, None when not workspaceStorage -> tryDownloadLegacy stagingOutputs id "outputs"
                        | true, OutputState.Stored, None -> false
                        | _ -> true

                    if outputsReady then
                        manifest
                        |> Option.iter (fun manifest ->
                            manifest
                            |> Json.Serialize
                            |> IO.writeTextFile (FS.combinePath stagingDir remoteManifestFilename))
                        stagingDir |> setOrigin Origin.Remote
                        releaseStagingLease ()
                        replaceDirectory entryDir stagingDir
                        tryLoadSummary entryDir |> Option.map (fun loaded -> Origin.Remote, loaded)
                    else
                        None
        finally
            releaseStagingLease ()
            if Directory.Exists stagingDir then IO.deleteAny stagingDir

    let tryDownloadSummary id entryDir =
        match tryReadRemoteManifest id with
        | RemoteManifestResult.Found ({ Metadata = Some metadata } as manifest) ->
            let stagingDir = createStagingDirectory entryDir
            use lease = acquireStagingLease stagingDir
            try
                if tryReadMetadata (FS.combinePath stagingDir "logs") id metadata && (tryLoadSummary stagingDir).IsSome then
                    manifest |> Json.Serialize |> IO.writeTextFile (FS.combinePath stagingDir remoteManifestFilename)
                    IO.writeTextFile (FS.combinePath stagingDir "summary-only") ""
                    stagingDir |> setOrigin Origin.Remote
                    lease.Dispose()
                    IO.deleteAny (FS.combinePath stagingDir stagingLeaseFilename)
                    replaceDirectory entryDir stagingDir
                    tryLoadCompleteEntry entryDir
                else None
            finally
                lease.Dispose()
                if Directory.Exists stagingDir then IO.deleteAny stagingDir
        | RemoteManifestResult.Invalid -> None
        | _ -> downloadEntry id false entryDir

    let getSummaryOnly useRemote (id: string) =
        let entryDir = entryDirectory id
        withEntryLock entryDir (fun () ->
            recoverReplacedDirectory entryDir
            match tryLoadCompleteEntry entryDir with
            | Some originSummary ->
                touchOrigin entryDir
                Some originSummary
            | None when useRemote -> tryDownloadSummary id entryDir
            | None -> None)

    let outputExists path =
        if availableOutputs.ContainsKey(path) then true
        elif remoteExists path then
            availableOutputs[path] <- true
            true
        else false

    let canRestore useRemote id (summary: TargetSummary) =
        match summary.Outputs with
        | OutputState.NotManaged
        | OutputState.Empty -> true
        | OutputState.Stored ->
            let entryDir = entryDirectory id
            if Directory.Exists(FS.combinePath entryDir "outputs") then true
            elif useRemote then
                match tryLoadLocalRemoteManifest entryDir with
                | Some manifest ->
                    manifest.Outputs
                    |> Option.map (fun blob -> outputExists blob.Path)
                    |> Option.defaultValue false
                | None ->
                    match tryReadRemoteManifest id with
                    | RemoteManifestResult.Found manifest ->
                        manifest.Outputs
                        |> Option.map (fun blob -> outputExists blob.Path)
                        |> Option.defaultValue false
                    | RemoteManifestResult.Missing when not workspaceStorage -> outputExists $"{id}/outputs"
                    | RemoteManifestResult.Missing -> false
                    | RemoteManifestResult.Invalid -> false
            else false


    interface IOutputPrefetch with
        member _.PrefetchOutputs id =
            let entryDir = entryDirectory id
            withEntryLock entryDir (fun () ->
                recoverReplacedDirectory entryDir
                match tryLoadCompleteEntry entryDir with
                | Some (_, summary) when summary.IsSuccessful && summary.Outputs = OutputState.Stored
                                         && not (Directory.Exists(FS.combinePath entryDir "outputs")) ->
                    // Same validation and atomic replacement as an on-demand restore.
                    downloadEntry id true entryDir |> ignore
                | _ -> ())

    interface ICacheLookup with
        member _.PrepareReads entries =
            availableOutputs.Clear()
            manifests.Clear()
            let pending =
                entries
                |> List.filter (fun id ->
                    let entryDir = entryDirectory id
                    match getSummaryOnly false id with
                    | Some (_, summary) -> summary.Outputs = OutputState.Stored && not (Directory.Exists(FS.combinePath entryDir "outputs"))
                    | None -> true)
            let parallelOptions = System.Threading.Tasks.ParallelOptions(MaxDegreeOfParallelism = 8)
            // Authorize each window just before reading it so large graphs do not
            // spend the signing lifetime on earlier windows.
            for window in pending |> List.chunkBySize 64 do
                match storage with
                | :? Contracts.IBatchStorage as batch -> batch.PrepareReads window
                | _ -> ()
                System.Threading.Tasks.Parallel.ForEach(
                    window,
                    parallelOptions,
                    fun id ->
                        getSummaryOnly true id |> Option.iter (fun (_, summary) ->
                            if summary.IsSuccessful then canRestore true id summary |> ignore)) |> ignore

    interface ICache with
        member _.TryGetSummaryOnly useRemote id = getSummaryOnly useRemote id
        member _.CanRestore useRemote id summary = canRestore useRemote id summary

        member _.TryGetSummary useRemote id =
            let entryDir = entryDirectory id
            withEntryLock entryDir (fun () ->
                recoverReplacedDirectory entryDir
                match tryLoadCompleteEntry entryDir with
                | Some (_, summary) when not (File.Exists(FS.combinePath entryDir "summary-only")) -> Some summary
                | _ when useRemote -> downloadEntry id false entryDir |> Option.map snd
                | _ -> None)

        member _.Restore useRemote id outputs projectDirectory =
            let entryDir = entryDirectory id
            let originSummary =
                withEntryLock entryDir (fun () ->
                    recoverReplacedDirectory entryDir
                    let available =
                        match tryLoadCompleteEntry entryDir with
                        | Some (origin, summary) when summary.Outputs <> OutputState.Stored || Directory.Exists(FS.combinePath entryDir "outputs") ->
                            Some (origin, summary)
                        | _ when useRemote -> downloadEntry id true entryDir
                        | _ -> None

                    match available with
                    | Some (_, summary) when summary.Outputs = OutputState.Stored ->
                        restoreOutputsTransaction (Some (FS.combinePath entryDir "outputs")) outputs projectDirectory
                    | Some (_, summary) when summary.Outputs = OutputState.Empty ->
                        restoreOutputsTransaction None outputs projectDirectory
                    | _ -> ()
                    available)

            originSummary |> Option.map snd

        member _.GetEntry useRemote id : IEntry =
            let entryDir = entryDirectory id
            new NewEntry(entryDir, useRemote && allowRemoteWrites, id, storage, masterKey)
