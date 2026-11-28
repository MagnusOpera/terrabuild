module ContainerPlatform

open System
open System.Diagnostics
open System.Text.RegularExpressions
open Serilog

let internal normalize (value: string) =
    let parts = value.Trim().ToLowerInvariant().Split('/')
    if parts.Length < 2 || parts.Length > 3 then None
    else
        let architecture =
            match parts[1] with
            | "x86_64" | "x64" -> "amd64"
            | "aarch64" -> "arm64"
            | architecture -> architecture
        let normalized = Array.copy parts
        normalized[1] <- architecture
        if normalized |> Array.forall (fun part -> Regex.IsMatch(part, "^[a-z0-9][a-z0-9_.-]*$")) then
            Some (String.concat "/" normalized)
        else None

let private query engine =
    let command, arguments =
        match engine with
        | ConfigOptions.Engine.Docker -> "docker", [ "version"; "--format"; "{{.Server.Os}}/{{.Server.Arch}}" ]
        | ConfigOptions.Engine.Podman -> "podman", [ "info"; "--format"; "{{.Host.OS}}/{{.Host.Arch}}" ]
        | ConfigOptions.Engine.Host -> invalidArg "engine" "Host execution has no container platform"
    try
        use proc = new Process()
        proc.StartInfo <- ProcessStartInfo(command, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false)
        arguments |> List.iter proc.StartInfo.ArgumentList.Add
        proc.Start() |> ignore
        let stdout = proc.StandardOutput.ReadToEndAsync()
        let stderr = proc.StandardError.ReadToEndAsync()
        if not (proc.WaitForExit(10000)) then
            proc.Kill(true)
            proc.WaitForExit()
            None
        else
            let output = stdout.GetAwaiter().GetResult()
            stderr.GetAwaiter().GetResult() |> ignore
            if proc.ExitCode = 0 then Some output else None
    with error ->
        Log.Debug(error, "Could not resolve container engine platform")
        None

let internal createResolver engine defaultPlatform queryEngine =
    let platform = lazy (
        match engine, defaultPlatform with
        | ConfigOptions.Engine.Host, _ -> None
        | ConfigOptions.Engine.Docker, Some value -> normalize value
        | _ -> queryEngine engine |> Option.bind normalize)
    fun () -> platform.Value

let resolver engine =
    let defaultPlatform = System.Environment.GetEnvironmentVariable("DOCKER_DEFAULT_PLATFORM") |> Option.ofObj
    createResolver engine defaultPlatform query
