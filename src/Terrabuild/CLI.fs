module CLI
open Argu

[<RequireQualifiedAccess>]
type Engine =
    | Docker
    | Podman
    | Host

[<RequireQualifiedAccess>]
type ScaffoldArgs =
    | [<Unique; AltCommandLine("-w")>] Workspace of path:string
    | [<Unique>] Force
with
    interface IArgParserTemplate with
        member this.Usage =
            match this with
            | Workspace _ -> "Root of workspace. If not specified, current directory is used."
            | Force -> "Default behavior is to not overwrite existing WORKSPACE or PROJECT file. This can be forced."

[<RequireQualifiedAccess>]
type LogsArgs =
    | [<ExactlyOnce; MainCommand; First>] Target of target:string list
    | [<Unique; AltCommandLine("-w")>] Workspace of path:string
    | [<Unique; AltCommandLine("-c")>] Configuration of name:string
    | [<Unique; AltCommandLine("-e")>] Environment of name:string
    | [<EqualsAssignment; AltCommandLine("-v")>] Variable of variable:string * value:string
    | [<Unique; AltCommandLine("-l")>] Label of labels:string list
    | [<Unique; AltCommandLine("-t")>] Type of types:string list
    | [<Unique; AltCommandLine("-p")>] Project of projects:string list
    | [<Unique>] Local_Only
with
    interface IArgParserTemplate with
        member this.Usage =
            match this with
            | Target _ -> "Specify build target."
            | Workspace _ -> "Root of workspace. If not specified, current directory is used."
            | Configuration _ -> "Configuration to use."
            | Environment _ -> "Environment to use."
            | Variable _ -> "Set variable."
            | Label _-> "Select projects based on labels."
            | Type _-> "Select projects based on extension types."
            | Project _ -> "Select projects by identifier or workspace-relative path."
            | Local_Only -> "Use local cache only."

[<RequireQualifiedAccess>]
type RunArgs =
    | [<ExactlyOnce; MainCommand; First>] Target of target:string list
    | [<Unique; AltCommandLine("-w")>] Workspace of path:string
    | [<Unique>] Out of path:string
    | [<Unique; AltCommandLine("-c")>] Configuration of name:string
    | [<Unique; AltCommandLine("-e")>] Environment of name:string
    | [<EqualsAssignment; AltCommandLine("-v")>] Variable of variable:string * value:string
    | [<Unique; AltCommandLine("-l")>] Label of labels:string list
    | [<Unique; AltCommandLine("-t")>] Type of types:string list
    | [<Unique; AltCommandLine("-p")>] Project of projects:string list
    | [<Unique; AltCommandLine("-f")>] Force
    | [<Unique; AltCommandLine("-r")>] Retry
    | [<Unique>] Max_Retries of count:int
    | [<Unique>] Restore
    | [<Unique>] Parallel of max:int
    | [<Unique>] Local_Only
    | [<Unique>] Publish
    | [<Unique>] Note of note:string
    | [<Unique>] Group of group:string
    | [<Unique>] Tag of tag:string
    | [<Unique>] Engine of engine:Engine
    | [<Unique; Inherit>] Dry_Run
with
    interface IArgParserTemplate with
        member this.Usage =
            match this with
            | Target _ -> "Specify build target."
            | Workspace _ -> "Root of workspace. If not specified, current directory is used."
            | Out _ -> "Write machine-readable JSON to file."
            | Configuration _ -> "Configuration to use."
            | Environment _ -> "Environment to use."
            | Variable _ -> "Set variable."
            | Label _ -> "Select projects based on labels."
            | Type _-> "Select projects based on extension types."
            | Project _ -> "Select projects by identifier or workspace-relative path."
            | Force -> "Ignore cache when building target."
            | Retry -> "Retry failed cached tasks."
            | Max_Retries _ -> "Maximum additional attempts for failed retryable tasks (default: 1; 0 disables retries)."
            | Restore -> "Restore cached outputs of explicitly selected targets."
            | Parallel _ -> "Max parallel build concurrency (default to number of processors)."
            | Local_Only -> "Use local cache only."
            | Publish -> "Use workspace token credentials to publish artifacts and report the build."
            | Note _ -> "Note for the build."
            | Group _ -> "Group identifier for related builds."
            | Tag _ -> "Tag for build."
            | Engine _ -> "Container engine to use (docker, podman or host)."
            | Dry_Run -> "Prepare the action but do not apply."

[<RequireQualifiedAccess>]
type ExplainArgs =
    | [<ExactlyOnce; MainCommand; First>] Target of target:string list
    | [<Unique; AltCommandLine("-w")>] Workspace of path:string
    | [<Unique; AltCommandLine("-c")>] Configuration of name:string
    | [<Unique; AltCommandLine("-e")>] Environment of name:string
    | [<EqualsAssignment; AltCommandLine("-v")>] Variable of variable:string * value:string
    | [<Unique; AltCommandLine("-l")>] Label of labels:string list
    | [<Unique; AltCommandLine("-t")>] Type of types:string list
    | [<Unique; AltCommandLine("-p")>] Project of projects:string list
    | [<Unique; AltCommandLine("-f")>] Force
    | [<Unique; AltCommandLine("-r")>] Retry
    | [<Unique>] Local_Only
    | [<Unique>] Engine of engine:Engine
