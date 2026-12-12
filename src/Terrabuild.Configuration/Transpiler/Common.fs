module private Terrabuild.Configuration.Transpiler.Common
open Terrabuild.Lang.AST
open Terrabuild.Configuration.AST
open Helpers
open Errors
open Terrabuild.Expression

let toExtension requireScript (name: string) (block: Block) =
    block
    |> checkAllowedAttributes ["image"; "platform"; "variables"; "script"; "defaults"; "cpus"]
    |> checkAllowedNestedBlocks ["defaults"; "env"]
    |> ignore

    let image = block |> tryFindAttribute "image"
    let platform = block |> tryFindAttribute "platform"
    let variables = block |> tryFindAttribute "variables"
    let script = block |> tryFindAttribute "script"
    let cpus = block |> tryFindAttribute "cpus"
    let defaults =
        block
        |> tryFindBlock "defaults"
        |> Option.map (fun defaults ->
            defaults
            |> checkNoNestedBlocks
            |> ignore

            defaults.Attributes
            |> List.map (fun a -> (a.Name, a.Value))
            |> Map.ofList)

    let env =
        block
        |> tryFindBlock "env"
        |> Option.map (fun envs ->
            envs
            |> checkNoNestedBlocks
            |> ignore

            envs.Attributes
            |> List.map (fun a -> (a.Name, a.Value))
            |> Map.ofList)

    if requireScript && name.StartsWith("@", System.StringComparison.Ordinal) |> not && script.IsNone then
        raiseParseError $"extension '{name}' must declare 'script'"

    { ExtensionBlock.Image = image
      ExtensionBlock.Platform = platform
      ExtensionBlock.Variables = variables
      ExtensionBlock.Script = script
      ExtensionBlock.Cpus = cpus
      ExtensionBlock.Defaults = defaults
      ExtensionBlock.Env = env } 

let toLocals (block: Block) =
    block
    |> checkNoNestedBlocks
    |> ignore

    let variables = block.Attributes
                    |> List.map (fun a -> (a.Name, a.Value))
                    |> Map.ofList
    variables

// Only target depends_on lists accept the .hash selector.
let rec targetDependencies expression =
    let rec reference = function
        | Expr.Located (_, value) -> reference value
        | Expr.Variable name when name.StartsWith("target.", System.StringComparison.Ordinal) ->
            name.Substring("target.".Length)
        | Expr.Function (Function.Item, [Expr.Variable name; Expr.String "hash"])
            when name.StartsWith("target.", System.StringComparison.Ordinal) ->
            name.Substring("target.".Length) + ".hash"
        | Expr.Variable name -> raiseInvalidArg $"Invalid target dependency '{name}'"
        | _ -> raiseInvalidArg "Expected a target reference optionally followed by .hash"
    match expression with
    | Expr.Located (_, value) -> targetDependencies value
    | Expr.List values -> values |> Seq.map reference |> Set.ofSeq
    | _ -> raiseInvalidArg "Array of dependencies expected"
