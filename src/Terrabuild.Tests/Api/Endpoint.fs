module Terrabuild.Tests.Api.Endpoint

open FsUnitTyped
open NUnit.Framework

[<TestCase(System.Net.HttpStatusCode.InternalServerError, true)>]
[<TestCase(System.Net.HttpStatusCode.ServiceUnavailable, true)>]
[<TestCase(System.Net.HttpStatusCode.Unauthorized, false)>]
[<TestCase(System.Net.HttpStatusCode.Forbidden, false)>]
let ``API failures are reported while denied access stays local`` status shouldReport =
    use document = System.Text.Json.JsonDocument.Parse("{\"title\":\"Request failed\"}")
    let error =
        Assert.Throws<Errors.TerrabuildException>(fun () -> Insights.fail status document.RootElement)
        |> nonNull
    Errors.shouldReport error |> shouldEqual shouldReport

[<Test>]
let ``API defaults to the Insights production endpoint`` () =
    Api.Endpoint.resolve None
    |> string
    |> shouldEqual "https://api.magnusopera.io/terrabuild"

[<Test>]
let ``API endpoint override selects a custom deployment`` () =
    Api.Endpoint.resolve (Some "https://api.custom.example/terrabuild")
    |> string
    |> shouldEqual "https://api.custom.example/terrabuild"