with
    interface IArgParserTemplate with
        member this.Usage =
            match this with
            | Target _ -> "Specify target to explain."
            | Workspace _ -> "Root of workspace. If not specified, current directory is used."
            | Configuration _ -> "Configuration to use."
            | Environment _ -> "Environment to use."
            | Variable _ -> "Set variable."
            | Label _ -> "Select projects based on labels."
            | Type _ -> "Select projects based on extension types."
            | Project _ -> "Select projects by identifier or workspace-relative path."
            | Force -> "Explain the forced execution decision."
            | Retry -> "Explain retry behavior for failed cached tasks."
            | Local_Only -> "Use local cache only."
            | Engine _ -> "Container engine to use (docker, podman or host)."

[<RequireQualifiedAccess>]
type CompareArgs =
    | [<ExactlyOnce; Unique>] Before of path:string
    | [<ExactlyOnce; Unique>] After of path:string
    | [<Unique>] Out of path:string
with
    interface IArgParserTemplate with
        member this.Usage =
            match this with
            | Before _ -> "Diagnostic JSON report from the earlier run."
            | After _ -> "Diagnostic JSON report from the later run."
            | Out _ -> "Write the structured cache comparison to JSON."

[<RequireQualifiedAccess>]
type DiscoverArgs =
    | [<ExactlyOnce; Unique>] Out of path:string
    | [<Unique; AltCommandLine("-w")>] Workspace of path:string
    | [<Unique; AltCommandLine("-c")>] Configuration of name:string
    | [<Unique; AltCommandLine("-e")>] Environment of name:string
    | [<EqualsAssignment; AltCommandLine("-v")>] Variable of variable:string * value:string
    | [<Unique>] Engine of engine:Engine
with
    interface IArgParserTemplate with
        member this.Usage =
            match this with
            | Out _ -> "Write the workspace graph to this JSON file."
            | Workspace _ -> "Workspace directory."
            | Configuration _ -> "Configuration to evaluate."
            | Environment _ -> "Environment to evaluate."
            | Variable _ -> "Override a workspace variable."
            | Engine _ -> "Container engine for workspace evaluation."

[<RequireQualifiedAccess>]
type ImpactArgs =
    | [<ExactlyOnce; MainCommand; First>] Target of target:string list
    | [<ExactlyOnce; Unique>] Base of sha:string
    | [<ExactlyOnce; Unique>] Out of path:string
    | [<Unique; AltCommandLine("-w")>] Workspace of path:string
    | [<Unique; AltCommandLine("-c")>] Configuration of name:string
    | [<Unique; AltCommandLine("-e")>] Environment of name:string
    | [<EqualsAssignment; AltCommandLine("-v")>] Variable of variable:string * value:string
    | [<Unique; AltCommandLine("-l")>] Label of labels:string list
    | [<Unique; AltCommandLine("-t")>] Type of types:string list
    | [<Unique; AltCommandLine("-p")>] Project of projects:string list
with
    interface IArgParserTemplate with
        member this.Usage =
            match this with
            | Target _ -> "Specify build target."
            | Base _ -> "Base commit to compare against."
            | Out _ -> "Write machine-readable JSON to file."
            | Workspace _ -> "Root of workspace. If not specified, current directory is used."
            | Configuration _ -> "Configuration to use."
            | Environment _ -> "Environment to use."
            | Variable _ -> "Set variable."
            | Label _ -> "Select projects based on labels."
            | Type _ -> "Select projects based on extension types."
            | Project _ -> "Select projects by identifier or workspace-relative path."

[<RequireQualifiedAccess>]
type ServeArgs =
    | [<Unique; AltCommandLine("-w")>] Workspace of path:string
    | [<Unique; AltCommandLine("-c")>] Configuration of name:string
    | [<Unique; AltCommandLine("-e")>] Environment of name:string
    | [<EqualsAssignment; AltCommandLine("-v")>] Variable of variable:string * value:string
    | [<Unique; AltCommandLine("-l")>] Label of labels:string list
    | [<Unique; AltCommandLine("-t")>] Type of types:string list
    | [<Unique; AltCommandLine("-p")>] Project of projects:string list
with
    interface IArgParserTemplate with
        member this.Usage =
            match this with
            | Workspace _ -> "Root of workspace. If not specified, current directory is used."
            | Configuration _ -> "Configuration to use."
            | Environment _ -> "Environment to use."
            | Variable _ -> "Set variable."
            | Label _ -> "Select projects based on labels."
            | Type _-> "Select projects based on extension types."
            | Project _ -> "Select projects by identifier or workspace-relative path."

