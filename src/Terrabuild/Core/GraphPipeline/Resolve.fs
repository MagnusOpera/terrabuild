module GraphPipeline.Resolve

open Collections
open System.Collections.Generic
open Errors
open Serilog
open System
open GraphDef

/// Cache layout of outputs declared outside the project directory (such as "../../apidefs/api.json").
/// Before layout 2, such outputs were copied outside the cache entry and their entries restore nothing,
/// so targets declaring them get distinct cache keys: pre-layout-2 entries are never restored, and
/// earlier Terrabuild versions never restore entries stored with the new layout.
[<Literal>]
let private ExternalOutputsLayout = "external-outputs-layout:2"

/// Cache-key input for a target's declared outputs. Unchanged for outputs inside the project directory.
let internal outputsCacheInput (outputs: string seq) =
    let sorted = outputs |> Seq.sort |> List.ofSeq
    let outputsHash = sorted |> Hash.sha256strings
    if sorted |> List.exists (fun output -> IO.outputParentDepth output > 0) then
        Hash.sha256strings [ outputsHash; ExternalOutputsLayout ]
    else
        outputsHash

let private resolveCacheability extensionName command script =
    match Extensions.getScriptCacheability command (Some script) with
    | Some cacheability ->
        match cacheability with
        | Terrabuild.ScriptingContracts.Cacheability.Never -> ArtifactMode.None
        | Terrabuild.ScriptingContracts.Cacheability.Local -> ArtifactMode.Workspace
        | Terrabuild.ScriptingContracts.Cacheability.Remote -> ArtifactMode.Managed
        | Terrabuild.ScriptingContracts.Cacheability.External -> ArtifactMode.External
    | _ -> raiseInvalidArg $"Failed to get cacheability for command {extensionName} {command}"

let internal resolveTargetOperationsWithPlatform
    (defaultContainerPlatform: unit -> string option)
    (options: ConfigOptions.Options)
    (projectConfig: Configuration.Project)
    (targetConfig: Configuration.Target)
    (contextHash: string)
    (batchContext: Terrabuild.ScriptingContracts.BatchContext option) =
    let operations = ResizeArray<ContaineredShellOperation>()
    let transformations = ResizeArray<Contracts.ProvenanceTransformation>()
    let mutable cacheability = ArtifactMode.Managed
    let mutable batchable = true
    let hostPlatform = hostCachePlatform ()

    for index, step in targetConfig.Steps |> List.indexed do
        let optContext =
            { Terrabuild.ScriptingContracts.ActionContext.Debug = options.Debug
              Terrabuild.ScriptingContracts.ActionContext.CI = options.Run.IsSome
              Terrabuild.ScriptingContracts.ActionContext.Command = step.Command
              Terrabuild.ScriptingContracts.ActionContext.Hash = contextHash
              Terrabuild.ScriptingContracts.ActionContext.Directory = projectConfig.Directory
              Terrabuild.ScriptingContracts.ActionContext.Batch = batchContext }

        let parameters =
            match step.Context with
            | Terrabuild.Expression.Value.Map map ->
                map
                |> Map.add "context" (Terrabuild.Expression.Value.Object optContext)
                |> Terrabuild.Expression.Value.Map
            | _ -> raiseBugError "Failed to get context (internal error)"

        cacheability <- resolveCacheability step.Extension step.Command step.Script

        let executionResult =
            match Extensions.invokeScriptMethod<Terrabuild.ScriptingContracts.CommandResult> optContext.Command parameters (Some step.Script) with
            | Extensions.InvocationResult.Success executionRequest -> executionRequest
            | Extensions.InvocationResult.ErrorTarget ex -> forwardError($"{contextHash}: Failed to get shell operation (extension error)", ex)
            | _ -> raiseInvalidArg $"{contextHash}: Failed to get shell operation (extension error)"

        transformations.Add {
            NodeId = projectConfig.Id; Step = $"{index}:{step.Extension}:{step.Command}"
            Entrypoint = step.Script.ResolveCommandMethod(step.Command) |> Option.defaultValue step.Command
            Preservation = executionResult.PreserveProvenance; Origin = step.Script.ProvenanceOrigin
            ScriptIdentity = step.Script.Identity; ContractFingerprint = step.Script.ContractFingerprint }

        let platform =
            match options.Engine, step.Image, step.Platform, executionResult.PlatformSensitivity with
            | (ConfigOptions.Engine.Docker | ConfigOptions.Engine.Podman), Some _, None, sensitivity
                when sensitivity <> Some Terrabuild.ScriptingContracts.PlatformSensitivity.Portable ->
                    defaultContainerPlatform ()
            | _ -> step.Platform
        let cachePlatform =
            resolveOperationPlatform hostPlatform options.Engine step.Image platform executionResult.PlatformSensitivity
        for shellOperation in executionResult.Operations do
            operations.Add {
                ContaineredShellOperation.Image = step.Image
                ContaineredShellOperation.Platform = platform
                ContaineredShellOperation.CachePlatform = cachePlatform
                ContaineredShellOperation.Cpus = step.Cpus
                ContaineredShellOperation.Variables = step.ContainerVariables
                ContaineredShellOperation.Envs = step.Envs
                ContaineredShellOperation.MetaCommand = $"{step.Extension} {step.Command}"
                ContaineredShellOperation.Command = shellOperation.Command
                ContaineredShellOperation.Arguments = shellOperation.Arguments |> String.normalizeShellArgs
                ContaineredShellOperation.ErrorLevel = shellOperation.ErrorLevel }

        batchable <- batchable && executionResult.Batchable

    let plan: Contracts.ProvenancePlan = { Transformations = List.ofSeq transformations }
    cacheability, batchable, operations |> List.ofSeq, plan

