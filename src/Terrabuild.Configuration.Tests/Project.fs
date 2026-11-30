module Terrabuild.Configuration.Tests.Project

open System.IO
open NUnit.Framework
open FsUnit
open FsUnitTyped

open Terrabuild.Configuration.AST
open Terrabuild.Configuration.AST.Project

open Terrabuild.Expression

[<Test>]
let ``project targets can reference or opt out of phases`` () =
    let project =
        Terrabuild.Configuration.FrontEnd.Project.parse """
project app {}
target build { phase = phase.application }
target test { phase = nothing }
"""

    project.Targets["build"].Phase |> shouldEqual (Some (Expr.Variable "phase.application"))
    project.Targets["test"].Phase |> shouldEqual (Some Expr.Nothing)

[<Test>]
let ``projects cannot declare phases`` () =
    (fun () -> Terrabuild.Configuration.FrontEnd.Project.parse "phase application {}" |> ignore)
    |> should (throwWithMessage "unexpected block 'phase'") typeof<Errors.TerrabuildException>

[<Test>]
let parseProject() =
    let expectedProject =
        let project =
            { ProjectBlock.Type = Some "@dotnet"
              ProjectBlock.Name = Some "id"
              ProjectBlock.Initializers = Set [ "@dotnet" ]
              ProjectBlock.DependsOn = None
              ProjectBlock.Outputs = Expr.List [ Expr.String "dist" ] |> Some
              ProjectBlock.Ignores = None
              ProjectBlock.Includes = None
              ProjectBlock.Labels = Set [ "app"; "dotnet" ]
              ProjectBlock.Environments = Expr.List [ Expr.String "dev"] |> Some }

        let extDotnet =
            { Image = None
              Platform = None
              Cpus = Expr.Number 2 |> Some
              Variables = None
              Script = None
              Defaults = Map [ "configuration", Expr.Variable "var.configuration" ] |> Some
              Env = None }        
        let extDocker =
            { Image = None
              Platform = None
              Cpus = None
              Variables = Expr.List [ Expr.String "ARM_TENANT_ID" ] |> Some
              Script = None
              Defaults = Map [ "configuration", Expr.Variable "local.configuration"
                               "image", Expr.String "ghcr.io/magnusopera/dotnet-app" ] |> Some
              Env = None }
        let extDummy =
            { Image = None
              Platform = None
              Cpus = None
              Variables = None
              Script = "dummy.fss" |> Expr.String |> Some
              Defaults = None
              Env = Map [ "DUMMY_VAR", Expr.String "tagada" ] |> Some }

        let targetBuild = 
            { TargetBlock.DependsOn = Set [ "dist" ] |> Some
              TargetBlock.Build = None
              TargetBlock.Outputs = None
              TargetBlock.Cache = None
              TargetBlock.Retryable = None
              TargetBlock.Batch = Expr.Enum "partition" |> Some
              TargetBlock.Phase = None
              TargetBlock.Lock = Expr.String "nuget-tools" |> Some
              TargetBlock.EnvironmentSensitive = Expr.Bool true |> Some
              TargetBlock.Steps = [ { Extension = "@dotnet"; Command = "build"; Parameters = Map.empty } ] }
        let targetDist =
            { TargetBlock.DependsOn = None
              TargetBlock.Build = None
              TargetBlock.Outputs = None
              TargetBlock.Cache = None
              TargetBlock.Retryable = None
              TargetBlock.Batch = None
              TargetBlock.Phase = None
              TargetBlock.Lock = None
              TargetBlock.EnvironmentSensitive = None
              TargetBlock.Steps = [ { Extension = "@dotnet"; Command = "build"; Parameters = Map.empty }
                                    { Extension = "@dotnet"; Command = "publish"; Parameters = Map.empty } ] }
        let targetDocker =
            { TargetBlock.DependsOn = None
              TargetBlock.Build = "auto" |> Expr.Enum |> Some
              TargetBlock.Outputs = None
              TargetBlock.Cache = "remote" |> Expr.Enum |> Some
              TargetBlock.Retryable = None
              TargetBlock.Batch = None
              TargetBlock.Phase = None
              TargetBlock.Lock = None
              TargetBlock.EnvironmentSensitive = None
              TargetBlock.Steps = [ { Extension = "@shell"; Command = "echo"
                                      Parameters = Map [ "arguments", Expr.Function (Function.Trim,
                                                                                     [ Expr.Function (Function.Plus,
                                                                                                      [ Expr.String "building project1 "
                                                                                                        Expr.Variable "local.configuration" ]) ]) ] }
                                    { Extension = "@docker"; Command = "build"
                                      Parameters = Map [ "arguments", Expr.Map (Map [ "config", Expr.String "Release"
                                                                                      "my_variable", Expr.Number 42 ]) ] }
                                    { Extension = "@npm"; Command = "version"
                                      Parameters = Map [ "arguments", Expr.Variable "local.npm_version"
                                                         "version", Expr.String "1.0.0" ] } ] }

        { ProjectFile.Extensions = Map [ "@dotnet", extDotnet
                                         "@docker", extDocker
                                         "dummy", extDummy ]
          ProjectFile.Project = project
          ProjectFile.Targets = Map [ "build", targetBuild
                                      "dist", targetDist
                                      "docker", targetDocker ]
          ProjectFile.Locals = Map.empty }

    let content = File.ReadAllText("TestFiles/Success_PROJECT")
    let project = Terrabuild.Configuration.FrontEnd.Project.parse content

    project
    |> should equal expectedProject
    