[<RequireQualifiedAccess>]
type ConsoleArgs =
    | [<Unique; AltCommandLine("-w")>] Workspace of path:string
    | [<Unique>] No_Open
    | [<Unique; Hidden; AltCommandLine("-p")>] Port of port:int
with
    interface IArgParserTemplate with
        member this.Usage =
            match this with
            | Workspace _ -> "Root of workspace. If not specified, current directory is used."
            | No_Open -> "Do not open the browser automatically."
            | Port _ -> "Port to bind the graph API and UI server."


[<RequireQualifiedAccess>]
type ClearArgs =
    | [<Unique>] Cache
    | [<Unique>] Home
    | [<Unique>] Temporary
    | [<Unique>] All
with
    interface IArgParserTemplate with
        member this.Usage =
            match this with
            | Cache -> "Clear build cache."
            | Home -> "Clear home cache."
            | Temporary -> "Clear tmp cache."
            | All -> "Clear all caches and idle target lock files."

[<RequireQualifiedAccess>]
type PruneArgs =
    | [<ExactlyOnce; MainCommand; First>] Days of days:int
with
    interface IArgParserTemplate with
        member this.Usage =
            match this with
            | Days _ -> "Prune local build cache entries not accessed for more than <days> days."

[<RequireQualifiedAccess>]
type LoginArgs =
    | [<Unique>] Workspace of id:string
with
    interface IArgParserTemplate with
        member this.Usage =
            match this with
            | Workspace _ -> "Workspace ID to connect to. Defaults to workspace.id in WORKSPACE."

[<RequireQualifiedAccess>]
type LogoutArgs =
    | [<ExactlyOnce>] Space of space:string
with
    interface IArgParserTemplate with
        member this.Usage =
            match this with
            | Space _ -> "Slug of space to remove"

[<RequireQualifiedAccess>]
type InsightsLoginArgs =
    | [<Unique>] No_Open
    interface IArgParserTemplate with
        member _.Usage = "Print the device sign-in URL without opening a browser."

[<RequireQualifiedAccess>]
type InsightsArgs =
    | [<CliPrefix(CliPrefix.None)>] Login of ParseResults<InsightsLoginArgs>
    | [<CliPrefix(CliPrefix.None)>] Logout
    interface IArgParserTemplate with
        member this.Usage =
            match this with
            | Login _ -> "Sign in with an Insights user account."
            | Logout -> "Revoke the Insights user credential."

[<RequireQualifiedAccess>]
type TerrabuildArgs =
    | [<CliPrefix(CliPrefix.None)>] Scaffold of ParseResults<ScaffoldArgs>
    | [<CliPrefix(CliPrefix.None)>] Logs of ParseResults<LogsArgs>
    | [<CliPrefix(CliPrefix.None)>] Run of ParseResults<RunArgs>
    | [<CliPrefix(CliPrefix.None)>] Explain of ParseResults<ExplainArgs>
    | [<CliPrefix(CliPrefix.None)>] Discover of ParseResults<DiscoverArgs>
    | [<CliPrefix(CliPrefix.None)>] Impact of ParseResults<ImpactArgs>
    | [<CliPrefix(CliPrefix.None)>] Compare of ParseResults<CompareArgs>
    | [<CliPrefix(CliPrefix.None)>] Serve of ParseResults<ServeArgs>
    | [<CliPrefix(CliPrefix.None)>] Console of ParseResults<ConsoleArgs>
    | [<CliPrefix(CliPrefix.None)>] Clear of ParseResults<ClearArgs>
    | [<CliPrefix(CliPrefix.None)>] Prune of ParseResults<PruneArgs>
    | [<CliPrefix(CliPrefix.None)>] Login of ParseResults<LoginArgs>
    | [<CliPrefix(CliPrefix.None)>] Logout of ParseResults<LogoutArgs>
    | [<CliPrefix(CliPrefix.None)>] Insights of ParseResults<InsightsArgs>
    | [<CliPrefix(CliPrefix.None)>] Version
    | [<Hidden; Unique; Inherit>] Log
    | [<Hidden; Unique; Inherit>] Debug
with
    interface IArgParserTemplate with
        member this.Usage =
            match this with
            | Scaffold _ -> "Scaffold workspace."
            | Logs _ -> "dump logs."
            | Run _ -> "Run specified targets."
            | Explain _ -> "Explain target selection and execution decisions."
            | Discover _ -> "Export workspace projects and target dependencies as JSON."
            | Impact _ -> "Report impacted targets compared to a base commit."
            | Compare _ -> "Explain cache-key changes between two diagnostic reports."
            | Serve _ -> "Serve specified targets."
            | Console _ -> "Launch web console."
            | Clear _ -> "Clear specified caches."
            | Prune _ -> "Prune stale local build cache entries."
            | Login _ -> "Connect to backend."
            | Logout _ -> "Disconnect from backend."
            | Insights _ -> "Use Insights services as a signed-in user."
            | Version -> "Show current Terrabuild version."
            | Log -> "Enable logging."
            | Debug -> "Enable debug logs."
