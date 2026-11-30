module Terrabuild.Configuration.Tests.Workspace
open System.IO
open NUnit.Framework
open FsUnit
open FsUnitTyped

open Terrabuild.Configuration.AST
open Terrabuild.Configuration.AST.Workspace
open Terrabuild.Expression


[<Test>]
let parseWorkspace() =
    let expectedWorkspace =
        let targetBuild = 
            { TargetBlock.DependsOn = Set [ "install"; "^build" ] |> Some
              TargetBlock.Build = None
              TargetBlock.Cache = None
              TargetBlock.Retryable = None
              TargetBlock.Batch = None
              TargetBlock.Phase = None
              TargetBlock.Lock = None
              TargetBlock.EnvironmentSensitive = Expr.Bool true |> Some
              TargetBlock.Outputs = Expr.EmptyList |> Some }
        let targetDist =
            { TargetBlock.DependsOn = Set [ "build" ] |> Some
              TargetBlock.Build = "auto" |> Expr.Enum |> Some
              TargetBlock.Cache = "none" |> Expr.Enum |> Some
              TargetBlock.Retryable = None
              TargetBlock.Batch = "single" |> Expr.Enum |> Some
              TargetBlock.Phase = None
              TargetBlock.Lock = None
              TargetBlock.EnvironmentSensitive = None
              TargetBlock.Outputs = None }
        let targetDummy =
            { TargetBlock.DependsOn = None
              TargetBlock.Build = None
              TargetBlock.Cache = None
              TargetBlock.Retryable = None
              TargetBlock.Batch = None
              TargetBlock.Phase = None
              TargetBlock.Lock = None
              TargetBlock.EnvironmentSensitive = None
              TargetBlock.Outputs = None }

        let extDotnet =
            { Image = Some (Expr.String "mcr.microsoft.com/dotnet/sdk:8.0.101")
              Platform = None
              Cpus = None
              Variables = None
              Script = Some (Expr.String "scripts/dotnet.fss")
              Defaults = Map [ "configuration", Expr.Variable "local.configuration" ] |> Some
              Env = None }
        let extDocker =
            { Image = None
              Platform = None
              Cpus = None
              Variables = None
              Script = Some (Expr.String "scripts/docker.fss")
              Defaults = None
              Env = None }
        let extNpm =
            { Image = Some (Expr.String "node:20")
              Platform = None
              Cpus = None
              Variables = None
              Script = "scripts/npm.fss" |> Expr.String |> Some
              Defaults = None
              Env = Map [ "CI", Expr.String "true" ] |> Some }

        { WorkspaceFile.Workspace = { Id = "d7528db2-83e0-4164-8c8e-1e0d6d6357ca" |> Some
                                      Ignores = [ "**/node_modules" ] |> Set |> Some
                                      Deny = [ ".git" ] |> Set |> Some
                                      Version = None
                                      Engine = "docker" |> Some
                                      Configuration = "local" |> Some 
                                      Environment = "dev" |> Some  }
          WorkspaceFile.Targets = Map [ "build", targetBuild
                                        "dist", targetDist
                                        "dummy", targetDummy ]
          WorkspaceFile.Phases = Map.empty
          WorkspaceFile.Variables = Map [ "infra_env", Expr.String "dev" |> Some ]
          WorkspaceFile.Locals = Map.empty
          WorkspaceFile.Extensions = Map [ "dotnet", extDotnet
                                           "docker", extDocker
                                           "npmext", extNpm ] }


    let content = File.ReadAllText("TestFiles/Success_WORKSPACE")
    let workspace = Terrabuild.Configuration.FrontEnd.Workspace.parse content

    workspace
    |> should equal expectedWorkspace

[<Test>]
let parseWorkspace2() =
    let expectedWorkspace =
        let targetBuild = 
            { TargetBlock.DependsOn = Set [ "^build" ] |> Some
              TargetBlock.Build = None
              TargetBlock.Cache = None
              TargetBlock.Retryable = None
              TargetBlock.Batch = None
              TargetBlock.Phase = None
              TargetBlock.Lock = None
              TargetBlock.EnvironmentSensitive = None
              TargetBlock.Outputs = [ Expr.String "toto" ] |> Expr.List |> Some }
        let targetDist =
            { TargetBlock.DependsOn = Set [ "build" ] |> Some
              TargetBlock.Build = None
              TargetBlock.Cache = None
              TargetBlock.Retryable = None
              TargetBlock.Batch = None
              TargetBlock.Phase = None
              TargetBlock.Lock = None
              TargetBlock.EnvironmentSensitive = None
              TargetBlock.Outputs = None }
        let targetDummy =
            { TargetBlock.DependsOn = None
              TargetBlock.Build = None
              TargetBlock.Cache = None
              TargetBlock.Retryable = None
              TargetBlock.Batch = None
              TargetBlock.Phase = None
              TargetBlock.Lock = None
              TargetBlock.EnvironmentSensitive = None
              TargetBlock.Outputs = None }

        let extDotnet =
            { Image = Expr.String "mcr.microsoft.com/dotnet/sdk:8.0.101" |> Some
              Platform = None
              Cpus = None
              Variables = None
              Script = Some (Expr.String "scripts/dotnet.fss")
              Defaults = Map [ "configuration1", Expr.Function (Function.Item, [Expr.Variable "var.map"; Expr.String "toto"])
                               "configuration2", Expr.Function (Function.Item, [Expr.Variable "var.map"; Expr.String "titi"])
                               "configuration3", Expr.Function (Function.Replace, [Expr.String "toto titi"; Expr.String "toto"; Expr.String "titi"]) ] |> Some
              Env = None }
        let extDocker =
            { Image = None
              Platform = None
              Cpus = None
              Variables = None
              Script = Some (Expr.String "scripts/docker.fss")
              Defaults = None
              Env =  None }

        { WorkspaceFile.Workspace =
            { Id = None
              Ignores = None
              Deny = None
              Version = None
              Engine = None
              Configuration = None
              Environment = None }
          WorkspaceFile.Targets = Map [ "build", targetBuild
                                        "dist", targetDist
                                        "dummy", targetDummy ]
          WorkspaceFile.Phases = Map.empty
          WorkspaceFile.Variables = Map.empty
          WorkspaceFile.Locals = Map.empty
          WorkspaceFile.Extensions = Map [ "dotnet", extDotnet
                                           "docker", extDocker ] }


    let content = File.ReadAllText("TestFiles/Success_WORKSPACE2")
    let workspace = Terrabuild.Configuration.FrontEnd.Workspace.parse content

    workspace
    |> should equal expectedWorkspace


