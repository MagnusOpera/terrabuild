module IO
open System.IO
open Microsoft.Extensions.FileSystemGlobbing
open Collections
open System

let chmod permissions (path: string) =
    File.SetUnixFileMode(path, permissions)

let createDirectory (path: string) =
    Directory.CreateDirectory(path) |> ignore

let readTextFile filename =
    filename |> File.ReadAllText

let writeTextFile filename (content: string) =
    File.WriteAllText(filename, content)

let writeTextFileAtomic filename (content: string) =
    let directory =
        match Path.GetDirectoryName(Path.GetFullPath(filename)) with
        | NonNull value -> value
        | Null -> Errors.raiseBugError $"Unable to resolve destination directory for '{filename}'"
    let temporary = Path.Combine(directory, $".{Path.GetFileName(filename)}.{Guid.NewGuid():N}.tmp")
    try
        File.WriteAllText(temporary, content)
        File.Move(temporary, filename, true)
    finally
        if File.Exists(temporary) then File.Delete(temporary)

let appendTextFile filename (content: string) =
    File.AppendAllText(filename, content)

let writeLines filename (lines: string seq) =
    File.WriteAllLines(filename, lines)

let appendLinesFile filename (lines: string seq) =
    File.AppendAllLines(filename, lines)

let getTempFilename () =
    Path.GetTempFileName()

let getFilename (path: string) =
    Path.GetFileName(path)

let exists path =
    Path.Exists(path)

let moveFile source destination =
    File.Move(source, destination, true)

let deleteAny (entry: string | null) =
    match entry with
    | null -> ()
    | FS.File file -> File.Delete(file)
    | FS.Directory directory -> Directory.Delete(directory, true)
    | _ -> ()

let size file =
    FileInfo(file).Length |> int

let enumerateDirs rootDir =
    Directory.EnumerateDirectories(rootDir)
    |> List.ofSeq

let enumerateFiles rootdir =
    Directory.EnumerateFiles(rootdir, "*", SearchOption.AllDirectories)
    |> List.ofSeq

let enumerateFilesBut (matches: string seq) (ignores: string set) rootdir =
    let matcher = Matcher()
    matcher.AddIncludePatterns(matches)
    matcher.AddExcludePatterns(ignores)

    let result =
        matcher.GetResultsInFullPath(rootdir)
        |> List.ofSeq
    result

/// Directory name standing for ".." when an output declared outside its project directory
/// (for example "../../apidefs/api.json") is stored under a cache, staging or backup directory.
/// Without it, joining the relative path would write the file outside that directory.
[<Literal>]
let StoredParentSegment = "__terrabuild_parent__"

/// Segments of a filesystem path. Only platform separators split it: on Unix a backslash is a valid filename character.
let private pathSegments (path: string) =
    path.Split([| Path.DirectorySeparatorChar; Path.AltDirectorySeparatorChar |], StringSplitOptions.RemoveEmptyEntries)

/// Number of leading ".." segments of an output pattern. Patterns accept both '/' and '\' as separators.
let outputParentDepth (output: string) =
    output.Split([| '/'; '\\' |], StringSplitOptions.RemoveEmptyEntries)
    |> Seq.filter (fun segment -> segment <> ".")
    |> Seq.takeWhile (fun segment -> segment = "..")
    |> Seq.length

/// Converts a path relative to a project directory into one that stays under the storage directory.
let toStoredRelativePath (relative: string) =
    let segments = relative |> pathSegments
    if segments |> Array.contains StoredParentSegment then
        Errors.raiseInvalidArg $"Output path '{relative}' uses the reserved directory name '{StoredParentSegment}'"
    segments
    |> Array.map (fun segment -> if segment = ".." then StoredParentSegment else segment)
    |> String.concat (string Path.DirectorySeparatorChar)