let internal resolveTargetOperations (options: ConfigOptions.Options) projectConfig targetConfig contextHash batchContext =
    resolveTargetOperationsWithPlatform (ContainerPlatform.resolver options.Engine) options projectConfig targetConfig contextHash batchContext

let internal resolveWithPlatform defaultContainerPlatform (options: ConfigOptions.Options) (configuration: Configuration.Workspace) (fullGraph: Graph) (graph: Graph) =
    let allNodes = Dictionary<string, Node>()
    let processedNodes = Dictionary<string, bool>()

    let rec resolveNode nodeId =
        let sourceNode = fullGraph.Nodes[nodeId]
        let projectConfig = configuration.Projects[sourceNode.ProjectId]
        let targetConfig = projectConfig.Targets[sourceNode.Target]

        let processNode () =
            // Phase barriers constrain execution only. Following them here can create false cycles.
            let contentDependencies = hashDependencies sourceNode
            for childId in contentDependencies do
                resolveNode childId

            let cachable, batchable, ops, declaration =
                resolveTargetOperationsWithPlatform defaultContainerPlatform options projectConfig targetConfig projectConfig.Hash None

            let canReuseCache =
                List.forall operationHasKnownPlatform ops
                && (contentDependencies |> Seq.forall (fun childId -> allNodes[childId].CanReuseCache))
            let opsCmds = ops |> List.map operationCacheInput
            let outputsHash = outputsCacheInput targetConfig.Outputs
            // Opted-in targets get an environment-specific cache key even when the
            // sensitive values do not reach the resolved operations.
            let environmentInputs =
                if targetConfig.EnvironmentSensitive = Some true then
                    targetConfig.EvaluationInputs
                    |> environmentSensitiveInputs
                    |> List.collect (fun input -> [ input.Name; input.ValueHash ])
                else
                    []
            let targetContent =
                opsCmds @ [
                    yield projectConfig.Hash
                    yield targetConfig.Hash
                    yield outputsHash
                    yield!
                        contentDependencies
                        |> Seq.map (fun childId -> allNodes[childId].TargetHash)
                    yield! environmentInputs
                ]
            let targetHash = targetContent |> Hash.sha256strings

            let cache = targetConfig.Cache |> Option.defaultValue cachable
            let retryable =
                targetConfig.Retryable
                |> Option.defaultWith (fun () ->
                    targetConfig.Steps
                    |> List.forall (fun step -> Extensions.isScriptCommandIdempotent step.Command step.Script))
            let targetOutput =
                if cache = ArtifactMode.None then Set.empty
                else targetConfig.Outputs
            let targetClusterHash =
                if batchable then Some targetConfig.ClusterHash
                else None

            let node =
                { sourceNode with
                    Provenance = Some {
                        declaration with
                            Transformations = declaration.Transformations |> List.map (fun item -> { item with NodeId = sourceNode.Id }) }
                    HashOnly = sourceNode.HashOnly |> Map.map (fun id _ -> allNodes[id].TargetHash)
                    Operations = ops
                    Artifacts = cache
                    DeclaredOutputs = targetConfig.Outputs
                    Outputs = targetOutput
                    ClusterHash = targetClusterHash
                    CanReuseCache = canReuseCache
                    Retryable = Some retryable
                    TargetHash = targetHash }

            if allNodes.TryAdd(nodeId, node) |> not then raiseBugError "Unexpected graph resolving race"

        if processedNodes.TryAdd(nodeId, true) then processNode ()

    graph.Nodes
    |> Map.keys
    |> Seq.iter resolveNode

    let resolved = allNodes |> Map.ofDict
    let selected =
        if resolved.Count = graph.Nodes.Count then resolved
        else graph.Nodes |> Map.map (fun id _ -> resolved[id])
    { graph with Graph.Nodes = selected }, resolved

let internal buildWithPlatform platform options configuration fullGraph graph =
    resolveWithPlatform platform options configuration fullGraph graph |> fst

let build (options: ConfigOptions.Options) configuration fullGraph graph =
    buildWithPlatform (ContainerPlatform.resolver options.Engine) options configuration fullGraph graph
