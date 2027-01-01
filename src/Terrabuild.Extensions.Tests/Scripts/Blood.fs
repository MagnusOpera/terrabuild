module Terrabuild.Tests.Scripts.Blood

open System
open FsUnitTyped
open NUnit.Framework
open Terrabuild.ScriptingContracts
open Terrabuild.Tests.Scripts.Helpers

let private invoke project command args =
    let result = invokeResult "@blood" command (localContext command (fixtureDir project)) (Map.ofList args)
    result.Batchable |> shouldEqual false
    result.Operations |> normalizeOps

[<Test>]
let ``blood resolves local dependencies by package name and skips fetched sources`` () =
    let info = invokeDefaults "@blood" (localContext "build" (fixtureDir "blood/app"))
    info.Id |> shouldEqual (Some "app")
    info.DependencyResolution |> shouldEqual (Some DependencyResolution.Scope)
    info.Dependencies |> shouldEqual (set [ "shared"; "test_support" ])
    info.Outputs |> shouldEqual (set [ "bin/" ])

[<Test>]
let ``blood requires a manifest`` () =
    let context = localContext "build" (fixtureDir "go-app")
    let error = Assert.Throws<Errors.TerrabuildException>(Action(fun () -> invokeDefaults "@blood" context |> ignore)) |> nonNull
    error.Message.Contains("requires a package.blood") |> shouldEqual true

[<Test>]
let ``blood builds programs and checks libraries`` () =
    invoke "blood/app" "build" [] |> shouldEqual [ op "blood" "build \"app.main\" -o \"bin/app\"" 0 ]
    invoke "blood-lib" "build" [] |> shouldEqual [ op "blood" "check ." 0 ]
    invoke "blood-lib" "build" [ "entry", str "tools.main"; "output", str "bin/my tool"; "args", str "--release" ]
    |> shouldEqual [ op "blood" "build \"tools.main\" -o \"bin/my tool\" --release" 0 ]

[<Test>]
let ``blood install finds shared locks and skips unlocked packages`` () =
    invoke "blood/app" "install" [ "args", str "--offline" ] |> shouldEqual [ op "blood" "pkg fetch --offline" 0 ]
    invoke "blood-lib" "install" [] |> shouldEqual []
    cacheability "@blood" "install" |> shouldEqual (Some Cacheability.Local)

[<Test>]
let ``blood scopes checks and tests to the member and dispatches uncached commands`` () =
    invoke "blood/app" "check" [] |> shouldEqual [ op "blood" "check ." 0 ]
    invoke "blood/app" "test" [ "args", str "--release" ] |> shouldEqual [ op "blood" "test . --release" 0 ]
    invoke "blood/app" "lint" [ "args", str "--fix" ] |> shouldEqual [ op "blood" "lint --fix" 0 ]
    for command in [ "check"; "test"; "build" ] do
        cacheability "@blood" command |> shouldEqual (Some Cacheability.Remote)
    cacheability "@blood" "lint" |> shouldEqual (Some Cacheability.Never)