/// Converts a stored relative path back to a path relative to the project directory.
/// Parent segments are accepted only as a prefix no deeper than maxParentDepth.
let fromStoredRelativePath (maxParentDepth: int) (stored: string) =
    let segments = stored |> pathSegments
    if segments |> Array.contains ".." then
        Errors.raiseInvalidArg $"Stored output path '{stored}' must not contain '..'"
    let depth = segments |> Seq.takeWhile (fun segment -> segment = StoredParentSegment) |> Seq.length
    if segments |> Seq.skip depth |> Seq.contains StoredParentSegment || depth > maxParentDepth then
        Errors.raiseInvalidArg $"Stored output path '{stored}' escapes the declared outputs"
    segments
    |> Array.map (fun segment -> if segment = StoredParentSegment then ".." else segment)
    |> String.concat (string Path.DirectorySeparatorChar)

let private copyFilesWith (mapRelative: string -> string) (targetDir: string) (baseDir: string) (entries: string list) =
    for entry in entries do
        let relative = FS.relativePath baseDir entry |> mapRelative
        let target = FS.combinePath targetDir relative
        let targetDir = FS.parentDirectory target |> Option.get
        Directory.CreateDirectory targetDir |> ignore
        // File.Copy dereferences links, which breaks launchers that resolve
        // modules relative to their real path (for example node_modules/.bin).
        match FileInfo(target).LinkTarget with
        | NonNull _ -> File.Delete(target)
        | Null -> ()
        match FileInfo(entry).LinkTarget with
        | NonNull linkTarget ->
            File.Delete(target)
            File.CreateSymbolicLink(target, linkTarget) |> ignore
        | Null -> File.Copy(entry, target, true)
    if entries |> List.isEmpty then None
    else Some targetDir

/// Copies project files under targetDir, keeping files declared outside the project under targetDir.
let copyFiles (targetDir: string) (baseDir: string) (entries: string list) =
    copyFilesWith toStoredRelativePath targetDir baseDir entries

/// Copies stored files between storage directories without changing their relative paths.
let copyStoredTree (targetDir: string) (baseDir: string) (entries: string list) =
    copyFilesWith id targetDir baseDir entries

/// Copies files stored by copyFiles back to the project directory targetDir.
let copyStoredFiles (maxParentDepth: int) (targetDir: string) (baseDir: string) (entries: string list) =
    copyFilesWith (fromStoredRelativePath maxParentDepth) targetDir baseDir entries



type Snapshot = {
    TimestampedFiles: Map<string, DateTime>
}
with
    static member Empty = { TimestampedFiles = Map.empty }

    static member (-) (afterOutputs: Snapshot, beforeOutputs: Snapshot) =
        let newOutputs =
            afterOutputs.TimestampedFiles
            |> Seq.choose (fun afterOutput ->
                match beforeOutputs.TimestampedFiles |> Map.tryFind afterOutput.Key with
                | Some prevWriteDate when afterOutput.Value = prevWriteDate -> None
                | _ -> Some afterOutput.Key)
            |> List.ofSeq
        newOutputs

let createSnapshot outputs projectDirectory =
    let enumerateFilesMatch (matches: string seq) rootdir =
        let matcher = Matcher()
        matcher.AddIncludePatterns(matches)

        let result =
            matcher.GetResultsInFullPath(rootdir)
            |> List.ofSeq
        result

    let files =
        enumerateFilesMatch outputs projectDirectory
        |> Seq.map (fun output -> output, System.IO.File.GetLastWriteTimeUtc output)
        |> Map
    { TimestampedFiles = files }

let enumerateOutputFiles (outputs: string seq) projectDirectory =
    let matcher = Matcher()
    matcher.AddIncludePatterns(outputs)
    // Match the snapshot map's distinct, ordered keys without reading unused timestamps.
    matcher.GetResultsInFullPath(projectDirectory)
    |> Array.ofSeq
    |> Array.distinct
    |> Array.sort
    |> Array.toList