[<Test>]
let unexpectedAttributeIsError() =
    let content = File.ReadAllText("TestFiles/Error_UnexpectedAttribute")
    (fun () -> Terrabuild.Configuration.FrontEnd.Workspace.parse content |> ignore) |> should (throwWithMessage "unexpected attribute 'tagada'") typeof<Errors.TerrabuildException>

[<Test>]
let ``phases and target phase references are parsed`` () =
    let workspace =
        Terrabuild.Configuration.FrontEnd.Workspace.parse """
phase toolchains {}
phase application {
  depends_on = [ phase.toolchains ]
}
target build {
  phase = phase.application
}
"""

    workspace.Phases
    |> should equal (Map [ "toolchains", { PhaseBlock.DependsOn = Set.empty }
                           "application", { PhaseBlock.DependsOn = Set [ "toolchains" ] } ])
    workspace.Targets["build"].Phase |> shouldEqual (Some (Expr.Variable "phase.application"))

[<Test>]
let ``duplicate phase declaration is rejected`` () =
    (fun () ->
        Terrabuild.Configuration.FrontEnd.Workspace.parse """
phase build {}
phase build {}
"""
        |> ignore)
    |> should (throwWithMessage "duplicated phase 'build'") typeof<Errors.TerrabuildException>

[<Test>]
let unexpectedBlockIsError() =
    let content = File.ReadAllText("TestFiles/Error_UnexpectedBlock")
    (fun () -> Terrabuild.Configuration.FrontEnd.Workspace.parse content |> ignore) |> should (throwWithMessage "unexpected block 'tagada'") typeof<Errors.TerrabuildException>

[<Test>]
let unexpectedNestedBlockIsError() =
    let content = File.ReadAllText("TestFiles/Error_UnexpectedNestedBlock")
    (fun () -> Terrabuild.Configuration.FrontEnd.Workspace.parse content |> ignore) |> should (throwWithMessage "unexpected nested block 'toto'") typeof<Errors.TerrabuildException>

[<Test>]
let duplicatedExtensionIsError() =
    let content = File.ReadAllText("TestFiles/Error_DuplicatedExtension")
    (fun () -> Terrabuild.Configuration.FrontEnd.Workspace.parse content |> ignore) |> should (throwWithMessage "duplicated extension '@dotnet'") typeof<Errors.TerrabuildException>

[<Test>]
let workspaceExtensionIdentifierPreservesAtPrefix() =
    let content =
        """
workspace {}
extension @pnpm {}
"""

    let workspace = Terrabuild.Configuration.FrontEnd.Workspace.parse content

    workspace.Extensions |> Map.containsKey "@pnpm" |> should equal true

[<Test>]
let duplicatedTargetIsError() =
    let content = File.ReadAllText("TestFiles/Error_Workspace_DuplicatedTarget")
    (fun () -> Terrabuild.Configuration.FrontEnd.Workspace.parse content |> ignore) |> should (throwWithMessage "duplicated target 'build'") typeof<Errors.TerrabuildException>

[<Test>]
let duplicatedLocalIsError() =
    let content = File.ReadAllText("TestFiles/Error_DuplicatedLocal")
    (fun () -> Terrabuild.Configuration.FrontEnd.Workspace.parse content |> ignore) |> should (throwWithMessage "duplicated local 'app_name'") typeof<Errors.TerrabuildException>

[<Test>]
let duplicatedVariableIsError() =
    let content = File.ReadAllText("TestFiles/Error_Workspace_DuplicatedVariable")
    (fun () -> Terrabuild.Configuration.FrontEnd.Workspace.parse content |> ignore) |> should (throwWithMessage "duplicated variable 'configuration'") typeof<Errors.TerrabuildException>

[<Test>]
let customExtensionWithoutScriptIsError() =
    let content =
        """
workspace {}
extension dotnet {}
"""
    (fun () -> Terrabuild.Configuration.FrontEnd.Workspace.parse content |> ignore)
    |> should (throwWithMessage "extension 'dotnet' must declare 'script'") typeof<Errors.TerrabuildException>
