module Terrabuild.Tests.Errors

open System
open Errors
open FsUnitTyped
open NUnit.Framework

[<Test>]
let ``context preserves the cause and reporting policy through generic wrappers`` () =
    for area in [ ErrorArea.Parse; ErrorArea.Type; ErrorArea.Symbol; ErrorArea.InvalidArg; ErrorArea.External; ErrorArea.Script; ErrorArea.Auth; ErrorArea.Api; ErrorArea.Bug ] do
        let cause = TerrabuildException("Original failure", area)
        let generic = Exception("Invocation failed", cause)
        let error = Assert.Throws<TerrabuildException>(fun () -> forwardError("Configuration failed", generic)) |> nonNull
        getErrorArea error |> shouldEqual area
        shouldReport error |> shouldEqual (area = ErrorArea.Api || area = ErrorArea.Bug)
        obj.ReferenceEquals(error.InnerException, generic) |> shouldEqual true

[<Test>]
let ``unexpected exceptions remain bugs when context is added`` () =
    let cause = InvalidOperationException("Unexpected state")
    let error = Assert.Throws<TerrabuildException>(fun () -> forwardError("Configuration failed", cause)) |> nonNull
    getErrorArea error |> shouldEqual ErrorArea.Bug
    shouldReport error |> shouldEqual true

[<Test>]
let ``environment failures stay local unless explicitly classified as API failures or bugs`` () =
    for cause in [ IO.IOException("Disk full") :> Exception; UnauthorizedAccessException("Access denied"); OperationCanceledException() ] do
        shouldReport cause |> shouldEqual false
        let error = Assert.Throws<TerrabuildException>(fun () -> forwardError("Operation failed", cause)) |> nonNull
        shouldReport error |> shouldEqual false
        for area in [ ErrorArea.Api; ErrorArea.Bug ] do
            shouldReport (TerrabuildException("Failure", area, cause)) |> shouldEqual true
