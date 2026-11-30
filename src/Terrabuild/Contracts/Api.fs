namespace Contracts
open System

type BuildGraphNode = {
    Id: string
    ProjectId: string
    ProjectName: string option
    ProjectDir: string
    Target: string
    Phase: string option
    ProjectHash: string
    TargetHash: string
    Dependencies: string list
    PhaseDependencies: string list
    Transformations: ProvenanceTransformation list
    TargetHashResolved: bool option
    Retryable: bool option
    Artifacts: string
    Build: string
    Batch: string
    Action: string
    Required: bool
    IsBatchNode: bool
}

[<RequireQualifiedAccess>]
type CommitGraph = {
    Repository: string
    Commit: string
    GraphHash: string
    Nodes: BuildGraphNode list
}

type ArtifactUnavailableException(path: string) =
    inherit Exception($"Insights has no finalized artifact for {path}.")

[<RequireQualifiedAccess>]
type ArtifactLocation = {
    Path: string
    Operation: string
    Uri: string
    Provider: string option
    ExpiresAt: DateTime
}

[<RequireQualifiedAccess>]
type ArtifactLookup = {
    Entry: string
    Found: bool
    Locations: ArtifactLocation list
}

[<RequireQualifiedAccess>]
type BuildExecutionAttempt = {
    TaskId: string
    NodeIds: string list
    Attempt: int
    StartedAt: DateTime
    EndedAt: DateTime
    DurationMs: float
    ExitCode: int
    IsSuccessful: bool
}

[<RequireQualifiedAccess>]
type BuildExecutionReport = {
    MaxRetries: int
    Attempts: BuildExecutionAttempt list
}

type IApiClient =
    abstract StartBuild: Unit -> Unit
    abstract UploadBuildGraph: graphHash:string -> environment:string -> nodes:BuildGraphNode list -> Unit
    abstract CompleteBuild: success:bool -> execution:BuildExecutionReport option -> Unit
    abstract AddArtifact: project:string -> projectName:string option -> target:string -> projectHash:string -> targetHash:string  -> files:string list -> success:bool -> startedAt:DateTime -> endedAt:DateTime -> provenance:ProvenanceDeclaration option -> Unit
    abstract UseArtifact: projectHash:string -> hash:string -> productionId:string option -> Unit
    abstract LookupArtifacts: entries:string list -> ArtifactLookup list
    abstract GetUploadLocation: path:string -> Uri * string option
    abstract GetCommitGraph: repository:string -> commit:string -> environment:string -> CommitGraph
