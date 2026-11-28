module Terrabuild.Tests.Core.ContainerPlatform

open FsUnitTyped
open NUnit.Framework

[<TestCase("linux/x86_64", "linux/amd64")>]
[<TestCase("linux/aarch64", "linux/arm64")>]
[<TestCase("linux/arm/v7", "linux/arm/v7")>]
[<TestCase("windows/amd64", "windows/amd64")>]
let ``engine platforms are normalized`` value expected =
    ContainerPlatform.normalize value |> shouldEqual (Some expected)

[<TestCase("")>]
[<TestCase("linux")>]
[<TestCase("linux/")>]
[<TestCase("linux/amd64 --privileged")>]
[<TestCase("linux/arm/v7/extra")>]
let ``invalid platform output is rejected`` value =
    ContainerPlatform.normalize value |> shouldEqual None

[<Test>]
let ``engine platform is queried only once per resolver`` () =
    let mutable calls = 0
    let query engine =
        engine |> shouldEqual ConfigOptions.Engine.Docker
        calls <- calls + 1
        Some "linux/x86_64\n"
    let resolve = ContainerPlatform.createResolver ConfigOptions.Engine.Docker None query
    calls |> shouldEqual 0
    resolve () |> shouldEqual (Some "linux/amd64")
    resolve () |> shouldEqual (Some "linux/amd64")
    calls |> shouldEqual 1

[<Test>]
let ``Docker default platform overrides engine architecture`` () =
    let resolve =
        ContainerPlatform.createResolver ConfigOptions.Engine.Docker (Some "linux/arm64") (fun _ -> failwith "must not query engine")
    resolve () |> shouldEqual (Some "linux/arm64")

[<Test>]
let ``Podman reads its engine rather than Docker environment defaults`` () =
    let resolve =
        ContainerPlatform.createResolver ConfigOptions.Engine.Podman (Some "linux/amd64") (fun _ -> Some "linux/arm64")
    resolve () |> shouldEqual (Some "linux/arm64")

[<Test>]
let ``host execution never queries a container engine`` () =
    let resolve =
        ContainerPlatform.createResolver ConfigOptions.Engine.Host None (fun _ -> failwith "must not query engine")
    resolve () |> shouldEqual None

[<Test>]
let ``unavailable engine platform still disables inference`` () =
    let resolve = ContainerPlatform.createResolver ConfigOptions.Engine.Docker None (fun _ -> None)
    resolve () |> shouldEqual None

[<Test>]
let ``invalid Docker override cannot fall back to a different platform`` () =
    let resolve =
        ContainerPlatform.createResolver ConfigOptions.Engine.Docker (Some "bad") (fun _ -> failwith "must not query engine")
    resolve () |> shouldEqual None
