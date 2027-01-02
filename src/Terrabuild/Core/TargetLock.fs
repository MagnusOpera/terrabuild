module TargetLock

open System
open System.IO

type private Lease(streams: FileStream list) =
    interface IDisposable with
        member _.Dispose() =
            streams |> List.iter _.Dispose()

let internal lockFilePath profileDir name =
    let slug =
        name
        |> String.slugify
        |> String.cut 48
        |> function
            | "" -> "lock"
            | value -> value
    let hash = (Hash.sha256 name).Substring(0, 12).ToLowerInvariant()
    FS.combinePath profileDir $"locks/targets/{slug}-{hash}.lock"

let private acquireFile (name: string) (path: string) =
    path
    |> FS.parentDirectory
    |> Option.iter IO.createDirectory

    ExclusiveFileLock.acquire $"target lock '{name}'" path

let internal acquireAt profileDir (names: Set<string>) =
    let mutable leases: FileStream list = []
    try
        for name in names |> Seq.sort do
            let path = lockFilePath profileDir name
            leases <- acquireFile name path :: leases
        new Lease(leases) :> IDisposable
    with _ ->
        leases |> List.iter _.Dispose()
        reraise()

let acquire names =
    acquireAt (Cache.createTerrabuildProfile()) names

let internal clearAt profileDir =
    let lockDir = FS.combinePath profileDir "locks"
    if Directory.Exists(lockDir) then
        for path in Directory.EnumerateFiles(lockDir, "*.lock", SearchOption.AllDirectories) do
            try
                use _lease = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.Delete)
                File.Delete(path)
            with :? IOException ->
                ()

let clear () =
    clearAt (Cache.createTerrabuildProfile())

// Match the Blood scheduler's literal output prefixes. An ancestor needs
// shared access unless it is itself a root of this job (or batch).
let internal acquireOutputsAt profileDir (workspace: string) (outputs: seq<string * Set<string>>) =
    let paths = Collections.Generic.SortedDictionary<string,bool>(StringComparer.Ordinal)
    for project, patterns in outputs do
        for pattern in patterns do
            let mutable current = Path.GetFullPath(project, workspace)
            for part in pattern.Split('/') |> Seq.takeWhile (fun part -> part.IndexOfAny([|'*'; '?'; '['; '{'|]) < 0) do
                if part <> "" then current <- Path.GetFullPath(part, current)
            paths[current] <- true
            while current <> workspace && not (isNull (Path.GetDirectoryName current)) do
                current <- Path.GetDirectoryName current |> nonNull
                if not (paths.ContainsKey current) then paths[current] <- false
    let mutable leases: FileStream list = []
    try
        let dir = FS.combinePath profileDir "locks/outputs"
        if paths.Count > 0 then IO.createDirectory dir
        for KeyValue(path, exclusive) in paths do
            let share = if exclusive then FileShare.None else FileShare.ReadWrite
            let file = FS.combinePath dir (Hash.sha256 path)
            leases <- ExclusiveFileLock.acquireWithShare share $"output '{path}'" file :: leases
        new Lease(leases) :> IDisposable
    with _ ->
        leases |> List.iter _.Dispose()
        reraise()