[<Test>]
let parseProject2() =
    let expectedProject =
        let project =
            { ProjectBlock.Type = Some "@dotnet"
              ProjectBlock.Name = None
              ProjectBlock.Initializers = Set [ "@dotnet" ]
              ProjectBlock.DependsOn = None
              ProjectBlock.Outputs = None
              ProjectBlock.Ignores = None
              ProjectBlock.Includes = None
              ProjectBlock.Labels = Set.empty
              ProjectBlock.Environments = None }

        let extDotnet =
            { Image = None
              Platform = None
              Cpus = None
              Variables = None
              Script = None
              Defaults = None
              Env = None }        

        let buildTarget = 
            { TargetBlock.Build = "always" |> Expr.Enum |> Some
              TargetBlock.Outputs = Expr.List [ Expr.Function (Function.Format,
                                                               [ Expr.String "{0}{1}"
                                                                 Expr.Variable "local.wildcard"
                                                                 Expr.String ".dll" ])] |> Some
              TargetBlock.DependsOn = None
              TargetBlock.Cache = None
              TargetBlock.Retryable = None
              TargetBlock.Batch = None
              TargetBlock.Phase = None
              TargetBlock.Lock = None
              TargetBlock.EnvironmentSensitive = None
              TargetBlock.Steps = [ { Extension = "@dotnet"; Command = "build"; Parameters = Map.empty } ] }

        let locals = 
            Map [ "app_name", Expr.Function (Function.Plus, 
                                             [ Expr.String "terrabuild"
                                               Expr.Variable "local.terrabuild_project" ]) ]

        { ProjectFile.Extensions = Map [ "@dotnet", extDotnet ]
          ProjectFile.Project = project
          ProjectFile.Targets = Map [ "build", buildTarget ]
          ProjectFile.Locals = locals }

    let content = File.ReadAllText("TestFiles/Success_PROJECT2")
    let project = Terrabuild.Configuration.FrontEnd.Project.parse content

    project
    |> should equal expectedProject



[<Test>]
let unexpectedAttributeIsError() =
    let content = File.ReadAllText("TestFiles/Error_UnexpectedAttribute")
    (fun () -> Terrabuild.Configuration.FrontEnd.Project.parse content |> ignore) |> should (throwWithMessage "unexpected attribute 'tagada'") typeof<Errors.TerrabuildException>

[<Test>]
let unexpectedBlockIsError() =
    let content = File.ReadAllText("TestFiles/Error_UnexpectedBlock")
    (fun () -> Terrabuild.Configuration.FrontEnd.Project.parse content |> ignore) |> should (throwWithMessage "unexpected block 'tagada'") typeof<Errors.TerrabuildException>

[<Test>]
let unexpectedNestedBlockIsError() =
    let content = File.ReadAllText("TestFiles/Error_UnexpectedNestedBlock")
    (fun () -> Terrabuild.Configuration.FrontEnd.Project.parse content |> ignore) |> should (throwWithMessage "unexpected nested block 'toto'") typeof<Errors.TerrabuildException>

[<Test>]
let duplicatedExtensionIsError() =
    let content = File.ReadAllText("TestFiles/Error_DuplicatedExtension")
    (fun () -> Terrabuild.Configuration.FrontEnd.Project.parse content |> ignore) |> should (throwWithMessage "duplicated extension '@dotnet'") typeof<Errors.TerrabuildException>

[<Test>]
let duplicatedTargetIsError() =
    let content = File.ReadAllText("TestFiles/Error_Project_DuplicatedTarget")
    (fun () -> Terrabuild.Configuration.FrontEnd.Project.parse content |> ignore) |> should (throwWithMessage "duplicated target 'build'") typeof<Errors.TerrabuildException>

[<Test>]
let duplicatedLocalIsError() =
    let content = File.ReadAllText("TestFiles/Error_DuplicatedLocal")
    (fun () -> Terrabuild.Configuration.FrontEnd.Project.parse content |> ignore) |> should (throwWithMessage "duplicated local 'app_name'") typeof<Errors.TerrabuildException>

[<Test>]
let customExtensionCanInheritWorkspaceScript() =
    let content =
        """
project {}
extension dummy {}
"""
    let project = Terrabuild.Configuration.FrontEnd.Project.parse content

    project.Extensions["dummy"].Script |> shouldEqual None
