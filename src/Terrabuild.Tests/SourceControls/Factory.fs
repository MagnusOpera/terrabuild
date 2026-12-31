module Terrabuild.Tests.FactorySourceControls

open System
open System.IO
open Errors
open FsUnit
open NUnit.Framework

let private withTempDirectory action =
    let root = Path.Combine(Path.GetTempPath(), $"terrabuild-source-control-factory-{Guid.NewGuid():N}")
    Directory.CreateDirectory(root) |> ignore

    try
        action root
    finally
        if Directory.Exists(root) then
            Directory.Delete(root, true)

[<TestCase(false)>]
[<TestCase(true)>]
[<NonParallelizable>]
let ``factory rejects workspace outside git repository`` (github: bool) =
    withTempDirectory (fun root ->
        let previousDir = Environment.CurrentDirectory
        let previousAction = Environment.GetEnvironmentVariable("GITHUB_ACTION")
        Environment.CurrentDirectory <- root

        try
            Environment.SetEnvironmentVariable("GITHUB_ACTION", if github then ("run" : string | null) else null)
            try
                SourceControls.Factory.create() |> ignore
                Assert.Fail("Expected TerrabuildException")
            with
            | :? TerrabuildException as ex ->
                ex.Message |> should equal $"Current workspace '{Environment.CurrentDirectory}' is not a git repository"
        finally
            Environment.SetEnvironmentVariable("GITHUB_ACTION", previousAction)
            Environment.CurrentDirectory <- previousDir)
